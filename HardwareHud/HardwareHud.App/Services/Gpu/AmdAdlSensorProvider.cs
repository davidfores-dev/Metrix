using System.Runtime.InteropServices;

namespace HardwareHud.App.Services.Gpu;

/// <summary>
/// AMD GPU temperature/fan via ADL2 PMLog — a public, user-mode DLL ("atiadlxx.dll")
/// installed alongside the AMD graphics driver itself. No kernel driver, no process access:
/// this only talks to the vendor DLL the game already depends on to run.
///
/// The classic Overdrive6 Get calls (ADL_Overdrive6_Temperature_Get /
/// ADL_Overdrive6_FanSpeed_Get) return ADL_ERR_NOT_SUPPORTED on RDNA/RDNA2+ cards -- AMD
/// moved live telemetry to the newer "PMLog" table (ADL2_New_QueryPMLogData_Get). PMLog
/// returns a flat array where the array INDEX is the sensor id and each slot carries
/// {validFlag, value} -- there is no sensor-name field to read back, so which index means
/// "edge temperature" vs "fan RPM" is determined by AMD's internal PP table per ASIC family,
/// not documented in a stable public header.
///
/// SensorIndexEdgeTemp/SensorIndexFanRpm below were determined empirically against a real
/// AMD Radeon RX 6700 XT (RDNA2) on 2026-12-03: the values at those indices were internally
/// consistent with a GPU at idle (edge temp with hotspot ~10-15C above it, fan RPM in a
/// plausible idle range, core clock near the known RDNA2 idle clock). This mapping is NOT
/// guaranteed to hold on other AMD GPU generations. The plausibility-range checks in Read()
/// below exist specifically so that an unverified/incorrect index on a different ASIC
/// produces "unavailable" rather than a wrong-but-plausible-looking number.
/// </summary>
public sealed class AmdAdlSensorProvider : IGpuSensorProvider
{
    private const int ADL_MAX_PATH = 256;
    private const int ADL_OK = 0;
    private const int PMLOG_MAX_SENSORS = 256;

    private const int SensorIndexEdgeTemp = 8;
    private const int SensorIndexFanRpm = 21;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr ADL_Main_Memory_AllocDelegate(int size);

    [DllImport("atiadlxx.dll")]
    private static extern int ADL2_Main_Control_Create(ADL_Main_Memory_AllocDelegate callback, int enumConnectedAdapters, out IntPtr context);

    [DllImport("atiadlxx.dll")]
    private static extern int ADL2_Main_Control_Destroy(IntPtr context);

    [DllImport("atiadlxx.dll")]
    private static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr context, out int numAdapters);

    [DllImport("atiadlxx.dll")]
    private static extern int ADL2_Adapter_AdapterInfo_Get(IntPtr context, IntPtr adapterInfoArray, int inputSize);

    [DllImport("atiadlxx.dll")]
    private static extern int ADL2_Adapter_Active_Get(IntPtr context, int adapterIndex, out int status);

    [DllImport("atiadlxx.dll")]
    private static extern int ADL2_New_QueryPMLogData_Get(IntPtr context, int adapterIndex, ref ADLPMLogDataOutput dataOutput);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 8)]
    private struct ADLAdapterInfo
    {
        public int Size;
        public int AdapterIndex;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string UDID;
        public int BusNumber;
        public int DeviceNumber;
        public int FunctionNumber;
        public int VendorID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string AdapterName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string DisplayName;
        public int Present;
        public int Exist;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string DriverPath;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string DriverPathExt;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = ADL_MAX_PATH)] public string PNPString;
        public int OSDisplayIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PMLogSensorValue
    {
        public ushort Valid;
        public uint Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ADLPMLogDataOutput
    {
        public ushort Valid;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = PMLOG_MAX_SENSORS)]
        public PMLogSensorValue[] Values;
    }

    private IntPtr _context = IntPtr.Zero;
    private int _adapterIndex = -1;

    // ADL keeps calling back into this allocator for as long as _context is alive, not just
    // during ADL2_Main_Control_Create. It must be kept as a field (a GC root), or the .NET GC
    // is free to collect the delegate the moment TryInitialize returns -- atiadlxx.dll is then
    // left holding a dangling function pointer, which crashes the process (observed as
    // STATUS_STACK_BUFFER_OVERRUN / 0xC0000409 a few seconds after startup, once the first GC
    // happened to run) the next time it tries to allocate.
    private readonly ADL_Main_Memory_AllocDelegate _allocDelegate = Marshal.AllocHGlobal;

    public GpuVendor Vendor => GpuVendor.Amd;

    public bool TryInitialize()
    {
        try
        {
            if (ADL2_Main_Control_Create(_allocDelegate, 1, out _context) != ADL_OK)
            {
                return false;
            }

            if (ADL2_Adapter_NumberOfAdapters_Get(_context, out var count) != ADL_OK || count <= 0)
            {
                return false;
            }

            var infoSize = Marshal.SizeOf<ADLAdapterInfo>();
            var buffer = Marshal.AllocHGlobal(infoSize * count);
            try
            {
                if (ADL2_Adapter_AdapterInfo_Get(_context, buffer, infoSize * count) != ADL_OK)
                {
                    return false;
                }

                for (var i = 0; i < count; i++)
                {
                    var info = Marshal.PtrToStructure<ADLAdapterInfo>(buffer + i * infoSize);
                    if (info.Exist != 1)
                    {
                        continue;
                    }

                    if (ADL2_Adapter_Active_Get(_context, info.AdapterIndex, out var active) == ADL_OK && active != 0)
                    {
                        _adapterIndex = info.AdapterIndex;
                        break;
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            return _adapterIndex >= 0;
        }
        catch
        {
            return false;
        }
    }

    public GpuSensorReading Read()
    {
        if (_adapterIndex < 0)
        {
            return new GpuSensorReading(null, null);
        }

        try
        {
            var pmLog = new ADLPMLogDataOutput { Values = new PMLogSensorValue[PMLOG_MAX_SENSORS] };
            if (ADL2_New_QueryPMLogData_Get(_context, _adapterIndex, ref pmLog) != ADL_OK)
            {
                return new GpuSensorReading(null, null);
            }

            double? temp = null;
            if (pmLog.Values[SensorIndexEdgeTemp].Valid != 0)
            {
                var value = pmLog.Values[SensorIndexEdgeTemp].Value;
                // Sanity range for a GPU edge temperature in Celsius; outside this, the index
                // mapping almost certainly doesn't apply to this ASIC -- report unavailable.
                if (value is > 0 and < 120)
                {
                    temp = value;
                }
            }

            double? fanRpm = null;
            if (pmLog.Values[SensorIndexFanRpm].Valid != 0)
            {
                var value = pmLog.Values[SensorIndexFanRpm].Value;
                // Sanity range for a case/GPU fan in RPM.
                if (value < 8000)
                {
                    fanRpm = value;
                }
            }

            return new GpuSensorReading(temp, fanRpm);
        }
        catch
        {
            return new GpuSensorReading(null, null);
        }
    }

    public void Dispose()
    {
        if (_context != IntPtr.Zero)
        {
            try
            {
                ADL2_Main_Control_Destroy(_context);
            }
            catch
            {
                // Best-effort cleanup.
            }

            _context = IntPtr.Zero;
        }
    }
}

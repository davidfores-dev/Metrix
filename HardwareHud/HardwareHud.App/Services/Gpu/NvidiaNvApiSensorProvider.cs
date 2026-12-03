using System.Runtime.InteropServices;

namespace HardwareHud.App.Services.Gpu;

/// <summary>
/// NVIDIA GPU temperature/fan via NVAPI — a public, user-mode DLL ("nvapi64.dll") installed
/// alongside the NVIDIA graphics driver. No kernel driver, no process access.
///
/// NVAPI only exports one named function (nvapi_QueryInterface); every real entry point is
/// fetched through it by a fixed numeric ID. Those IDs and struct ".version" values are
/// NVIDIA's own stable, publicly documented ABI (the same ones open-source monitoring tools
/// such as LibreHardwareMonitor use) — but this machine has no NVIDIA GPU to verify against,
/// so treat this provider as unverified until tested on real NVIDIA hardware. Every call is
/// guarded so a mismatch degrades to "unavailable" rather than wrong data or a crash.
/// </summary>
public sealed class NvidiaNvApiSensorProvider : IGpuSensorProvider
{
    private const uint NVAPI_OK = 0;

    private const uint ID_Initialize = 0x0150E828;
    private const uint ID_EnumPhysicalGPUs = 0xE5AC921F;
    private const uint ID_GPU_GetThermalSettings = 0xE3640A56;
    private const uint ID_GPU_GetTachReading = 0x5F608315;
    private const uint ID_Unload = 0xD22BDD7E;

    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface")]
    private static extern IntPtr QueryInterface(uint id);

    private delegate int InitializeDelegate();
    private delegate int EnumPhysicalGPUsDelegate([Out] IntPtr[] gpuHandles, out int gpuCount);
    private delegate int GetThermalSettingsDelegate(IntPtr gpuHandle, int sensorIndex, ref NV_GPU_THERMAL_SETTINGS settings);
    private delegate int GetTachReadingDelegate(IntPtr gpuHandle, out int rpm);
    private delegate int UnloadDelegate();

    [StructLayout(LayoutKind.Sequential)]
    private struct NV_GPU_THERMAL_SETTINGS_SENSOR
    {
        public int Controller;
        public int DefaultMinTemp;
        public int DefaultMaxTemp;
        public int CurrentTemp;
        public int Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NV_GPU_THERMAL_SETTINGS
    {
        public uint Version;
        public int Count;
        // NVAPI defines up to 3 thermal sensor entries in this fixed-size struct (NVAPI_MAX_THERMAL_SENSORS_PER_GPU).
        public NV_GPU_THERMAL_SETTINGS_SENSOR Sensor0;
        public NV_GPU_THERMAL_SETTINGS_SENSOR Sensor1;
        public NV_GPU_THERMAL_SETTINGS_SENSOR Sensor2;
    }

    private const int NV_GPU_THERMAL_SETTINGS_VER = 16 | (2 << 16); // sizeof(struct) | (version << 16), per NVAPI convention.

    private InitializeDelegate? _initialize;
    private EnumPhysicalGPUsDelegate? _enumGpus;
    private GetThermalSettingsDelegate? _getThermal;
    private GetTachReadingDelegate? _getTach;
    private UnloadDelegate? _unload;

    private IntPtr _gpuHandle = IntPtr.Zero;
    private bool _initialized;

    public GpuVendor Vendor => GpuVendor.Nvidia;

    public bool TryInitialize()
    {
        try
        {
            _initialize = GetDelegate<InitializeDelegate>(ID_Initialize);
            _enumGpus = GetDelegate<EnumPhysicalGPUsDelegate>(ID_EnumPhysicalGPUs);
            _getThermal = GetDelegate<GetThermalSettingsDelegate>(ID_GPU_GetThermalSettings);
            _getTach = GetDelegate<GetTachReadingDelegate>(ID_GPU_GetTachReading);
            _unload = GetDelegate<UnloadDelegate>(ID_Unload);

            if (_initialize is null || _enumGpus is null || _getThermal is null)
            {
                return false;
            }

            if (_initialize() != NVAPI_OK)
            {
                return false;
            }

            _initialized = true;

            // NVAPI_MAX_PHYSICAL_GPUS = 64.
            var handles = new IntPtr[64];
            if (_enumGpus(handles, out var count) != NVAPI_OK || count <= 0)
            {
                return false;
            }

            _gpuHandle = handles[0];
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static T? GetDelegate<T>(uint id) where T : Delegate
    {
        var ptr = QueryInterface(id);
        return ptr == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(ptr);
    }

    public GpuSensorReading Read()
    {
        if (_gpuHandle == IntPtr.Zero)
        {
            return new GpuSensorReading(null, null);
        }

        double? temp = null;
        double? fanRpm = null;

        try
        {
            var settings = new NV_GPU_THERMAL_SETTINGS { Version = NV_GPU_THERMAL_SETTINGS_VER };
            if (_getThermal is not null && _getThermal(_gpuHandle, -1 /* ALL_THERMAL_SENSORS */, ref settings) == NVAPI_OK
                && settings.Count > 0)
            {
                temp = settings.Sensor0.CurrentTemp;
            }
        }
        catch
        {
            // Leave temp as null.
        }

        try
        {
            if (_getTach is not null && _getTach(_gpuHandle, out var rpm) == NVAPI_OK)
            {
                fanRpm = rpm;
            }
        }
        catch
        {
            // Leave fanRpm as null.
        }

        return new GpuSensorReading(temp, fanRpm);
    }

    public void Dispose()
    {
        if (_initialized)
        {
            try
            {
                _unload?.Invoke();
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}

using System.Runtime.InteropServices;

namespace Metrix.App.Services.Gpu;

/// <summary>
/// NVIDIA GPU temperature/fan via NVAPI — a public, user-mode DLL ("nvapi64.dll") installed
/// alongside the NVIDIA graphics driver. No kernel driver, no process access.
///
/// NVAPI only exports one named function (nvapi_QueryInterface); every real entry point is
/// fetched through it by a fixed numeric ID. Those IDs and struct ".version" values are
/// NVIDIA's own stable, publicly documented ABI (the same ones open-source monitoring tools
/// such as LibreHardwareMonitor use). Every call is guarded so a mismatch degrades to
/// "unavailable" rather than wrong data or a crash.
///
/// Verified on real hardware (RTX 4070 Ti): temperature reads correctly (36 °C at idle) once
/// the version/sensor-index values below are set right. Fan RPM does not: NvAPI_GPU_GetTachReading
/// returns NVAPI_NOT_SUPPORTED on this GPU — modern NVIDIA cards don't expose fan speed through
/// this (or the equally legacy NvAPI_GPU_GetCoolerSettings) public API; the replacement
/// "ClientFanCoolers" functions are undocumented and unsupported by NVIDIA's own SDK (confirmed
/// on NVIDIA's developer forum), so guessing their struct layout risks showing a fabricated RPM
/// value — exactly what this project avoids elsewhere. Fan stays "N/D" on NVIDIA until NVIDIA
/// documents a real API for it.
/// </summary>
public sealed class NvidiaNvApiSensorProvider : IGpuSensorProvider
{
    private const uint NVAPI_OK = 0;

    private const uint ID_Initialize = 0x0150E828;
    private const uint ID_EnumPhysicalGPUs = 0xE5AC921F;
    private const uint ID_GPU_GetThermalSettings = 0xE3640A56;
    private const uint ID_GPU_GetTachReading = 0x5F608315;
    private const uint ID_GPU_GetAllClockFrequencies = 0x1BD69F49;
    private const uint ID_Unload = 0xD22BDD7E;

    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface")]
    private static extern IntPtr QueryInterface(uint id);

    private delegate int InitializeDelegate();
    private delegate int EnumPhysicalGPUsDelegate([Out] IntPtr[] gpuHandles, out int gpuCount);
    private delegate int GetThermalSettingsDelegate(IntPtr gpuHandle, int sensorIndex, ref NV_GPU_THERMAL_SETTINGS settings);
    private delegate int GetTachReadingDelegate(IntPtr gpuHandle, out int rpm);
    private delegate int GetAllClockFrequenciesDelegate(IntPtr gpuHandle, ref NV_GPU_CLOCK_FREQUENCIES frequencies);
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

    // sizeof(NV_GPU_THERMAL_SETTINGS) | (version << 16), per NVAPI convention. The struct is
    // 4 (Version) + 4 (Count) + 3 * 20 (Sensor0..2, 5 ints each) = 68 bytes, not 16 — a wrong
    // size here made NVAPI reject the call with NVAPI_INVALID_ARGUMENT on real hardware.
    private const int NV_GPU_THERMAL_SETTINGS_VER = 68 | (2 << 16);

    // NVAPI_THERMAL_TARGET_ALL. The previous -1 is NVAPI_THERMAL_TARGET_UNKNOWN, an invalid
    // sensor target that NVAPI also rejected with NVAPI_INVALID_ARGUMENT.
    private const int NVAPI_THERMAL_TARGET_ALL = 15;

    // NV_GPU_PUBLIC_CLOCK_ID: domain 0 in NV_GPU_CLOCK_FREQUENCIES.Domain[] is always
    // NVAPI_GPU_PUBLIC_CLOCK_GRAPHICS -- the GPU core clock every monitoring tool (GPU-Z,
    // Afterburner) shows as "Core Clock"/"GPU Clock".
    private const int GraphicsClockDomainIndex = 0;

    // NVAPI_GPU_CLOCK_FREQUENCIES_CLOCK_TYPE: 0 = current (post-boost) clock, not the nominal
    // base clock -- the live, moving number, same reasoning as the CPU clock in CpuMetricsService.
    private const uint ClockTypeCurrent = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct NV_GPU_CLOCK_DOMAIN
    {
        // Bit 0 = bIsPresent; frequency is in kHz when present.
        public uint Flags;
        public uint FrequencyKhz;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NV_GPU_CLOCK_FREQUENCIES
    {
        public uint Version;
        public uint ClockType;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public uint[] Reserved;
        // NVAPI_MAX_GPU_PUBLIC_CLOCKS = 32.
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public NV_GPU_CLOCK_DOMAIN[] Domain;
    }

    // sizeof(NV_GPU_CLOCK_FREQUENCIES) | (version << 16): 4 (Version) + 4 (ClockType) +
    // 8*4 (Reserved) + 32*8 (Domain, 2 uints each) = 4+4+32+256 = 296 bytes, NVAPI struct
    // version 2 -- same "get this wrong and NVAPI silently rejects the call" risk as the
    // thermal-settings version above, so spelled out here rather than guessed.
    private const int NV_GPU_CLOCK_FREQUENCIES_VER = 296 | (2 << 16);

    private InitializeDelegate? _initialize;
    private EnumPhysicalGPUsDelegate? _enumGpus;
    private GetThermalSettingsDelegate? _getThermal;
    private GetTachReadingDelegate? _getTach;
    private GetAllClockFrequenciesDelegate? _getClocks;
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
            _getClocks = GetDelegate<GetAllClockFrequenciesDelegate>(ID_GPU_GetAllClockFrequencies);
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
            return new GpuSensorReading(null, null, null);
        }

        double? temp = null;
        double? fanRpm = null;
        double? coreClockMhz = null;

        try
        {
            var settings = new NV_GPU_THERMAL_SETTINGS { Version = NV_GPU_THERMAL_SETTINGS_VER };
            if (_getThermal is not null && _getThermal(_gpuHandle, NVAPI_THERMAL_TARGET_ALL, ref settings) == NVAPI_OK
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

        try
        {
            var frequencies = new NV_GPU_CLOCK_FREQUENCIES
            {
                Version = (uint)NV_GPU_CLOCK_FREQUENCIES_VER,
                ClockType = ClockTypeCurrent,
                Reserved = new uint[8],
                Domain = new NV_GPU_CLOCK_DOMAIN[32],
            };

            if (_getClocks is not null && _getClocks(_gpuHandle, ref frequencies) == NVAPI_OK)
            {
                var graphics = frequencies.Domain[GraphicsClockDomainIndex];
                if ((graphics.Flags & 1) != 0)
                {
                    coreClockMhz = graphics.FrequencyKhz / 1000.0;
                }
            }
        }
        catch
        {
            // Leave coreClockMhz as null.
        }

        return new GpuSensorReading(temp, fanRpm, coreClockMhz);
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

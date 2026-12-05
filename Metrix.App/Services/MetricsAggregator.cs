using Metrix.App.Models;
using Metrix.App.Settings;

namespace Metrix.App.Services;

public sealed class MetricsAggregator : IDisposable
{
    private readonly HudSettings _settings;
    private readonly CpuMetricsService _cpu = new();
    private readonly MemoryMetricsService _memory = new();
    private readonly GpuMetricsService _gpu = new();
    private readonly FrameMetricsService _frame = new();
    private readonly HwInfoCpuTempService _cpuTemp = new();
    private readonly GigabyteBiosTempService _gigabyteCpuTemp = new();
    private readonly LibreHardwareMonitorCpuTempService _pawnIoCpuTemp = new();

    public MetricsAggregator(HudSettings settings)
    {
        _settings = settings;
    }

    public MetricsSnapshot ReadSnapshot()
    {
        var (usedMb, totalMb) = _memory.ReadUsage();
        var gpuUsage = _gpu.ReadUsagePercent();
        var (vramUsedMb, vramTotalMb) = _gpu.ReadVram();
        var (fps, fps1PercentLow, frameTimeMs) = _frame.ReadFrameStats();
        var sensors = _gpu.ReadSensors();

        // Gigabyte's own BIOS WMI method works standalone (no third-party app needed) but only
        // exists on Gigabyte boards. PawnIO (opt-in, see UsePawnIoForCpuTemp) covers everything
        // else that has it installed, for both Intel and AMD, without depending on another app
        // running -- so it's tried before the HWiNFO fallback, which is an actual dependency on
        // another app and is opt-out via settings for machines where the user doesn't want to
        // bother with either.
        var cpuTempCelsius = _gigabyteCpuTemp.ReadCpuTemperatureCelsius();
        if (cpuTempCelsius is null && _settings.UsePawnIoForCpuTemp)
        {
            cpuTempCelsius = _pawnIoCpuTemp.ReadCpuTemperatureCelsius();
        }

        if (cpuTempCelsius is null && _settings.UseHwInfoForCpuTemp)
        {
            cpuTempCelsius = _cpuTemp.ReadCpuTemperatureCelsius();
        }

        return new MetricsSnapshot
        {
            CpuUsagePercent = _cpu.ReadUsagePercent(),
            CpuName = _cpu.Name,
            CpuVendor = _cpu.Vendor,
            CpuTemperatureCelsius = cpuTempCelsius,
            CpuCoreFrequenciesMhz = _cpu.ReadPerCoreFrequencyMhz(),
            CpuCoreUsagePercent = _cpu.ReadPerCoreUsagePercent(),
            GpuUsagePercent = gpuUsage.Percent,
            GpuActiveAdapterName = gpuUsage.AdapterName,
            GpuVendor = _gpu.Vendor,
            GpuVramUsedMb = vramUsedMb,
            GpuVramTotalMb = vramTotalMb,
            GpuTemperatureCelsius = sensors.TemperatureCelsius,
            GpuFanRpm = sensors.FanRpm,
            RamUsedMb = usedMb,
            RamTotalMb = totalMb,
            Fps = fps,
            Fps1PercentLow = fps1PercentLow,
            FrameTimeMs = frameTimeMs,
            FrameMetricsAvailable = _frame.IsAvailable
        };
    }

    public void Dispose()
    {
        _cpu.Dispose();
        _gpu.Dispose();
        _frame.Dispose();
        _cpuTemp.Dispose();
        _gigabyteCpuTemp.Dispose();
        _pawnIoCpuTemp.Dispose();
    }
}

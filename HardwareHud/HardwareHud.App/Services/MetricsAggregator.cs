using HardwareHud.App.Models;
using HardwareHud.App.Settings;

namespace HardwareHud.App.Services;

public sealed class MetricsAggregator : IDisposable
{
    private readonly HudSettings _settings;
    private readonly CpuMetricsService _cpu = new();
    private readonly MemoryMetricsService _memory = new();
    private readonly GpuMetricsService _gpu = new();
    private readonly FrameMetricsService _frame = new();
    private readonly HwInfoCpuTempService _cpuTemp = new();
    private readonly GigabyteBiosTempService _gigabyteCpuTemp = new();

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
        // exists on Gigabyte boards. HWiNFO's shared memory covers everything else, provided
        // the user has it running with "Shared Memory Support" enabled -- but that's an actual
        // dependency on another app, so it's opt-out via settings for machines where the user
        // doesn't want to bother with it.
        var cpuTempCelsius = _gigabyteCpuTemp.ReadCpuTemperatureCelsius();
        if (cpuTempCelsius is null && _settings.UseHwInfoForCpuTemp)
        {
            cpuTempCelsius = _cpuTemp.ReadCpuTemperatureCelsius();
        }

        return new MetricsSnapshot
        {
            CpuUsagePercent = _cpu.ReadUsagePercent(),
            CpuTemperatureCelsius = cpuTempCelsius,
            CpuCoreFrequenciesMhz = _cpu.ReadPerCoreFrequencyMhz(),
            GpuUsagePercent = gpuUsage.Percent,
            GpuActiveAdapterName = gpuUsage.AdapterName,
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
    }
}

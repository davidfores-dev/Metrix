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
    private readonly GigabyteBiosTempService _gigabyteCpuTemp = new();
    private readonly LibreHardwareMonitorCpuTempService _pawnIoCpuTemp = new();

    public MetricsAggregator(HudSettings settings)
    {
        _settings = settings;
    }

    // Last values read by ReadFrameOnly -- ReadSnapshot below reports these instead of calling
    // _frame.ReadFrameStats() itself, since that call drains a cursor (see
    // FrameMetricsService._lastReadTimestamp): two independent callers each calling it would
    // split real frames between them unpredictably instead of each seeing the full picture.
    private double _lastFps;
    private double _lastFps1PercentLow;

    // Lightweight, standalone path for the FPS/frametime graph: just the in-memory ETW present
    // queue, no WMI calls -- safe to poll much faster than the full snapshot (see
    // OverlayWindow's separate, faster frame timer) without adding the WMI-call overhead that
    // made the whole HUD feel laggy when everything shared one 500ms tick.
    public (double fps, double fps1PercentLow, double frameTimeMs, (DateTime Timestamp, double Ms)[] recentFrames, bool available) ReadFrameOnly()
    {
        var (fps, fps1PercentLow, frameTimeMs, recentFrames) = _frame.ReadFrameStats();
        if (recentFrames.Length > 0)
        {
            _lastFps = fps;
            _lastFps1PercentLow = fps1PercentLow;
        }
        return (fps, fps1PercentLow, frameTimeMs, recentFrames, _frame.IsAvailable);
    }

    public MetricsSnapshot ReadSnapshot()
    {
        var (usedMb, totalMb) = _memory.ReadUsage();
        var gpuTick = _gpu.ReadTick();
        var gpuUsage = gpuTick.Usage;
        var (vramUsedMb, vramTotalMb) = (gpuTick.VramUsedMb, gpuTick.VramTotalMb);
        var secondaryGpu = gpuTick.Secondary;
        var sensors = _gpu.ReadSensors();

        // Gigabyte's own BIOS WMI method works standalone (no third-party app needed) but only
        // exists on Gigabyte boards. PawnIO (opt-in, see UsePawnIoForCpuTemp) covers everything
        // else that has it installed, for both Intel and AMD, without depending on another app
        // running.
        var cpuTempCelsius = _gigabyteCpuTemp.ReadCpuTemperatureCelsius();
        if (cpuTempCelsius is null && _settings.UsePawnIoForCpuTemp)
        {
            cpuTempCelsius = _pawnIoCpuTemp.ReadCpuTemperatureCelsius();
        }

        var (cpuCoreFrequenciesMhz, cpuThreadFrequenciesMhz) = _cpu.ReadFrequenciesMhz();
        var (cpuCoreUsagePercent, cpuThreadUsagePercent) = _cpu.ReadUsagePercents();

        return new MetricsSnapshot
        {
            CpuUsagePercent = _cpu.ReadUsagePercent(),
            CpuName = _cpu.Name,
            CpuVendor = _cpu.Vendor,
            CpuTemperatureCelsius = cpuTempCelsius,
            CpuCoreFrequenciesMhz = cpuCoreFrequenciesMhz,
            CpuCoreUsagePercent = cpuCoreUsagePercent,
            CpuThreadFrequenciesMhz = cpuThreadFrequenciesMhz,
            CpuThreadUsagePercent = cpuThreadUsagePercent,
            GpuUsagePercent = gpuUsage.Percent,
            GpuActiveAdapterName = gpuUsage.AdapterName,
            GpuVendor = _gpu.Vendor,
            GpuVramUsedMb = vramUsedMb,
            GpuVramTotalMb = vramTotalMb,
            GpuTemperatureCelsius = sensors.TemperatureCelsius,
            GpuFanRpm = sensors.FanRpm,
            GpuCoreClockMhz = sensors.CoreClockMhz,
            SecondaryGpu = secondaryGpu,
            SecondaryGpuBandwidth = _gpu.ReadEgpuBandwidth(secondaryGpu),
            RamUsedMb = usedMb,
            RamTotalMb = totalMb,
            Fps = _lastFps,
            Fps1PercentLow = _lastFps1PercentLow,
            FrameMetricsAvailable = _frame.IsAvailable
        };
    }

    public void Dispose()
    {
        _cpu.Dispose();
        _gpu.Dispose();
        _frame.Dispose();
        _gigabyteCpuTemp.Dispose();
        _pawnIoCpuTemp.Dispose();
    }
}

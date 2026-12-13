using Metrix.App.Services;
using Metrix.App.Services.Gpu;
using static Metrix.App.Services.Gpu.NvidiaEgpuBandwidthMonitor;

namespace Metrix.App.Models;

public sealed class MetricsSnapshot
{
    public double CpuUsagePercent { get; set; }
    public string? CpuName { get; set; }
    public CpuVendor CpuVendor { get; set; }
    public double? CpuTemperatureCelsius { get; set; }
    public double[] CpuCoreFrequenciesMhz { get; set; } = Array.Empty<double>();
    public double[] CpuCoreUsagePercent { get; set; } = Array.Empty<double>();
    public double[] CpuThreadFrequenciesMhz { get; set; } = Array.Empty<double>();
    public double[] CpuThreadUsagePercent { get; set; } = Array.Empty<double>();

    public double GpuUsagePercent { get; set; }
    public string? GpuActiveAdapterName { get; set; }
    public GpuVendor GpuVendor { get; set; }
    public double? GpuTemperatureCelsius { get; set; }
    public double GpuVramUsedMb { get; set; }
    public double GpuVramTotalMb { get; set; }
    public double? GpuFanRpm { get; set; }
    public double? GpuCoreClockMhz { get; set; }

    // Set only when a second real GPU is actively working alongside the primary one (e.g. an
    // iGPU running Lossless Scaling's frame generation while the dGPU above renders the game)
    // -- see GpuMetricsService.ReadSecondaryActiveAdapter. Null the vast majority of the time.
    public GpuAdapterReading? SecondaryGpu { get; set; }

    // Real-time Thunderbolt/PCIe throughput for SecondaryGpu -- see
    // GpuMetricsService.ReadEgpuBandwidth. Null when the secondary GPU isn't NVIDIA, or
    // nvidia-smi isn't available.
    public EgpuBandwidthReading? SecondaryGpuBandwidth { get; set; }

    public double RamUsedMb { get; set; }
    public double RamTotalMb { get; set; }

    // FPS/frametime are read on their own separate, much faster path (see
    // MetricsAggregator.ReadFrameOnly / HudViewModel.TickFrameAsync) -- these two are the last
    // values read there, just along for the ride here so compact mode's FPS row has something
    // to show without this (WMI-backed, much slower) snapshot needing its own ETW read.
    public double Fps { get; set; }
    public double Fps1PercentLow { get; set; }
    public bool FrameMetricsAvailable { get; set; }
}

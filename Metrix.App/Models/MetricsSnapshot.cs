using Metrix.App.Services;
using Metrix.App.Services.Gpu;

namespace Metrix.App.Models;

public sealed class MetricsSnapshot
{
    public double CpuUsagePercent { get; set; }
    public string? CpuName { get; set; }
    public CpuVendor CpuVendor { get; set; }
    public double? CpuTemperatureCelsius { get; set; }
    public double[] CpuCoreFrequenciesMhz { get; set; } = Array.Empty<double>();
    public double[] CpuCoreUsagePercent { get; set; } = Array.Empty<double>();

    public double GpuUsagePercent { get; set; }
    public string? GpuActiveAdapterName { get; set; }
    public GpuVendor GpuVendor { get; set; }
    public double? GpuTemperatureCelsius { get; set; }
    public double GpuVramUsedMb { get; set; }
    public double GpuVramTotalMb { get; set; }
    public double? GpuFanRpm { get; set; }

    public double RamUsedMb { get; set; }
    public double RamTotalMb { get; set; }

    public double Fps { get; set; }
    public double Fps1PercentLow { get; set; }
    public double FrameTimeMs { get; set; }
    public bool FrameMetricsAvailable { get; set; }
}

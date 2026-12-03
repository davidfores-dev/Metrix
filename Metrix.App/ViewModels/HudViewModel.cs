using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using Metrix.App.Models;
using Metrix.App.Services;
using Metrix.App.Settings;

namespace Metrix.App.ViewModels;

public sealed class HudViewModel : INotifyPropertyChanged
{
    private const int FrameHistoryLength = 120;

    private readonly MetricsAggregator _aggregator;
    private readonly HudSettings _settings;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<double> FrameTimeHistory { get; } = new();

    public HudViewModel(MetricsAggregator aggregator, HudSettings settings)
    {
        _aggregator = aggregator;
        _settings = settings;
    }

    private string _cpuText = "CPU --%";
    public string CpuText { get => _cpuText; private set => SetField(ref _cpuText, value); }

    private string _gpuText = "GPU --%";
    public string GpuText { get => _gpuText; private set => SetField(ref _gpuText, value); }

    private string _ramText = "RAM --";
    public string RamText { get => _ramText; private set => SetField(ref _ramText, value); }

    private string _vramText = "VRAM --";
    public string VramText { get => _vramText; private set => SetField(ref _vramText, value); }

    private string _tempText = "GPU temp: N/D";
    public string TempText { get => _tempText; private set => SetField(ref _tempText, value); }

    private string _fanText = "GPU fan: N/D";
    public string FanText { get => _fanText; private set => SetField(ref _fanText, value); }

    private string _fpsText = "FPS --";
    public string FpsText { get => _fpsText; private set => SetField(ref _fpsText, value); }

    private string _frameTimeText = string.Empty;
    public string FrameTimeText { get => _frameTimeText; private set => SetField(ref _frameTimeText, value); }

    private string _cpuFreqText = "CPU clock: N/D";
    public string CpuFreqText { get => _cpuFreqText; private set => SetField(ref _cpuFreqText, value); }

    private string _cpuTempText = "CPU temp: N/D";
    public string CpuTempText { get => _cpuTempText; private set => SetField(ref _cpuTempText, value); }

    // One line per physical core (never per logical thread), top to bottom, like Afterburner's
    // OSD -- populated only when the user enables the per-core breakdown.
    public ObservableCollection<CoreLine> CpuCoreLines { get; } = new();

    private string _compactText = string.Empty;
    public string CompactText { get => _compactText; private set => SetField(ref _compactText, value); }

    // Color-coded by severity so a glance tells you if something needs attention, the same way
    // MSI Afterburner's OSD does: green = fine, yellow = getting warm/busy, red = pay attention.
    private static readonly SolidColorBrush GoodBrush = new(Color.FromRgb(0x7C, 0xFC, 0x00));
    private static readonly SolidColorBrush WarnBrush = new(Color.FromRgb(0xFF, 0xD2, 0x4D));
    private static readonly SolidColorBrush HotBrush = new(Color.FromRgb(0xFF, 0x50, 0x50));
    // No gray, and no plain white either -- pale colors wash out against a bright game scene.
    // Severity-less metrics (clock, cores, VRAM when its total is unknown) get a real
    // saturated accent color instead.
    private static readonly SolidColorBrush NeutralBrush = new(Color.FromRgb(0x29, 0xB6, 0xF6));
    private static readonly SolidColorBrush InfoBrush = new(Color.FromRgb(0x29, 0xB6, 0xF6));

    static HudViewModel()
    {
        GoodBrush.Freeze();
        WarnBrush.Freeze();
        HotBrush.Freeze();
        NeutralBrush.Freeze();
        InfoBrush.Freeze();
    }

    private static Brush UsageBrush(double percent) => percent switch
    {
        >= 85 => HotBrush,
        >= 60 => WarnBrush,
        _ => GoodBrush
    };

    private static Brush TempBrush(double? celsius) => celsius switch
    {
        null => NeutralBrush,
        >= 85 => HotBrush,
        >= 70 => WarnBrush,
        _ => GoodBrush
    };

    private Brush _cpuBrush = GoodBrush;
    public Brush CpuBrush { get => _cpuBrush; private set => SetField(ref _cpuBrush, value); }

    private Brush _gpuBrush = GoodBrush;
    public Brush GpuBrush { get => _gpuBrush; private set => SetField(ref _gpuBrush, value); }

    private Brush _gpuTempBrush = NeutralBrush;
    public Brush GpuTempBrush { get => _gpuTempBrush; private set => SetField(ref _gpuTempBrush, value); }

    private Brush _cpuTempBrush = NeutralBrush;
    public Brush CpuTempBrush { get => _cpuTempBrush; private set => SetField(ref _cpuTempBrush, value); }

    private Brush _ramBrush = GoodBrush;
    public Brush RamBrush { get => _ramBrush; private set => SetField(ref _ramBrush, value); }

    private Brush _vramBrush = GoodBrush;
    public Brush VramBrush { get => _vramBrush; private set => SetField(ref _vramBrush, value); }

    public sealed record CoreLine(string Text, Brush Brush);

    public void Tick()
    {
        var snapshot = _aggregator.ReadSnapshot();

        CpuText = $"CPU {snapshot.CpuUsagePercent:0}%";
        GpuText = snapshot.GpuActiveAdapterName is { } adapterName
            ? $"GPU ({adapterName}) {snapshot.GpuUsagePercent:0}%"
            : $"GPU {snapshot.GpuUsagePercent:0}%";
        CpuBrush = UsageBrush(snapshot.CpuUsagePercent);
        GpuBrush = UsageBrush(snapshot.GpuUsagePercent);

        // The real, usable total is always a little under the marketed capacity (reserved
        // firmware/BIOS memory for RAM, driver-reserved VRAM) -- rounding it to the nearest
        // whole GB shows the number on the box ("16", "12") instead of the slightly-off raw
        // one ("15.9", "11.8").
        RamText = $"RAM {snapshot.RamUsedMb / 1024.0:0.0} / {Math.Round(snapshot.RamTotalMb / 1024.0):0} GB";
        RamBrush = snapshot.RamTotalMb > 0 ? UsageBrush(100.0 * snapshot.RamUsedMb / snapshot.RamTotalMb) : InfoBrush;

        VramText = snapshot.GpuVramTotalMb > 0
            ? $"VRAM {snapshot.GpuVramUsedMb / 1024.0:0.0} / {Math.Round(snapshot.GpuVramTotalMb / 1024.0):0} GB"
            : $"VRAM {snapshot.GpuVramUsedMb / 1024.0:0.0} GB";
        VramBrush = snapshot.GpuVramTotalMb > 0 ? UsageBrush(100.0 * snapshot.GpuVramUsedMb / snapshot.GpuVramTotalMb) : InfoBrush;

        TempText = snapshot.GpuTemperatureCelsius.HasValue
            ? $"GPU temp {snapshot.GpuTemperatureCelsius:0}C"
            : "GPU temp: N/D";
        GpuTempBrush = TempBrush(snapshot.GpuTemperatureCelsius);

        CpuTempText = snapshot.CpuTemperatureCelsius.HasValue
            ? $"CPU temp {snapshot.CpuTemperatureCelsius:0}C"
            : "CPU temp: N/D";
        CpuTempBrush = TempBrush(snapshot.CpuTemperatureCelsius);

        FanText = snapshot.GpuFanRpm.HasValue
            ? $"GPU fan {snapshot.GpuFanRpm:0} RPM"
            : "GPU fan: N/D";

        CpuCoreLines.Clear();
        if (snapshot.CpuCoreFrequenciesMhz.Length > 0)
        {
            CpuFreqText = $"CPU clock {snapshot.CpuCoreFrequenciesMhz.Average():0} MHz";

            if (_settings.ShowCpuCoresDetail)
            {
                for (var i = 0; i < snapshot.CpuCoreFrequenciesMhz.Length; i++)
                {
                    var mhz = snapshot.CpuCoreFrequenciesMhz[i];
                    CpuCoreLines.Add(new CoreLine($"Core {i}: {mhz:0} MHz", InfoBrush));
                }
            }
        }
        else
        {
            CpuFreqText = "CPU clock: N/D";
        }

        bool frameAvailable = snapshot.FrameMetricsAvailable;
        if (frameAvailable)
        {
            FpsText = $"FPS {snapshot.Fps:0}  (1% low {snapshot.Fps1PercentLow:0})";
            FrameTimeText = $"{snapshot.FrameTimeMs:0.0} ms";

            FrameTimeHistory.Add(snapshot.FrameTimeMs);
            while (FrameTimeHistory.Count > FrameHistoryLength)
            {
                FrameTimeHistory.RemoveAt(0);
            }
        }
        else
        {
            FpsText = "FPS: ejecuta como administrador";
            FrameTimeText = string.Empty;
        }

        BuildCompactText(snapshot, frameAvailable);
    }

    private void BuildCompactText(MetricsSnapshot snapshot, bool frameAvailable)
    {
        var parts = new List<string>();

        if (_settings.ShowFps)
        {
            parts.Add(frameAvailable ? $"FPS {snapshot.Fps:0} (1%L {snapshot.Fps1PercentLow:0})" : "FPS admin");
        }

        if (_settings.ShowGpuUsage)
        {
            parts.Add($"GPU {snapshot.GpuUsagePercent:0}%");
        }

        if (_settings.ShowCpuUsage)
        {
            parts.Add($"CPU {snapshot.CpuUsagePercent:0}%");
        }

        if (_settings.ShowTemp && snapshot.GpuTemperatureCelsius.HasValue)
        {
            parts.Add($"GPU {snapshot.GpuTemperatureCelsius:0}C");
        }

        if (_settings.ShowCpuTemp && snapshot.CpuTemperatureCelsius.HasValue)
        {
            parts.Add($"CPU {snapshot.CpuTemperatureCelsius:0}C");
        }

        if (_settings.ShowCpuFrequency && snapshot.CpuCoreFrequenciesMhz.Length > 0)
        {
            parts.Add($"CPU clock {snapshot.CpuCoreFrequenciesMhz.Average():0}MHz");

            if (_settings.ShowCpuCoresDetail)
            {
                var perCore = string.Join("/", snapshot.CpuCoreFrequenciesMhz.Select(mhz => $"{mhz:0}"));
                parts.Add($"Cores {perCore}MHz");
            }
        }

        if (_settings.ShowRam)
        {
            parts.Add($"RAM {snapshot.RamUsedMb / 1024.0:0.0}GB");
        }

        if (_settings.ShowVram)
        {
            parts.Add($"VRAM {snapshot.GpuVramUsedMb / 1024.0:0.0}GB");
        }

        if (_settings.ShowFan && snapshot.GpuFanRpm.HasValue)
        {
            parts.Add($"GPU fan {snapshot.GpuFanRpm:0}RPM");
        }

        CompactText = string.Join("   |   ", parts);
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

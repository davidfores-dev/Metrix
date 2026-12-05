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

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }

    // Severity colors are fixed -- never themeable, on explicit request: the whole point of a
    // glance telling you something needs attention (green = fine, amber = busy/warm, red =
    // alarm) breaks if the reading's own color can be changed to something that doesn't mean
    // that anymore. Only each row's static title/label text is themeable -- see TitleBrush.
    private static readonly Brush GoodBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x7C, 0xFC, 0x00)));
    private static readonly Brush WarnBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xD2, 0x4D)));
    private static readonly Brush HotBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x50, 0x50)));
    private static readonly Brush NeutralBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x29, 0xB6, 0xF6)));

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

    // The one themeable color: applied only to each row's title/label (e.g. "CPU", "GPU temp"),
    // cycled with the mouse wheel over the unlocked HUD (see OverlayWindow.OnMouseWheel). Never
    // applied to a telemetry value -- those always keep their fixed severity/neutral color above.
    private static readonly Color[] TitleColors =
    {
        Color.FromRgb(0xFF, 0xFF, 0xFF), // blanco (por defecto)
        Color.FromRgb(0x29, 0xB6, 0xF6), // azul
        Color.FromRgb(0x00, 0xE5, 0xFF), // cian
        Color.FromRgb(0xFF, 0xB7, 0x4D), // naranja
        Color.FromRgb(0xAB, 0x47, 0xBC), // violeta
        Color.FromRgb(0xFF, 0x80, 0xAB), // rosa
        Color.FromRgb(0xAE, 0xEA, 0x00), // lima
    };

    public static int TitleColorCount => TitleColors.Length;

    private int _appliedTitleColorIndex = -1;
    private Brush _titleBrush = Freeze(new SolidColorBrush(TitleColors[0]));
    public Brush TitleBrush { get => _titleBrush; private set => SetField(ref _titleBrush, value); }

    private void ApplyTitleColorIfChanged()
    {
        var index = Math.Clamp(_settings.TitleColorIndex, 0, TitleColors.Length - 1);
        if (index == _appliedTitleColorIndex)
        {
            return;
        }

        _appliedTitleColorIndex = index;
        TitleBrush = Freeze(new SolidColorBrush(TitleColors[index]));
    }

    // Every metric row is Title (static label, themeable) + Value (the reading, fixed severity
    // color) -- see OverlayWindow.RefreshDisplay, which renders each pair as two colored Runs
    // inside one TextBlock.
    public sealed record TitledLine(string Title, string Value, Brush ValueBrush);

    private TitledLine _fpsLine = new("FPS", "--", NeutralBrush);
    public TitledLine FpsLine { get => _fpsLine; private set => SetField(ref _fpsLine, value); }

    private string _frameTimeText = string.Empty;
    public string FrameTimeText { get => _frameTimeText; private set => SetField(ref _frameTimeText, value); }

    private TitledLine _gpuLine = new("GPU", "--%", GoodBrush);
    public TitledLine GpuLine { get => _gpuLine; private set => SetField(ref _gpuLine, value); }

    private TitledLine _cpuLine = new("CPU", "--%", GoodBrush);
    public TitledLine CpuLine { get => _cpuLine; private set => SetField(ref _cpuLine, value); }

    private TitledLine _gpuTempLine = new("GPU temp", "N/D", NeutralBrush);
    public TitledLine GpuTempLine { get => _gpuTempLine; private set => SetField(ref _gpuTempLine, value); }

    private TitledLine _cpuTempLine = new("CPU temp", "N/D", NeutralBrush);
    public TitledLine CpuTempLine { get => _cpuTempLine; private set => SetField(ref _cpuTempLine, value); }

    private TitledLine _cpuFreqLine = new("CPU clock", "N/D", NeutralBrush);
    public TitledLine CpuFreqLine { get => _cpuFreqLine; private set => SetField(ref _cpuFreqLine, value); }

    private TitledLine _ramLine = new("RAM", "--", GoodBrush);
    public TitledLine RamLine { get => _ramLine; private set => SetField(ref _ramLine, value); }

    private TitledLine _vramLine = new("VRAM", "--", GoodBrush);
    public TitledLine VramLine { get => _vramLine; private set => SetField(ref _vramLine, value); }

    private TitledLine _fanLine = new("GPU fan", "N/D", NeutralBrush);
    public TitledLine FanLine { get => _fanLine; private set => SetField(ref _fanLine, value); }

    // One line per physical core (never per logical thread), top to bottom, like Afterburner's
    // OSD -- populated only when the user enables the per-core breakdown.
    public ObservableCollection<TitledLine> CpuCoreLines { get; } = new();

    private string _compactText = string.Empty;
    public string CompactText { get => _compactText; private set => SetField(ref _compactText, value); }

    // Raw, un-overridden names as last auto-detected -- OverlayWindow.EditName reads these to
    // pre-fill the edit dialog with "what Metrix would show" even while an override is active.
    public string? LastAutoCpuName { get; private set; }
    public string? LastAutoGpuName { get; private set; }

    public void Tick()
    {
        ApplyTitleColorIfChanged();

        var snapshot = _aggregator.ReadSnapshot();

        LastAutoCpuName = snapshot.CpuName;
        LastAutoGpuName = snapshot.GpuActiveAdapterName;

        var effectiveCpuName = !string.IsNullOrWhiteSpace(_settings.CpuNameOverride)
            ? _settings.CpuNameOverride
            : snapshot.CpuName;
        var effectiveGpuName = !string.IsNullOrWhiteSpace(_settings.GpuNameOverride)
            ? _settings.GpuNameOverride
            : snapshot.GpuActiveAdapterName;

        // Shared by every CPU/GPU-titled row below (usage, temp, clock) so the model name
        // doesn't have to be repeated per-metric -- one override edited once covers all of them.
        // Gated by ShowHardwareNames (Settings checkbox): detection still runs either way (the
        // click-to-edit dialog needs LastAutoCpuName/GpuName regardless), only the label itself
        // is hidden when turned off.
        var cpuLabel = _settings.ShowHardwareNames && effectiveCpuName is { } cpuName ? $" ({cpuName})" : string.Empty;
        var gpuLabel = _settings.ShowHardwareNames && effectiveGpuName is { } gpuName ? $" ({gpuName})" : string.Empty;

        CpuLine = new TitledLine($"CPU{cpuLabel}", $"{snapshot.CpuUsagePercent:0}%", UsageBrush(snapshot.CpuUsagePercent));
        GpuLine = new TitledLine($"GPU{gpuLabel}", $"{snapshot.GpuUsagePercent:0}%", UsageBrush(snapshot.GpuUsagePercent));

        // The real, usable total is always a little under the marketed capacity (reserved
        // firmware/BIOS memory for RAM, driver-reserved VRAM) -- rounding it to the nearest
        // whole GB shows the number on the box ("16", "12") instead of the slightly-off raw
        // one ("15.9", "11.8").
        var ramValue = $"{snapshot.RamUsedMb / 1024.0:0.0} / {Math.Round(snapshot.RamTotalMb / 1024.0):0} GB";
        var ramBrush = snapshot.RamTotalMb > 0 ? UsageBrush(100.0 * snapshot.RamUsedMb / snapshot.RamTotalMb) : NeutralBrush;
        RamLine = new TitledLine("RAM", ramValue, ramBrush);

        var vramValue = snapshot.GpuVramTotalMb > 0
            ? $"{snapshot.GpuVramUsedMb / 1024.0:0.0} / {Math.Round(snapshot.GpuVramTotalMb / 1024.0):0} GB"
            : $"{snapshot.GpuVramUsedMb / 1024.0:0.0} GB";
        var vramBrush = snapshot.GpuVramTotalMb > 0 ? UsageBrush(100.0 * snapshot.GpuVramUsedMb / snapshot.GpuVramTotalMb) : NeutralBrush;
        VramLine = new TitledLine("VRAM", vramValue, vramBrush);

        GpuTempLine = new TitledLine(
            $"GPU temp{gpuLabel}",
            snapshot.GpuTemperatureCelsius.HasValue ? $"{snapshot.GpuTemperatureCelsius:0}C" : "N/D",
            TempBrush(snapshot.GpuTemperatureCelsius));

        CpuTempLine = new TitledLine(
            $"CPU temp{cpuLabel}",
            snapshot.CpuTemperatureCelsius.HasValue ? $"{snapshot.CpuTemperatureCelsius:0}C" : "N/D",
            TempBrush(snapshot.CpuTemperatureCelsius));

        FanLine = new TitledLine(
            "GPU fan",
            snapshot.GpuFanRpm.HasValue ? $"{snapshot.GpuFanRpm:0} RPM" : "N/D",
            NeutralBrush);

        CpuCoreLines.Clear();
        if (snapshot.CpuCoreFrequenciesMhz.Length > 0)
        {
            CpuFreqLine = new TitledLine($"CPU clock{cpuLabel}", $"{snapshot.CpuCoreFrequenciesMhz.Average():0} MHz", NeutralBrush);

            if (_settings.ShowCpuCoresDetail)
            {
                for (var i = 0; i < snapshot.CpuCoreFrequenciesMhz.Length; i++)
                {
                    var mhz = snapshot.CpuCoreFrequenciesMhz[i];
                    CpuCoreLines.Add(new TitledLine($"Core {i}", $"{mhz:0} MHz", NeutralBrush));
                }
            }
        }
        else
        {
            CpuFreqLine = new TitledLine($"CPU clock{cpuLabel}", "N/D", NeutralBrush);
        }

        bool frameAvailable = snapshot.FrameMetricsAvailable;
        if (frameAvailable)
        {
            FpsLine = new TitledLine("FPS", $"{snapshot.Fps:0}  (1% low {snapshot.Fps1PercentLow:0})", GoodBrush);
            FrameTimeText = $"{snapshot.FrameTimeMs:0.0} ms";

            FrameTimeHistory.Add(snapshot.FrameTimeMs);
            while (FrameTimeHistory.Count > FrameHistoryLength)
            {
                FrameTimeHistory.RemoveAt(0);
            }
        }
        else
        {
            FpsLine = new TitledLine("FPS", "ejecuta como administrador", NeutralBrush);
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

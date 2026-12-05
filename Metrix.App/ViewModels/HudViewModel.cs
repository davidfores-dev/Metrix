using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using Metrix.App.Models;
using Metrix.App.Services;
using Metrix.App.Services.Gpu;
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

    // Red is reserved strictly for a genuine alarm (a dangerously high temperature) -- every
    // other reading is colored by hardware brand instead of by severity: a lighter sub-tone of
    // the title's own vendor color (see CpuValueBrush/GpuValueBrush below). GoodBrush doubles as
    // NVIDIA's lighter sub-green; it's also FPS/frametime's fixed color via the GPU brushes.
    private static readonly Brush GoodBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x7C, 0xFC, 0x00)));
    private static readonly Brush HotBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x50, 0x50)));
    private static readonly Brush NeutralBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x29, 0xB6, 0xF6)));

    // Title/label colors are automatic, by hardware brand -- not user-chosen: every CPU-related
    // row (usage, temp, clock, per-core, and RAM, since it's the processor's memory) takes the
    // CPU vendor's color; every GPU-related row (usage, temp, fan, and VRAM, since it's the
    // card's own memory) takes the GPU vendor's color. FPS is fixed green regardless of either.
    private static readonly Brush IntelBlueBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x00, 0x71, 0xC5)));
    private static readonly Brush RyzenOrangeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFD, 0x63, 0x00)));
    private static readonly Brush RyzenLightOrangeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xA3, 0x66)));
    private static readonly Brush NvidiaGreenBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x76, 0xB9, 0x00)));
    private static readonly Brush AmdRedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xED, 0x1C, 0x24)));
    // A light sub-tone of AMD red for GPU *values* -- not reused from HotBrush (#FF5050), which
    // stays reserved strictly for a genuine temperature alarm; this is pinker/more rose so the
    // two don't get confused for each other. Replaces falling back to NeutralBrush's blue, which
    // visually clashed sitting right next to the red AMD GPU title.
    private static readonly Brush AmdLightRedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x64, 0x82)));

    private static Brush CpuTitleBrush(CpuVendor vendor) => vendor switch
    {
        CpuVendor.Intel => IntelBlueBrush,
        CpuVendor.Amd => RyzenOrangeBrush,
        _ => NeutralBrush
    };

    private static Brush GpuTitleBrush(GpuVendor vendor) => vendor switch
    {
        GpuVendor.Nvidia => NvidiaGreenBrush,
        GpuVendor.Amd => AmdRedBrush,
        GpuVendor.Intel => IntelBlueBrush,
        _ => NeutralBrush
    };

    // CPU-related metric VALUES (usage, clock, per-core, RAM) use a lighter sub-tone of the CPU
    // vendor's own title color, not the green/amber/red severity tiers -- NeutralBrush is
    // already a light "sub-blue", a lighter tone of IntelBlueBrush, so Intel (and unknown
    // vendors) just reuse it; Ryzen gets its own lighter sub-orange. Red stays reserved strictly
    // for a genuine alarm, which for these rows means CpuTempValueBrush below.
    private static Brush CpuValueBrush(CpuVendor vendor) => vendor switch
    {
        CpuVendor.Amd => RyzenLightOrangeBrush,
        _ => NeutralBrush
    };

    private static Brush CpuTempValueBrush(CpuVendor vendor, double? celsius) =>
        celsius >= 85 ? HotBrush : CpuValueBrush(vendor);

    // Same idea for GPU-related values: a lighter sub-tone of the GPU vendor's title color --
    // GoodBrush is already a lighter tone of NvidiaGreenBrush, so NVIDIA reuses it the same way
    // Intel reuses NeutralBrush above. AMD GPU values use AmdLightRedBrush, a lighter rose-red
    // distinct from both AmdRedBrush (title) and HotBrush (alarm).
    private static Brush GpuValueBrush(GpuVendor vendor) => vendor switch
    {
        GpuVendor.Nvidia => GoodBrush,
        GpuVendor.Amd => AmdLightRedBrush,
        _ => NeutralBrush
    };

    private static Brush GpuTempValueBrush(GpuVendor vendor, double? celsius) =>
        celsius >= 85 ? HotBrush : GpuValueBrush(vendor);

    // Every metric row is Title (static label, brand-colored by vendor) + Value (the reading,
    // fixed severity color) -- see OverlayWindow.RefreshDisplay, which renders each pair as two
    // colored Runs inside one TextBlock.
    public sealed record TitledLine(string Title, Brush TitleBrush, string Value, Brush ValueBrush);

    private TitledLine _fpsLine = new("FPS", NeutralBrush, "--", NeutralBrush);
    public TitledLine FpsLine { get => _fpsLine; private set => SetField(ref _fpsLine, value); }

    private string _frameTimeText = string.Empty;
    public string FrameTimeText { get => _frameTimeText; private set => SetField(ref _frameTimeText, value); }

    private TitledLine _gpuLine = new("GPU", NeutralBrush, "--%", GoodBrush);
    public TitledLine GpuLine { get => _gpuLine; private set => SetField(ref _gpuLine, value); }

    private TitledLine _cpuLine = new("CPU", NeutralBrush, "--%", GoodBrush);
    public TitledLine CpuLine { get => _cpuLine; private set => SetField(ref _cpuLine, value); }

    private TitledLine _gpuTempLine = new("GPU temp", NeutralBrush, "N/D", NeutralBrush);
    public TitledLine GpuTempLine { get => _gpuTempLine; private set => SetField(ref _gpuTempLine, value); }

    private TitledLine _cpuTempLine = new("CPU temp", NeutralBrush, "N/D", NeutralBrush);
    public TitledLine CpuTempLine { get => _cpuTempLine; private set => SetField(ref _cpuTempLine, value); }

    private TitledLine _cpuFreqLine = new("CPU clock", NeutralBrush, "N/D", NeutralBrush);
    public TitledLine CpuFreqLine { get => _cpuFreqLine; private set => SetField(ref _cpuFreqLine, value); }

    private TitledLine _ramLine = new("RAM", NeutralBrush, "--", GoodBrush);
    public TitledLine RamLine { get => _ramLine; private set => SetField(ref _ramLine, value); }

    private TitledLine _vramLine = new("VRAM", NeutralBrush, "--", GoodBrush);
    public TitledLine VramLine { get => _vramLine; private set => SetField(ref _vramLine, value); }

    private TitledLine _fanLine = new("GPU fan", NeutralBrush, "N/D", NeutralBrush);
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

    // _aggregator.ReadSnapshot() runs several synchronous WMI queries (CPU, GPU, VRAM,
    // sensors) that can each take tens of milliseconds. Reading that directly on the UI
    // thread blocks it for the duration, every 500ms -- including while a modal dialog (e.g.
    // the CPU/GPU name-edit box) is open and waiting for input, since DispatcherTimer keeps
    // ticking through a nested ShowDialog message loop. That's what reads as "lag" hovering,
    // clicking into, or moving the caret in that dialog. Reading the snapshot on a background
    // thread and only applying the (cheap, string-formatting-only) result back on the UI
    // thread keeps the UI thread free for the entire duration WMI is actually blocking.
    public async Task TickAsync()
    {
        var snapshot = await Task.Run(_aggregator.ReadSnapshot);
        ApplyTick(snapshot);
    }

    private void ApplyTick(MetricsSnapshot snapshot)
    {
        var cpuTitleBrush = CpuTitleBrush(snapshot.CpuVendor);
        var gpuTitleBrush = GpuTitleBrush(snapshot.GpuVendor);
        var cpuValueBrush = CpuValueBrush(snapshot.CpuVendor);
        var gpuValueBrush = GpuValueBrush(snapshot.GpuVendor);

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

        CpuLine = new TitledLine($"CPU{cpuLabel}", cpuTitleBrush, $"{snapshot.CpuUsagePercent:0}%", cpuValueBrush);
        GpuLine = new TitledLine($"GPU{gpuLabel}", gpuTitleBrush, $"{snapshot.GpuUsagePercent:0}%", gpuValueBrush);

        // The real, usable total is always a little under the marketed capacity (reserved
        // firmware/BIOS memory for RAM, driver-reserved VRAM) -- rounding it to the nearest
        // whole GB shows the number on the box ("16", "12") instead of the slightly-off raw
        // one ("15.9", "11.8").
        var ramValue = $"{snapshot.RamUsedMb / 1024.0:0.0} / {Math.Round(snapshot.RamTotalMb / 1024.0):0} GB";
        RamLine = new TitledLine("RAM", cpuTitleBrush, ramValue, cpuValueBrush);

        var vramValue = snapshot.GpuVramTotalMb > 0
            ? $"{snapshot.GpuVramUsedMb / 1024.0:0.0} / {Math.Round(snapshot.GpuVramTotalMb / 1024.0):0} GB"
            : $"{snapshot.GpuVramUsedMb / 1024.0:0.0} GB";
        VramLine = new TitledLine("VRAM", gpuTitleBrush, vramValue, gpuValueBrush);

        GpuTempLine = new TitledLine(
            $"GPU temp{gpuLabel}",
            gpuTitleBrush,
            snapshot.GpuTemperatureCelsius.HasValue ? $"{snapshot.GpuTemperatureCelsius:0}C" : "N/D",
            GpuTempValueBrush(snapshot.GpuVendor, snapshot.GpuTemperatureCelsius));

        CpuTempLine = new TitledLine(
            $"CPU temp{cpuLabel}",
            cpuTitleBrush,
            snapshot.CpuTemperatureCelsius.HasValue ? $"{snapshot.CpuTemperatureCelsius:0}C" : "N/D",
            CpuTempValueBrush(snapshot.CpuVendor, snapshot.CpuTemperatureCelsius));

        FanLine = new TitledLine(
            "GPU fan",
            gpuTitleBrush,
            snapshot.GpuFanRpm.HasValue ? $"{snapshot.GpuFanRpm:0} RPM" : "N/D",
            gpuValueBrush);

        CpuCoreLines.Clear();
        if (snapshot.CpuCoreFrequenciesMhz.Length > 0)
        {
            CpuFreqLine = new TitledLine($"CPU clock{cpuLabel}", cpuTitleBrush, $"{snapshot.CpuCoreFrequenciesMhz.Average():0} MHz", cpuValueBrush);

            if (_settings.ShowCpuCoresDetail)
            {
                for (var i = 0; i < snapshot.CpuCoreFrequenciesMhz.Length; i++)
                {
                    var mhz = snapshot.CpuCoreFrequenciesMhz[i];
                    var usage = _settings.ShowCpuCoreUsage && i < snapshot.CpuCoreUsagePercent.Length
                        ? (double?)snapshot.CpuCoreUsagePercent[i]
                        : null;

                    var value = usage.HasValue ? $"{mhz:0} MHz  {usage:0}%" : $"{mhz:0} MHz";
                    CpuCoreLines.Add(new TitledLine($"Core {i}", cpuTitleBrush, value, cpuValueBrush));
                }
            }
        }
        else
        {
            CpuFreqLine = new TitledLine($"CPU clock{cpuLabel}", cpuTitleBrush, "N/D", cpuValueBrush);
        }

        bool frameAvailable = snapshot.FrameMetricsAvailable;
        if (frameAvailable)
        {
            FpsLine = new TitledLine("FPS", gpuTitleBrush, $"{snapshot.Fps:0}  (1% low {snapshot.Fps1PercentLow:0})", gpuValueBrush);
            FrameTimeText = $"{snapshot.FrameTimeMs:0.0} ms";

            FrameTimeHistory.Add(snapshot.FrameTimeMs);
            while (FrameTimeHistory.Count > FrameHistoryLength)
            {
                FrameTimeHistory.RemoveAt(0);
            }
        }
        else
        {
            FpsLine = new TitledLine("FPS", gpuTitleBrush, "ejecuta como administrador", NeutralBrush);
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

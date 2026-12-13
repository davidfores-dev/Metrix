using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using Metrix.App.Models;
using Metrix.App.Services;
using Metrix.App.Services.Gpu;
using Metrix.App.Settings;

namespace Metrix.App.ViewModels;

public sealed class HudViewModel : INotifyPropertyChanged
{
    // Now holds real individual frame deltas (see MetricsSnapshot.RecentFrameTimesMs) instead of
    // one sample per 500ms UI tick. OverlayWindow's graph plots a trailing GraphWindowSeconds
    // (8s) window by real elapsed time, so this must hold at least that much real time even at
    // high fps -- sized for up to ~360fps with headroom (360 * 8 = 2880), not just enough for a
    // typical 60-120fps game. Too small a cap here was what made the graph collapse into one
    // corner at high fps instead of spanning the canvas: there weren't enough buffered samples
    // left to reach back the full 8 seconds.
    private const int FrameHistoryLength = 3000;

    private readonly MetricsAggregator _aggregator;
    private readonly HudSettings _settings;

    public event PropertyChangedEventHandler? PropertyChanged;

    // Each entry keeps the real wall-clock moment it was measured alongside its ms value --
    // OverlayWindow.UpdateFrameGraph plots by actual elapsed time (not by index), which is what
    // makes the line scroll at a constant, smooth rate like RTSS/Afterburner's: a redraw with
    // zero new frames doesn't jump the window, and a redraw with several new frames places each
    // at its own true time offset instead of bunching them into one step.
    public ObservableCollection<(DateTime Timestamp, double Ms)> FrameTimeHistory { get; } = new();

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

    // Parses a "#RRGGBB" Settings string into a frozen brush -- falls back to NeutralBrush if
    // whatever's stored doesn't parse (shouldn't happen via the color-picker dialog, but a
    // hand-edited settings.json could have anything in it).
    private static Brush ParseBrush(string hex)
    {
        try
        {
            return Freeze(new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)));
        }
        catch
        {
            return NeutralBrush;
        }
    }

    private Brush CpuTitleBrush(CpuVendor vendor) => _settings.UseCustomColors
        ? ParseBrush(_settings.CustomCpuTitleColor)
        : vendor switch
        {
            CpuVendor.Intel => IntelBlueBrush,
            CpuVendor.Amd => RyzenOrangeBrush,
            _ => NeutralBrush
        };

    private Brush GpuTitleBrush(GpuVendor vendor) => _settings.UseCustomColors
        ? ParseBrush(_settings.CustomGpuTitleColor)
        : vendor switch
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
    private Brush CpuValueBrush(CpuVendor vendor) => _settings.UseCustomColors
        ? ParseBrush(_settings.CustomCpuValueColor)
        : vendor switch
        {
            CpuVendor.Amd => RyzenLightOrangeBrush,
            _ => NeutralBrush
        };

    private Brush CpuTempValueBrush(CpuVendor vendor, double? celsius) =>
        celsius >= 85 ? HotBrush : CpuValueBrush(vendor);

    // Same idea for GPU-related values: a lighter sub-tone of the GPU vendor's title color --
    // GoodBrush is already a lighter tone of NvidiaGreenBrush, so NVIDIA reuses it the same way
    // Intel reuses NeutralBrush above. AMD GPU values use AmdLightRedBrush, a lighter rose-red
    // distinct from both AmdRedBrush (title) and HotBrush (alarm).
    private Brush GpuValueBrush(GpuVendor vendor) => _settings.UseCustomColors
        ? ParseBrush(_settings.CustomGpuValueColor)
        : vendor switch
        {
            GpuVendor.Nvidia => GoodBrush,
            GpuVendor.Amd => AmdLightRedBrush,
            _ => NeutralBrush
        };

    private Brush GpuTempValueBrush(GpuVendor vendor, double? celsius) =>
        celsius >= 85 ? HotBrush : GpuValueBrush(vendor);

    // A second real GPU row (its own name, usage% and VRAM in one line), colored by its own
    // vendor rather than the primary GPU's -- only built when one is actually working at the
    // same time as the primary (see MetricsSnapshot.SecondaryGpu); null otherwise, which hides
    // the row entirely instead of showing an empty/placeholder one.
    // alwaysShortName is set by the compact-mode caller -- the compact line has no room for a
    // full hardware name regardless of what UseShortHardwareNames is set to for the advanced
    // overlay, so compact always shortens, independent of that setting.
    private TitledLine? BuildSecondaryGpuLine(GpuAdapterReading? secondaryGpu, bool showName, bool alwaysShortName = false)
    {
        if (secondaryGpu is not { } gpu)
        {
            return null;
        }

        var name = alwaysShortName || _settings.UseShortHardwareNames ? ShortenHardwareName(gpu.Name) : gpu.Name;
        var label = showName ? $" ({name})" : string.Empty;

        return new TitledLine($"GPU2{label}", GpuTitleBrush(gpu.Vendor), $"{gpu.UsagePercent:0}%", GpuValueBrush(gpu.Vendor));
    }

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

    private TitledLine _gpuClockLine = new("GPU clock", NeutralBrush, "N/D", NeutralBrush);
    public TitledLine GpuClockLine { get => _gpuClockLine; private set => SetField(ref _gpuClockLine, value); }

    private TitledLine _ramLine = new("RAM", NeutralBrush, "--", GoodBrush);
    public TitledLine RamLine { get => _ramLine; private set => SetField(ref _ramLine, value); }

    private TitledLine _vramLine = new("VRAM", NeutralBrush, "--", GoodBrush);
    public TitledLine VramLine { get => _vramLine; private set => SetField(ref _vramLine, value); }

    private TitledLine _fanLine = new("GPU fan", NeutralBrush, "N/D", NeutralBrush);
    public TitledLine FanLine { get => _fanLine; private set => SetField(ref _fanLine, value); }

    // Only set when a second real GPU is actively working alongside the primary one (e.g. an
    // iGPU doing Lossless Scaling's frame generation while the dGPU above renders the game) --
    // see MetricsSnapshot.SecondaryGpu. Null the vast majority of the time, in which case
    // OverlayWindow hides the row entirely instead of showing a placeholder.
    private TitledLine? _secondaryGpuLine;
    public TitledLine? SecondaryGpuLine { get => _secondaryGpuLine; private set => SetField(ref _secondaryGpuLine, value); }

    // Same four-row shape as the primary GPU block (name+usage, temp, VRAM, fan), with the
    // second real GPU's own data -- null together with SecondaryGpuLine (single-GPU systems,
    // or the toggle is off).
    private TitledLine? _secondaryVramLine;
    public TitledLine? SecondaryVramLine { get => _secondaryVramLine; private set => SetField(ref _secondaryVramLine, value); }

    private TitledLine? _secondaryGpuTempLine;
    public TitledLine? SecondaryGpuTempLine { get => _secondaryGpuTempLine; private set => SetField(ref _secondaryGpuTempLine, value); }

    private TitledLine? _secondaryFanLine;
    public TitledLine? SecondaryFanLine { get => _secondaryFanLine; private set => SetField(ref _secondaryFanLine, value); }

    // Real-time Thunderbolt/PCIe throughput for the second GPU -- see
    // GpuMetricsService.ReadEgpuBandwidth / NvidiaEgpuBandwidthMonitor. Null unless the second
    // GPU is NVIDIA and nvidia-smi is available.
    private TitledLine? _secondaryGpuBandwidthLine;
    public TitledLine? SecondaryGpuBandwidthLine { get => _secondaryGpuBandwidthLine; private set => SetField(ref _secondaryGpuBandwidthLine, value); }

    // One line per physical core (never per logical thread), top to bottom, like Afterburner's
    // OSD -- populated only when the user enables the per-core breakdown.
    public ObservableCollection<TitledLine> CpuCoreLines { get; } = new();

    // One line per logical THREAD, every SMT sibling shown separately (e.g. 8 rows on a 4-core/
    // 8-thread CPU) -- labeled "Hilo N", deliberately distinct from CpuCoreLines' "Core N" so the
    // two are never confused, unlike Afterburner's own per-thread view (which labels every
    // logical thread "Core #N", physical or not).
    public ObservableCollection<TitledLine> CpuThreadLines { get; } = new();

    // One segment per enabled compact-mode item, in the same Title+Value brand-colored shape as
    // every Advanced-mode row -- OverlayWindow strings them together with separator Runs so the
    // single compact line gets the same per-vendor coloring the Advanced box has, instead of the
    // flat white text it had before.
    public ObservableCollection<TitledLine> CompactLines { get; } = new();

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

    // GPU vendor essentially never changes mid-session, so caching the brushes from the last
    // full (WMI) tick is enough to color FpsLine correctly without this fast path ever touching
    // WMI itself.
    private Brush _cachedGpuTitleBrush = NeutralBrush;
    private Brush _cachedGpuValueBrush = NeutralBrush;

    // Tracks whether we've ever actually computed a real FPS reading (i.e. recentFrameTimesMs
    // has had at least one non-empty batch) -- see TickFrameAsync below.
    private bool _hasEverHadFrameData;

    // Last time a batch with at least one real new frame arrived. Used to tell a brief, routine
    // gap (sub-60fps play simply not producing 2 fresh presents every 33ms poll -- keep the last
    // reading, no flicker) apart from a sustained one (the game closed, or a loading screen with
    // nothing rendering at all) -- see TickFrameAsync below.
    private DateTime _lastFrameDataTimestamp = DateTime.MinValue;
    private static readonly TimeSpan FrameDataStaleAfter = TimeSpan.FromSeconds(2);

    // FPS/frametime/graph only, read straight from the in-memory ETW present queue (no WMI) --
    // called from OverlayWindow's separate, much faster timer so the graph actually looks fluid
    // instead of only moving once every 500ms like every other (WMI-backed) row.
    public async Task TickFrameAsync()
    {
        var (fps, fps1PercentLow, frameTimeMs, recentFrames, available) =
            await Task.Run(_aggregator.ReadFrameOnly);

        // At a 33ms cadence, a tick with no new Present since the last one is routine (anything
        // under ~60fps won't have 2 fresh frames every single 33ms window) -- it means "nothing
        // to report yet", not "0 fps". Leaving FpsLine/FrameTimeText untouched keeps the last
        // real reading on screen instead of flashing to "FPS 0" every other tick, which is what
        // made both FPS and 1% low look like they were jolting/broken.
        //
        // But that guard only makes sense once we've actually shown a real reading at least once
        // -- otherwise (no game in foreground yet, e.g. sitting on the desktop) it left FpsLine
        // stuck on its construction-time placeholder ("--") forever, with FrameTimeText/the graph
        // staying completely empty, instead of showing an idle "0" like it used to. Show an
        // explicit idle reading until the first real batch arrives, then switch to the
        // keep-last-value behavior.
        if (available && recentFrames.Length == 0)
        {
            if (_hasEverHadFrameData && DateTime.Now - _lastFrameDataTimestamp < FrameDataStaleAfter)
            {
                return;
            }

            FpsLine = new TitledLine("FPS", _cachedGpuTitleBrush, "0  (1% low 0)", _cachedGpuValueBrush);
            FrameTimeText = "0.0 ms";
            return;
        }

        if (recentFrames.Length > 0)
        {
            _hasEverHadFrameData = true;
            _lastFrameDataTimestamp = DateTime.Now;
        }

        if (available)
        {
            FpsLine = new TitledLine("FPS", _cachedGpuTitleBrush, $"{fps:0}  (1% low {fps1PercentLow:0})", _cachedGpuValueBrush);
            FrameTimeText = $"{frameTimeMs:0.0} ms";

            // Each entry's Timestamp is the real one ETW captured for that present -- not
            // reconstructed/approximated -- so FrameTimeHistory stays strictly chronological
            // across tick boundaries (see FrameMetricsService.ReadFrameStats for why that matters:
            // an approximated "now minus accumulated deltas" timestamp, independently anchored
            // every tick, could occasionally land earlier than one already stored, tangling the
            // graph's line instead of drawing it left-to-right).
            foreach (var frame in recentFrames)
            {
                FrameTimeHistory.Add(frame);
            }
            while (FrameTimeHistory.Count > FrameHistoryLength)
            {
                FrameTimeHistory.RemoveAt(0);
            }
        }
        else
        {
            FpsLine = new TitledLine("FPS", _cachedGpuTitleBrush, "ejecuta como administrador", NeutralBrush);
            FrameTimeText = string.Empty;
        }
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
        // Only substitute the override when it was captured for this exact adapter -- otherwise
        // the OTHER real GPU being active would still show the first card's nickname. The
        // null-means-apply-unconditionally legacy behavior (an override set before
        // GpuNameOverrideFor existed) is only safe on a genuinely single-GPU system: with a
        // second real GPU present, "primary" can be either card from tick to tick, so a
        // legacy/unscoped override would keep showing on the wrong one half the time. Falling
        // back to the real detected name there until the user re-sets the nickname (which
        // re-captures GpuNameOverrideFor) is a correct name instead of a misleading one.
        var isMultiGpuSystem = snapshot.SecondaryGpu is not null;
        var gpuOverrideApplies = (_settings.GpuNameOverrideFor is null && !isMultiGpuSystem) ||
            string.Equals(_settings.GpuNameOverrideFor, snapshot.GpuActiveAdapterName, StringComparison.Ordinal);
        var effectiveGpuName = !string.IsNullOrWhiteSpace(_settings.GpuNameOverride) && gpuOverrideApplies
            ? _settings.GpuNameOverride
            : snapshot.GpuActiveAdapterName;

        // Compact mode has no room for a full hardware name, so it always shortens regardless
        // of UseShortHardwareNames (which only governs the advanced overlay's own rows below).
        var compactEffectiveCpuName = effectiveCpuName is { } compactRawCpuName ? ShortenHardwareName(compactRawCpuName) : null;
        var compactEffectiveGpuName = effectiveGpuName is { } compactRawGpuName ? ShortenHardwareName(compactRawGpuName) : null;

        if (_settings.UseShortHardwareNames)
        {
            effectiveCpuName = effectiveCpuName is { } rawCpuName ? ShortenHardwareName(rawCpuName) : null;
            effectiveGpuName = effectiveGpuName is { } rawGpuName ? ShortenHardwareName(rawGpuName) : null;
        }

        // Shared by every CPU/GPU-titled row below (usage, temp, clock) so the model name
        // doesn't have to be repeated per-metric -- one override edited once covers all of them.
        // Gated by ShowCpuName/ShowGpuName (Settings checkboxes): detection still runs either way
        // (the click-to-edit dialog needs LastAutoCpuName/GpuName regardless), only the label
        // itself is hidden when turned off.
        var cpuLabel = _settings.ShowCpuName && effectiveCpuName is { } cpuName ? $" ({cpuName})" : string.Empty;
        var gpuLabel = _settings.ShowGpuName && effectiveGpuName is { } gpuName ? $" ({gpuName})" : string.Empty;
        var compactCpuLabel = _settings.CompactShowCpuName && compactEffectiveCpuName is { } compactCpuName ? $" ({compactCpuName})" : string.Empty;
        var compactGpuLabel = _settings.CompactShowGpuName && compactEffectiveGpuName is { } compactGpuName ? $" ({compactGpuName})" : string.Empty;

        CpuLine = new TitledLine($"CPU{cpuLabel}", cpuTitleBrush, $"{snapshot.CpuUsagePercent:0}%", cpuValueBrush);
        GpuLine = new TitledLine($"GPU{gpuLabel}", gpuTitleBrush, $"{snapshot.GpuUsagePercent:0}%", gpuValueBrush);
        SecondaryGpuLine = _settings.ShowGpuUsage && _settings.ShowSecondaryGpu
            ? BuildSecondaryGpuLine(snapshot.SecondaryGpu, _settings.ShowGpuName)
            : null;

        if (SecondaryGpuLine is not null && snapshot.SecondaryGpu is { } secondaryGpu)
        {
            var secondaryName = _settings.UseShortHardwareNames ? ShortenHardwareName(secondaryGpu.Name) : secondaryGpu.Name;
            var secondaryLabel = _settings.ShowGpuName ? $" ({secondaryName})" : string.Empty;
            var secondaryTitleBrush = GpuTitleBrush(secondaryGpu.Vendor);
            var secondaryValueBrush = GpuValueBrush(secondaryGpu.Vendor);

            var secondaryVramValue = secondaryGpu.TotalVramMb > 0
                ? $"{secondaryGpu.UsedVramMb / 1024.0:0.0} / {Math.Round(secondaryGpu.TotalVramMb / 1024.0):0} GB"
                : $"{secondaryGpu.UsedVramMb / 1024.0:0.0} GB";
            SecondaryVramLine = new TitledLine($"VRAM2", secondaryTitleBrush, secondaryVramValue, secondaryValueBrush);

            // No per-adapter sensor route exists for a second real GPU on this kind of hybrid
            // internal+eGPU laptop (NvAPI_EnumPhysicalGPUs and LibreHardwareMonitorLib's own
            // NVAPI-backed enumeration both only exposed one of the two real cards here, see
            // GpuMetricsService/NvidiaNvApiSensorProvider) -- showing a number would misattribute
            // the one sensor reading we do have to the wrong card, exactly what this project
            // avoids elsewhere. Honest "N/D" until a real per-adapter sensor route exists.
            SecondaryGpuTempLine = new TitledLine($"GPU temp2{secondaryLabel}", secondaryTitleBrush, "N/D", secondaryValueBrush);
            SecondaryFanLine = new TitledLine("GPU fan2", secondaryTitleBrush, "N/D", secondaryValueBrush);

            SecondaryGpuBandwidthLine = _settings.ShowEgpuBandwidth && snapshot.SecondaryGpuBandwidth is { } bw
                ? new TitledLine(
                    "eGPU bus",
                    secondaryTitleBrush,
                    $"{Math.Max(bw.RxMbps, bw.TxMbps):0}/{bw.CeilingMbps:0} MB/s  (x{bw.PcieWidth} Gen{bw.PcieGen})",
                    secondaryValueBrush)
                : null;
        }
        else
        {
            SecondaryVramLine = null;
            SecondaryGpuTempLine = null;
            SecondaryFanLine = null;
            SecondaryGpuBandwidthLine = null;
        }

        // The real, usable total is always a little under the marketed capacity (reserved
        // firmware/BIOS memory for RAM, driver-reserved VRAM) -- rounding it to the nearest
        // whole GB shows the number on the box ("16", "12") instead of the slightly-off raw
        // one ("15.9", "11.8").
        var ramTotalGb = Math.Round(snapshot.RamTotalMb / 1024.0);
        var ramValue = _settings.ShowRamAsFree
            ? $"{(snapshot.RamTotalMb - snapshot.RamUsedMb) / 1024.0:0.0} GB libres"
            : $"{snapshot.RamUsedMb / 1024.0:0.0} / {ramTotalGb:0} GB";
        RamLine = new TitledLine("RAM", cpuTitleBrush, ramValue, cpuValueBrush);

        string vramValue;
        if (snapshot.GpuVramTotalMb > 0)
        {
            var vramTotalGb = Math.Round(snapshot.GpuVramTotalMb / 1024.0);
            vramValue = _settings.ShowVramAsFree
                ? $"{(snapshot.GpuVramTotalMb - snapshot.GpuVramUsedMb) / 1024.0:0.0} GB libres"
                : $"{snapshot.GpuVramUsedMb / 1024.0:0.0} / {vramTotalGb:0} GB";
        }
        else
        {
            // Can't show "free" without a known total -- falls back to used, same as before.
            vramValue = $"{snapshot.GpuVramUsedMb / 1024.0:0.0} GB";
        }
        VramLine = new TitledLine("VRAM", gpuTitleBrush, vramValue, gpuValueBrush);

        GpuTempLine = new TitledLine(
            $"GPU temp{gpuLabel}",
            gpuTitleBrush,
            snapshot.GpuTemperatureCelsius.HasValue ? $"{snapshot.GpuTemperatureCelsius:0}°C" : "N/D",
            GpuTempValueBrush(snapshot.GpuVendor, snapshot.GpuTemperatureCelsius));

        CpuTempLine = new TitledLine(
            $"CPU temp{cpuLabel}",
            cpuTitleBrush,
            snapshot.CpuTemperatureCelsius.HasValue ? $"{snapshot.CpuTemperatureCelsius:0}°C" : "N/D",
            CpuTempValueBrush(snapshot.CpuVendor, snapshot.CpuTemperatureCelsius));

        FanLine = new TitledLine(
            "GPU fan",
            gpuTitleBrush,
            snapshot.GpuFanRpm.HasValue ? $"{snapshot.GpuFanRpm:0} RPM" : "N/D",
            gpuValueBrush);

        GpuClockLine = new TitledLine(
            $"GPU clock{gpuLabel}",
            gpuTitleBrush,
            snapshot.GpuCoreClockMhz.HasValue ? $"{snapshot.GpuCoreClockMhz:0} MHz" : "N/D",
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

        CpuThreadLines.Clear();
        if (_settings.ShowCpuThreadsDetail)
        {
            for (var i = 0; i < snapshot.CpuThreadFrequenciesMhz.Length; i++)
            {
                var mhz = snapshot.CpuThreadFrequenciesMhz[i];
                var usage = _settings.ShowCpuThreadUsage && i < snapshot.CpuThreadUsagePercent.Length
                    ? (double?)snapshot.CpuThreadUsagePercent[i]
                    : null;

                var value = usage.HasValue ? $"{mhz:0} MHz  {usage:0}%" : $"{mhz:0} MHz";
                CpuThreadLines.Add(new TitledLine($"Hilo {i}", cpuTitleBrush, value, cpuValueBrush));
            }
        }

        // FpsLine/FrameTimeText/FrameTimeHistory are kept current by the separate, much faster
        // TickFrameAsync loop instead (see below) -- caching the brushes here is enough for it to
        // color FpsLine correctly without needing its own WMI-backed GPU-vendor lookup.
        _cachedGpuTitleBrush = gpuTitleBrush;
        _cachedGpuValueBrush = gpuValueBrush;
        bool frameAvailable = snapshot.FrameMetricsAvailable;

        BuildCompactLines(snapshot, frameAvailable, compactCpuLabel, compactGpuLabel, cpuTitleBrush, cpuValueBrush, gpuTitleBrush, gpuValueBrush);
    }

    // Same Title+Value brand-colored shape as every Advanced row (see TitledLine above) --
    // OverlayWindow strings these together into one line with separator Runs in between, so the
    // compact mode keeps the same per-vendor coloring instead of one flat-white string.
    private void BuildCompactLines(
        MetricsSnapshot snapshot,
        bool frameAvailable,
        string compactCpuLabel,
        string compactGpuLabel,
        Brush cpuTitleBrush,
        Brush cpuValueBrush,
        Brush gpuTitleBrush,
        Brush gpuValueBrush)
    {
        CompactLines.Clear();

        if (_settings.CompactShowFps)
        {
            var value = frameAvailable ? $"{snapshot.Fps:0} (1%L {snapshot.Fps1PercentLow:0})" : "admin";
            CompactLines.Add(new TitledLine("FPS", gpuTitleBrush, value, gpuValueBrush));
        }

        if (_settings.CompactShowGpuUsage)
        {
            CompactLines.Add(new TitledLine($"GPU{compactGpuLabel}", gpuTitleBrush, $"{snapshot.GpuUsagePercent:0}%", gpuValueBrush));

            if (_settings.CompactShowSecondaryGpu &&
                BuildSecondaryGpuLine(snapshot.SecondaryGpu, _settings.CompactShowGpuName, alwaysShortName: true) is { } secondaryLine)
            {
                CompactLines.Add(secondaryLine);
            }
        }

        if (_settings.CompactShowCpuUsage)
        {
            CompactLines.Add(new TitledLine($"CPU{compactCpuLabel}", cpuTitleBrush, $"{snapshot.CpuUsagePercent:0}%", cpuValueBrush));
        }

        if (_settings.CompactShowTemp && snapshot.GpuTemperatureCelsius.HasValue)
        {
            var value = $"{snapshot.GpuTemperatureCelsius:0}°C";
            CompactLines.Add(new TitledLine("GPU temp", gpuTitleBrush, value, GpuTempValueBrush(snapshot.GpuVendor, snapshot.GpuTemperatureCelsius)));
        }

        if (_settings.CompactShowCpuTemp && snapshot.CpuTemperatureCelsius.HasValue)
        {
            var value = $"{snapshot.CpuTemperatureCelsius:0}°C";
            CompactLines.Add(new TitledLine("CPU temp", cpuTitleBrush, value, CpuTempValueBrush(snapshot.CpuVendor, snapshot.CpuTemperatureCelsius)));
        }

        if (_settings.CompactShowGpuClock && snapshot.GpuCoreClockMhz.HasValue)
        {
            CompactLines.Add(new TitledLine("GPU clock", gpuTitleBrush, $"{snapshot.GpuCoreClockMhz:0}MHz", gpuValueBrush));
        }

        if (_settings.CompactShowCpuFrequency && snapshot.CpuCoreFrequenciesMhz.Length > 0)
        {
            CompactLines.Add(new TitledLine("CPU clock", cpuTitleBrush, $"{snapshot.CpuCoreFrequenciesMhz.Average():0}MHz", cpuValueBrush));

            if (_settings.CompactShowCpuCoresDetail)
            {
                var perCore = string.Join("/", snapshot.CpuCoreFrequenciesMhz.Select(mhz => $"{mhz:0}"));
                CompactLines.Add(new TitledLine("Cores", cpuTitleBrush, $"{perCore}MHz", cpuValueBrush));
            }

            if (_settings.CompactShowCpuThreadsDetail && snapshot.CpuThreadFrequenciesMhz.Length > 0)
            {
                var perThread = string.Join("/", snapshot.CpuThreadFrequenciesMhz.Select(mhz => $"{mhz:0}"));
                CompactLines.Add(new TitledLine("Hilos", cpuTitleBrush, $"{perThread}MHz", cpuValueBrush));
            }
        }

        if (_settings.CompactShowRam)
        {
            var compactRamTotalGb = Math.Round(snapshot.RamTotalMb / 1024.0);
            var ramValue = _settings.ShowRamAsFree
                ? $"{(snapshot.RamTotalMb - snapshot.RamUsedMb) / 1024.0:0.0}GB libres"
                : $"{snapshot.RamUsedMb / 1024.0:0.0}/{compactRamTotalGb:0}GB";
            CompactLines.Add(new TitledLine("RAM", cpuTitleBrush, ramValue, cpuValueBrush));
        }

        if (_settings.CompactShowVram)
        {
            string vramValue;
            if (_settings.ShowVramAsFree && snapshot.GpuVramTotalMb > 0)
            {
                vramValue = $"{(snapshot.GpuVramTotalMb - snapshot.GpuVramUsedMb) / 1024.0:0.0}GB libres";
            }
            else if (snapshot.GpuVramTotalMb > 0)
            {
                var compactVramTotalGb = Math.Round(snapshot.GpuVramTotalMb / 1024.0);
                vramValue = $"{snapshot.GpuVramUsedMb / 1024.0:0.0}/{compactVramTotalGb:0}GB";
            }
            else
            {
                vramValue = $"{snapshot.GpuVramUsedMb / 1024.0:0.0}GB";
            }
            CompactLines.Add(new TitledLine("VRAM", gpuTitleBrush, vramValue, gpuValueBrush));
        }

        if (_settings.CompactShowFan && snapshot.GpuFanRpm.HasValue)
        {
            CompactLines.Add(new TitledLine("GPU fan", gpuTitleBrush, $"{snapshot.GpuFanRpm:0}RPM", gpuValueBrush));
        }
    }

    // Best-effort trim of manufacturer boilerplate ("Intel(R)", "(TM)", "NVIDIA GeForce ",
    // "N-Core Processor", "CPU @ X.XXGHz") so the single-line compact HUD -- and whoever just
    // prefers it shorter in Advanced too -- isn't crowded out by the full marketing name. Falls
    // back to leaving whatever it doesn't recognize untouched; never invents a different model.
    private static string ShortenHardwareName(string name)
    {
        var result = Regex.Replace(name, @"\(R\)|\(TM\)|\(C\)", string.Empty, RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\s+CPU\s*@\s*[\d.]+\s*GHz", string.Empty, RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"\s+\d+-Core Processor", string.Empty, RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"^NVIDIA\s+GeForce\s+", string.Empty, RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"^NVIDIA\s+", string.Empty, RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"^AMD\s+Radeon\s+", string.Empty, RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"^AMD\s+", string.Empty, RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"^Intel\s+", string.Empty, RegexOptions.IgnoreCase);
        return Regex.Replace(result, @"\s{2,}", " ").Trim();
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

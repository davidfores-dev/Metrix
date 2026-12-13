using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using System.Threading.Tasks;
using Metrix.App.Models;
using Metrix.App.Native;
using Metrix.App.Services;
using Metrix.App.Settings;
using Metrix.App.ViewModels;

namespace Metrix.App;

public partial class OverlayWindow : Window
{
    private readonly HudSettings _settings;
    private readonly MetricsAggregator _aggregator;
    private readonly HudViewModel _viewModel;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _frameTimer;
    private IntPtr _hwnd;

    public OverlayWindow(HudSettings settings)
    {
        InitializeComponent();

        _settings = settings;
        _aggregator = new MetricsAggregator(_settings);
        _viewModel = new HudViewModel(_aggregator, _settings);

        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) => ApplyLayout();

        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _timer.Tick += async (_, _) => await RefreshDisplay();
        _timer.Start();

        // FPS/frametime/graph get their own much faster timer, reading only the in-memory ETW
        // present queue (no WMI) -- that's what makes the graph move fluidly, like Afterburner's,
        // instead of only updating once every 500ms along with every other (WMI-backed) row.
        //
        // Priority is Normal, not Background: Background is the lowest active priority in WPF's
        // dispatcher queue, so while a fullscreen game is hammering the CPU/GPU, this process's UI
        // thread can go a long time between actually getting a turn to run this tick. Since the
        // graph positions every point by true elapsed wall-clock time (see UpdateFrameGraph), a
        // late tick doesn't draw a wrong position -- it draws the CORRECT position all at once,
        // which is exactly what reads as "the line freezes, then jumps": the line was never wrong,
        // the redraw was just starved. Normal priority (the same priority most WPF app code and
        // input handling already runs at) keeps this tick from being starved without the visual
        // corruption that came from DispatcherPriority.Render: that priority is tied to WPF's own
        // internal layout/render pass semantics, not meant for app timers, and scheduling this
        // tick there broke the graph canvas's clipping (the line appeared to cover the whole
        // screen and stop updating until the game lost focus).
        _frameTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _frameTimer.Tick += async (_, _) => await RefreshFrameDisplay();
        _frameTimer.Start();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.SetClickThrough(_hwnd, EffectiveClickThrough());
        UpdateCursorForLockState();

        NativeMethods.RegisterToggleVisibilityHotkey(_hwnd);
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);

        // Fixes the HUD getting buried behind a game the instant it launches/takes focus,
        // instead of only recovering on the next periodic EnsureTopmost tick.
        NativeMethods.RegisterForegroundChangedHook(() =>
        {
            if (_settings.Visible)
            {
                NativeMethods.EnsureTopmost(_hwnd);
            }
        });
    }

    // The window can only receive the mouse input a drag needs when it isn't click-through, so
    // unlocking (to reposition) always wins over the ClickThroughEnabled setting -- otherwise
    // "unlocked" would still let every click fall through to the game and nothing could drag.
    private bool EffectiveClickThrough() => _settings.Locked && _settings.ClickThroughEnabled;

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WmHotkey && wParam.ToInt32() == NativeMethods.ToggleVisibilityHotkeyId)
        {
            ToggleVisible();
            handled = true;
        }

        return IntPtr.Zero;
    }

    public void ToggleVisible() => SetVisible(!_settings.Visible);

    public void SetVisible(bool visible)
    {
        _settings.Visible = visible;
        Visibility = visible ? Visibility.Visible : Visibility.Hidden;
        _settings.Save();
    }

    // Guards against two ticks' background WMI reads overlapping if one happens to take
    // longer than the 500ms interval (slow WMI call, machine under load, etc).
    private bool _refreshInProgress;

    private async Task RefreshDisplay()
    {
        if (_refreshInProgress)
        {
            return;
        }

        _refreshInProgress = true;
        try
        {
            if (_settings.Visible)
            {
                NativeMethods.EnsureTopmost(_hwnd);
            }

            await _viewModel.TickAsync();
        }
        finally
        {
            _refreshInProgress = false;
        }

        SetTitledText(GpuTextBlock, _viewModel.GpuLine);
        if (_viewModel.SecondaryGpuLine is { } secondaryGpuLine)
        {
            SetTitledText(SecondaryGpuTextBlock, secondaryGpuLine);
            SecondaryGpuTextBlock.Visibility = Visibility.Visible;

            if (_viewModel.SecondaryGpuTempLine is { } secondaryGpuTempLine && _settings.ShowTemp)
            {
                SetTitledText(SecondaryGpuTempTextBlock, secondaryGpuTempLine);
                SecondaryGpuTempTextBlock.Visibility = Visibility.Visible;
            }
            else
            {
                SecondaryGpuTempTextBlock.Visibility = Visibility.Collapsed;
            }

            if (_viewModel.SecondaryVramLine is { } secondaryVramLine && _settings.ShowVram)
            {
                SetTitledText(SecondaryGpuVramTextBlock, secondaryVramLine);
                SecondaryGpuVramTextBlock.Visibility = Visibility.Visible;
            }
            else
            {
                SecondaryGpuVramTextBlock.Visibility = Visibility.Collapsed;
            }

            if (_viewModel.SecondaryFanLine is { } secondaryFanLine && _settings.ShowFan)
            {
                SetTitledText(SecondaryGpuFanTextBlock, secondaryFanLine);
                SecondaryGpuFanTextBlock.Visibility = Visibility.Visible;
            }
            else
            {
                SecondaryGpuFanTextBlock.Visibility = Visibility.Collapsed;
            }

            if (_viewModel.SecondaryGpuBandwidthLine is { } secondaryBandwidthLine)
            {
                SetTitledText(SecondaryGpuBandwidthTextBlock, secondaryBandwidthLine);
                SecondaryGpuBandwidthTextBlock.Visibility = Visibility.Visible;
            }
            else
            {
                SecondaryGpuBandwidthTextBlock.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            SecondaryGpuTextBlock.Visibility = Visibility.Collapsed;
            SecondaryGpuTempTextBlock.Visibility = Visibility.Collapsed;
            SecondaryGpuVramTextBlock.Visibility = Visibility.Collapsed;
            SecondaryGpuFanTextBlock.Visibility = Visibility.Collapsed;
            SecondaryGpuBandwidthTextBlock.Visibility = Visibility.Collapsed;
        }
        SetTitledText(CpuTextBlock, _viewModel.CpuLine);
        SetTitledText(TempTextBlock, _viewModel.GpuTempLine);
        SetTitledText(CpuTempTextBlock, _viewModel.CpuTempLine);
        SetTitledText(CpuFreqTextBlock, _viewModel.CpuFreqLine);
        SetTitledText(RamTextBlock, _viewModel.RamLine);
        SetTitledText(VramTextBlock, _viewModel.VramLine);
        SetTitledText(FanTextBlock, _viewModel.FanLine);
        SetTitledText(GpuClockTextBlock, _viewModel.GpuClockLine);
        SetCompactText();

        RefreshCpuCoreLines();
        RefreshCpuThreadLines();
    }

    // Guards against two frame-ticks' background reads overlapping, same reasoning as
    // _refreshInProgress above but for the fast (33ms) timer.
    private bool _frameRefreshInProgress;

    // TEMP DIAGNOSTIC: actual wall-clock gap between consecutive RefreshFrameDisplay calls --
    // the 33ms DispatcherTimer interval is only a request, not a guarantee. Logs (throttled) any
    // gap much larger than that, to find out whether the "line jumps in chunks instead of
    // sliding smoothly" symptom is the tick itself running late/irregularly (software-rendering
    // redraw cost eating into the interval) rather than anything in UpdateFrameGraph's math.
    private DateTime _lastFrameTick = DateTime.MinValue;
    private DateTime _lastTickGapLog = DateTime.MinValue;

    private async Task RefreshFrameDisplay()
    {
        if (_frameRefreshInProgress)
        {
            return;
        }

        var now = DateTime.Now;
        if (_lastFrameTick != DateTime.MinValue)
        {
            var gapMs = (now - _lastFrameTick).TotalMilliseconds;
            if (gapMs > 80 && (now - _lastTickGapLog).TotalSeconds >= 1)
            {
                _lastTickGapLog = now;
                try
                {
                    System.IO.File.AppendAllText(
                        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "metrix-diag.log"),
                        $"[{now:O}] frame tick gap {gapMs:0}ms (expected ~33ms)\n");
                }
                catch
                {
                }
            }
        }
        _lastFrameTick = now;

        _frameRefreshInProgress = true;
        try
        {
            await _viewModel.TickFrameAsync();
        }
        finally
        {
            _frameRefreshInProgress = false;
        }

        SetTitledText(FpsTextBlock, _viewModel.FpsLine);
        FrameTimeTextBlock.Text = _viewModel.FrameTimeText;
        UpdateFrameGraph();
    }

    /// <summary>Renders a title+value row as two colored, bold Runs: the title in its
    /// hardware-brand color, the value in its own fixed (never themeable) severity color.</summary>
    private static void SetTitledText(TextBlock block, HudViewModel.TitledLine line)
    {
        block.Inlines.Clear();
        block.Inlines.Add(new Run(line.Title) { Foreground = line.TitleBrush, FontWeight = FontWeights.Bold });
        block.Inlines.Add(new Run(" " + line.Value) { Foreground = line.ValueBrush, FontWeight = FontWeights.Bold });
    }

    /// <summary>Same per-item coloring as every Advanced row, strung into the one compact line
    /// with a plain-white separator Run between items instead of the single flat-white string
    /// this used to be.</summary>
    private void SetCompactText()
    {
        CompactTextBlock.Inlines.Clear();
        var lines = _viewModel.CompactLines;
        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0)
            {
                CompactTextBlock.Inlines.Add(new Run("   |   ") { Foreground = System.Windows.Media.Brushes.White });
            }

            CompactTextBlock.Inlines.Add(new Run(lines[i].Title) { Foreground = lines[i].TitleBrush, FontWeight = FontWeights.Bold });
            CompactTextBlock.Inlines.Add(new Run(" " + lines[i].Value) { Foreground = lines[i].ValueBrush, FontWeight = FontWeights.Bold });
        }
    }

    private void RefreshCpuCoreLines()
    {
        CpuCoresDetailPanel.Children.Clear();
        if (!_settings.ShowCpuFrequency || !_settings.ShowCpuCoresDetail)
        {
            return;
        }

        foreach (var line in _viewModel.CpuCoreLines)
        {
            var block = new TextBlock
            {
                FontFamily = CpuFreqTextBlock.FontFamily,
                FontSize = 12,
                Effect = (System.Windows.Media.Effects.Effect)FindResource("TextOutline")
            };
            SetTitledText(block, line);
            CpuCoresDetailPanel.Children.Add(block);
        }
    }

    private void RefreshCpuThreadLines()
    {
        CpuThreadsDetailPanel.Children.Clear();
        if (!_settings.ShowCpuThreadsDetail)
        {
            return;
        }

        foreach (var line in _viewModel.CpuThreadLines)
        {
            var block = new TextBlock
            {
                FontFamily = CpuFreqTextBlock.FontFamily,
                FontSize = 12,
                Effect = (System.Windows.Media.Effects.Effect)FindResource("TextOutline")
            };
            SetTitledText(block, line);
            CpuThreadsDetailPanel.Children.Add(block);
        }
    }

    // Width, in seconds of real wall-clock time, that the canvas spans. A sample is positioned by
    // (now - sample.Timestamp), never by its index in the history list -- that's what makes a new
    // frame enter at the right edge and glide left at a constant rate, instead of the whole trace
    // jumping in discrete steps every redraw.
    private const double GraphWindowSeconds = 15.0;

    // Fixed Y-axis ceiling -- never recalculated from what's currently on screen. Any kind of
    // auto-scaling (by the window's max, a percentile, a short recent slice) rescales every point
    // already drawn the instant a spike enters or leaves, which makes the chart misrepresent its
    // own history from one frame to the next. 50ms is comfortably above normal frame times, so
    // ordinary play reads as a calm, nearly flat line near the bottom and a real stutter reads as
    // a tall narrow peak at its true proportional height -- a 1ms wobble moves the line ~1/50th of
    // the way up, which is correctly almost nothing; a frame slower than 50ms simply clips flat at
    // the top instead of moving the axis for everyone else.
    private const double GraphMaxMs = 50.0;

    private void UpdateFrameGraph()
    {
        // ActualWidth, not Width: the canvas now stretches to fill the card's real width (which
        // varies with whatever text line ends up longest, e.g. the GPU or CPU block) instead of
        // a hardcoded 160 that left a gap between the graph and the card's actual left/right
        // edges. Width stays NaN (unset/"auto") once the canvas stretches instead of using a
        // fixed size, so it can no longer be read directly -- ActualWidth is the real, already
        // laid-out pixel width.
        var width = FrameGraphCanvas.ActualWidth;
        var height = FrameGraphCanvas.ActualHeight;
        var now = DateTime.Now;

        // Before the first real layout pass (e.g. the very first tick after launch), ActualWidth
        // is still 0 -- dividing GraphWindowSeconds by that below to get the bucket duration would
        // produce Infinity/NaN instead of a normal small number. Nothing useful to draw yet anyway.
        if (width <= 0 || height <= 0)
        {
            FrameGraphLine.Data = null;
            return;
        }

        var history = _viewModel.FrameTimeHistory;

        // The window is a CONSTANT GraphWindowSeconds wide from the very first tick, never
        // stretched from a smaller starting value while real history is still young. A shorter,
        // growing window was tried to avoid an earlier "growing like a worm" artifact, but
        // growing it over time was itself the problem: for any bucket at fixed age "a" (real
        // seconds since it was recorded), its position is width*(1 - (elapsed-a)/W) -- when W
        // (effectiveWindowSeconds) is constant, every bucket's speed across the screen (the
        // derivative of that position w.r.t. time) is the same constant -width/W regardless of
        // its own age, true rigid-conveyor-belt motion. But while W was still growing towards
        // GraphWindowSeconds, that speed worked out to -width*a/elapsed^2 -- shrinking toward zero
        // for whichever bucket was currently oldest, meaning it visibly slowed down and let new
        // buckets entering at the right pile up behind it instead of flowing through at the same
        // steady rate ("no avanza la linea, se acumulan los puntos, se comprime" -- a "folding"
        // of the line, not a real worm). A constant W has no such slowdown: the first ever bucket
        // simply enters at the right edge and crosses to the left edge over exactly
        // GraphWindowSeconds of real time, at the exact same steady rate every other bucket ever
        // will -- the left portion is just empty until enough real time has passed to reach it,
        // which is the correct, honest picture (there IS no real data back there yet).
        var effectiveWindowSeconds = GraphWindowSeconds;
        var windowStart = now.AddSeconds(-effectiveWindowSeconds);

        // Every real per-frame sample still inside the trailing time window, nothing averaged and
        // nothing invented -- this is the same raw, one-point-per-frame data RTSS/Afterburner
        // plot, just read straight from FrameTimeHistory with no further processing yet.
        //
        // Buckets are keyed by an ABSOLUTE time slot (the sample's own timestamp divided by a
        // fixed bucket duration), not by a position recomputed every tick from "elapsed time since
        // now". That distinction is the whole fix for the "tiembla como gelatina" bug: with a
        // now-relative bucket index, the exact same two real samples can land in the same bucket
        // on one tick (so the MAX of the two wins and gets drawn) and in two adjacent buckets on
        // the very next tick purely because "now" moved on a few milliseconds -- nothing about the
        // real data changed, but which sample "wins" at a given spot flips back and forth, which
        // reads as the peak's height and slope constantly jittering. Keyed by absolute time, a
        // given real sample always belongs to the same bucket forever; only that bucket's SCREEN
        // POSITION slides smoothly to the left as time passes (a rigid scroll), so a bucket's
        // winning value never flips once established -- it only updates when a genuinely new
        // sample for that same slot arrives, which is real data, not jitter.
        var bucketDurationSeconds = GraphWindowSeconds / width;
        var bucketDurationTicks = Math.Max(1, (long)(bucketDurationSeconds * TimeSpan.TicksPerSecond));

        // The bucket "now" itself falls into is still being filled -- more real samples can land
        // in it on every subsequent tick for as long as "now" stays inside its time span. Its
        // running MAX-so-far is tracked separately (currentBucketMaxMs) rather than mixed into
        // bucketMaxByIndex below, but it is rendered with the exact same formula (the bucket's own
        // canonical start time, the same MAX-of-samples-seen value) that bucketMaxByIndex will
        // permanently hold for this same index the instant it closes -- so the transition from
        // "live" to "settled" changes nothing about how that point is drawn, no jump in either
        // direction. An earlier version instead plotted the single newest raw sample at its own
        // exact timestamp while live, then switched to the bucket-start time once settled: those
        // are two different x positions for the same bucket, so every single bucket handoff (every
        // ~93ms) jumped the tip sideways -- that's what read as "la punta parece una llama,
        // moviendose de izquierda a derecha".
        var nowBucketIndex = now.Ticks / bucketDurationTicks;
        double? currentBucketMaxMs = null;

        var bucketMaxByIndex = new Dictionary<long, double>();
        var sampleCount = 0;

        for (var i = history.Count - 1; i >= 0; i--)
        {
            var sample = history[i];
            if (sample.Timestamp < windowStart)
            {
                break;
            }

            sampleCount++;

            var bucketIndex = sample.Timestamp.Ticks / bucketDurationTicks;
            if (bucketIndex == nowBucketIndex)
            {
                if (currentBucketMaxMs is not { } currentExisting || sample.Ms > currentExisting)
                {
                    currentBucketMaxMs = sample.Ms;
                }

                continue;
            }

            // At real gameplay fps the window holds far more real samples than there are
            // buckets -- several per bucket. Taking the MAX of each bucket (never an average) is
            // what keeps a genuine spike fully visible while collapsing jitter that would land on
            // the very same pixel anyway into the single value it would actually render as; that
            // collapsing is a rendering necessity, not smoothing of real data.
            if (!bucketMaxByIndex.TryGetValue(bucketIndex, out var existing) || sample.Ms > existing)
            {
                bucketMaxByIndex[bucketIndex] = sample.Ms;
            }
        }

        if (sampleCount < 2)
        {
            FrameGraphLine.Data = null;
            return;
        }

        // A gap this wide in real TIME (expressed as a pixel distance, since x is a strictly
        // linear function of elapsed time at a fixed effectiveWindowSeconds -- a fixed time gap is
        // the same pixel gap everywhere on the axis) between two consecutive points means there is
        // nothing real to connect them with -- the line should break there instead of Path drawing
        // a straight segment across the outage (alt-tab, a loading screen, the pid-tracker still
        // debouncing a new process), which used to read as real motion -- "pinta rayas donde no
        // hay informacion". Each run of points with no outage between them becomes its own
        // separate figure, with nothing drawn in the gaps.
        const double maxGapSeconds = 0.25;
        var maxGapPixels = maxGapSeconds / effectiveWindowSeconds * width;

        var figures = new List<List<System.Windows.Point>>();
        List<System.Windows.Point>? currentFigure = null;

        void AddPoint(double x, double y)
        {
            if (currentFigure is { Count: > 0 } last && x - last[^1].X > maxGapPixels)
            {
                figures.Add(currentFigure!);
                currentFigure = null;
            }

            currentFigure ??= new List<System.Windows.Point>();
            currentFigure.Add(new System.Windows.Point(x, y));
        }

        foreach (var bucketIndex in bucketMaxByIndex.Keys.OrderBy(k => k))
        {
            // The bucket's own canonical start time (bucketIndex * bucketDurationTicks), never the
            // position of whichever sample happened to win it -- this is what makes the x position
            // a smooth, continuous function of "now" alone (a rigid left-scroll) instead of
            // something that can hop around as a different sample wins the same bucket.
            var bucketTime = new DateTime(bucketIndex * bucketDurationTicks);
            var elapsedSeconds = (now - bucketTime).TotalSeconds;
            var x = width * (1.0 - elapsedSeconds / effectiveWindowSeconds);
            if (x < 0 || x >= width)
            {
                continue;
            }

            var y = height - height * Math.Min(bucketMaxByIndex[bucketIndex] / GraphMaxMs, 1.0);
            AddPoint(x, y);
        }

        // The live tip -- the still-forming current bucket's running MAX, drawn with the exact
        // same bucket-start-time x formula used above so it lines up with no jump the instant it
        // settles into bucketMaxByIndex (see the big comment where currentBucketMaxMs is tracked).
        if (currentBucketMaxMs is { } liveMs)
        {
            var bucketTime = new DateTime(nowBucketIndex * bucketDurationTicks);
            var elapsedSeconds = (now - bucketTime).TotalSeconds;
            var x = width * (1.0 - elapsedSeconds / effectiveWindowSeconds);
            if (x >= 0 && x <= width)
            {
                var y = height - height * Math.Min(liveMs / GraphMaxMs, 1.0);
                AddPoint(x, y);
            }
        }

        if (currentFigure is { Count: > 0 })
        {
            figures.Add(currentFigure);
        }

        // The newest real sample can land anywhere from "right at the edge" to noticeably short
        // of it -- the current frame simply hasn't been read yet on this particular tick (ETW
        // delivery, however fast, is never perfectly instantaneous). Leaving the trace stop
        // wherever the last real bucket happened to land reopened a visible gap at the right edge
        // every time that happens, the same empty-looking "hueco" the Flush() fix was meant to
        // get rid of. Extending the last real point flat out to the true right edge (reusing its
        // own Ms, not inventing a new value) hides that normal one-tick lag -- but only when that
        // last point is itself recent: if the data has genuinely stopped (same outage as above,
        // just still ongoing right now), its last point can be seconds old, and stretching it all
        // the way to "now" would paint the exact same fake "everything is fine" raya this whole
        // fix is removing elsewhere.
        if (figures.Count > 0)
        {
            var lastFigure = figures[^1];
            var lastPointElapsedSeconds = effectiveWindowSeconds * (1.0 - lastFigure[^1].X / width);
            if (lastPointElapsedSeconds <= maxGapSeconds && lastFigure[^1].X < width)
            {
                lastFigure.Add(new System.Windows.Point(width, lastFigure[^1].Y));
            }
        }

        var geometry = new PathGeometry();
        foreach (var figure in figures)
        {
            if (figure.Count < 2)
            {
                // A single isolated real sample with real outages on both sides -- nothing to
                // draw a line to, so it would render as a stray dot rather than a stroke anyway.
                continue;
            }

            var pathFigure = new PathFigure { StartPoint = figure[0], IsClosed = false, IsFilled = false };
            pathFigure.Segments.Add(new PolyLineSegment(figure.Skip(1), isStroked: true));
            geometry.Figures.Add(pathFigure);
        }

        FrameGraphLine.Data = geometry;
    }

    public void SetLocked(bool locked)
    {
        _settings.Locked = locked;
        NativeMethods.SetClickThrough(_hwnd, EffectiveClickThrough());
        UpdateCursorForLockState();
        _settings.Save();
    }

    /// <summary>Re-applies click-through after a Settings change (ClickThroughEnabled toggled).</summary>
    public void ApplyClickThroughState()
    {
        NativeMethods.SetClickThrough(_hwnd, EffectiveClickThrough());
    }

    private void UpdateCursorForLockState()
    {
        // The four-direction move cursor is the user's cue that dragging is live; it only
        // shows up once unlocked, since a locked (and usually click-through) window never
        // gets real mouse-hover from WPF's input system anyway.
        Cursor = _settings.Locked ? System.Windows.Input.Cursors.Arrow : System.Windows.Input.Cursors.SizeAll;

        // An explicit Cursor on the CPU/GPU TextBlocks wins over the window's own cursor while
        // the mouse is directly over them -- an I-beam, same as any editable text, is the cue
        // that clicking there opens the name-edit dialog instead of starting a drag. Only live
        // while unlocked, same condition that lets the click actually reach this window at all.
        var nameCursor = _settings.Locked ? null : System.Windows.Input.Cursors.IBeam;
        CpuTextBlock.Cursor = nameCursor;
        GpuTextBlock.Cursor = nameCursor;
    }

    public void SetCorner(Corner corner)
    {
        _settings.Corner = corner;
        _settings.UseFreePosition = false;
        ApplyLayout();
        _settings.Save();
    }

    public void OpenSettings()
    {
        var window = new SettingsWindow(_settings, () =>
        {
            ApplyLayout();
            ApplyClickThroughState();
        })
        { Owner = this };
        window.ShowDialog();
    }

    /// <summary>
    /// Applies the current mode (advanced corner box vs. compact top bar) and per-metric
    /// visibility toggles. Called on load, after a corner/mode change, and after the
    /// settings window saves.
    /// </summary>
    public void ApplyLayout()
    {
        Visibility = _settings.Visible ? Visibility.Visible : Visibility.Hidden;
        Opacity = _settings.HudOpacity;
        UpdateCursorForLockState();

        var isCompact = _settings.Mode == Models.HudDisplayMode.Compact;

        CompactBorder.Visibility = isCompact ? Visibility.Visible : Visibility.Collapsed;
        AdvancedBorder.Visibility = isCompact ? Visibility.Collapsed : Visibility.Visible;

        ApplyRowVisibility();

        if (isCompact)
        {
            SizeToContent = SizeToContent.Height;
            Width = SystemParameters.PrimaryScreenWidth;
            Left = 0;
            Top = 0;
        }
        else
        {
            SizeToContent = SizeToContent.WidthAndHeight;
            if (_settings.UseFreePosition)
            {
                PositionAtFreeLocation();
            }
            else
            {
                PositionAtCorner();
            }
        }
    }

    private void ApplyRowVisibility()
    {
        FpsTextBlock.Visibility = ToVisibility(_settings.ShowFps);
        FrameTimeTextBlock.Visibility = ToVisibility(_settings.ShowFps);
        FrameGraphCanvas.Visibility = ToVisibility(_settings.ShowFps);
        GpuTextBlock.Visibility = ToVisibility(_settings.ShowGpuUsage);
        CpuTextBlock.Visibility = ToVisibility(_settings.ShowCpuUsage);
        TempTextBlock.Visibility = ToVisibility(_settings.ShowTemp);
        CpuTempTextBlock.Visibility = ToVisibility(_settings.ShowCpuTemp);
        CpuFreqTextBlock.Visibility = ToVisibility(_settings.ShowCpuFrequency);
        CpuCoresDetailPanel.Visibility = ToVisibility(_settings.ShowCpuFrequency && _settings.ShowCpuCoresDetail);
        CpuThreadsDetailPanel.Visibility = ToVisibility(_settings.ShowCpuThreadsDetail);
        RamTextBlock.Visibility = ToVisibility(_settings.ShowRam);
        VramTextBlock.Visibility = ToVisibility(_settings.ShowVram);
        FanTextBlock.Visibility = ToVisibility(_settings.ShowFan);
        GpuClockTextBlock.Visibility = ToVisibility(_settings.ShowGpuClock);
    }

    private static Visibility ToVisibility(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    private void PositionAtCorner()
    {
        var area = SystemParameters.WorkArea;

        Left = _settings.Corner switch
        {
            Corner.TopLeft or Corner.BottomLeft => area.Left + _settings.MarginX,
            _ => area.Right - ActualWidth - _settings.MarginX
        };

        Top = _settings.Corner switch
        {
            Corner.TopLeft or Corner.TopRight => area.Top + _settings.MarginY,
            _ => area.Bottom - ActualHeight - _settings.MarginY
        };
    }

    private bool _dragging;
    private System.Windows.Point _dragStartMouseScreen;
    private double _dragStartLeft;
    private double _dragStartTop;

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_settings.Locked)
        {
            return;
        }

        if (_settings.Mode == Models.HudDisplayMode.Compact)
        {
            // The compact bar always spans the full screen width at the top; there's
            // nothing to drag.
            return;
        }

        _dragging = true;
        _dragStartMouseScreen = PointToScreen(e.GetPosition(this));
        _dragStartLeft = Left;
        _dragStartTop = Top;
        CaptureMouse();
        e.Handled = true;
    }

    // Attached directly to CpuTextBlock/GpuTextBlock (rather than relying on
    // e.OriginalSource in the window-level handler above) because each of those renders as
    // two colored Run children (title + value) for the per-vendor colors -- clicking directly
    // on a glyph makes the Run the OriginalSource, not the TextBlock itself, which made the
    // old OriginalSource-equality check miss most clicks. A handler on the TextBlock still
    // fires during the bubble phase no matter which of its Run children was actually hit.
    //
    // Only a double-click (not a single click-and-drag) opens the dialog: a single click here
    // falls through to the window-level handler above and starts a drag like clicking anywhere
    // else on the HUD, so grabbing the box from directly over its own name text still works.
    private void OnNameTextMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_settings.Locked || e.ClickCount < 2)
        {
            return;
        }

        e.Handled = true;
        EditName(isGpu: ReferenceEquals(sender, GpuTextBlock));
    }

    private void EditName(bool isGpu)
    {
        var title = isGpu ? "Nombre de GPU" : "Nombre de CPU";
        var currentOverride = isGpu ? _settings.GpuNameOverride : _settings.CpuNameOverride;
        var autoDetected = isGpu ? _viewModel.LastAutoGpuName : _viewModel.LastAutoCpuName;

        var dialog = new EditNameDialog(title, currentOverride ?? autoDetected ?? string.Empty) { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        if (isGpu)
        {
            _settings.GpuNameOverride = dialog.ResultText;
            _settings.GpuNameOverrideFor = _viewModel.LastAutoGpuName;
        }
        else
        {
            _settings.CpuNameOverride = dialog.ResultText;
        }

        _settings.Save();
    }

    private void OnMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        var current = PointToScreen(e.GetPosition(this));
        var newLeft = _dragStartLeft + (current.X - _dragStartMouseScreen.X);
        var newTop = _dragStartTop + (current.Y - _dragStartMouseScreen.Y);

        var clamped = ClampToScreen(newLeft, newTop);
        Left = clamped.X;
        Top = clamped.Y;
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        ReleaseMouseCapture();

        // Free placement replaces the automatic corner until the user picks a corner again
        // from the tray menu (SetCorner clears UseFreePosition).
        _settings.UseFreePosition = true;
        _settings.FreePositionLeft = Left;
        _settings.FreePositionTop = Top;
        _settings.Save();
    }

    /// <summary>Keeps the whole HUD rectangle inside the screen's work area -- it must never
    /// be able to leave the screen, dragged or otherwise.</summary>
    private System.Windows.Point ClampToScreen(double left, double top)
    {
        var area = SystemParameters.WorkArea;
        var maxLeft = Math.Max(area.Left, area.Right - ActualWidth);
        var maxTop = Math.Max(area.Top, area.Bottom - ActualHeight);

        return new System.Windows.Point(
            Math.Clamp(left, area.Left, maxLeft),
            Math.Clamp(top, area.Top, maxTop));
    }

    private void PositionAtFreeLocation()
    {
        var clamped = ClampToScreen(_settings.FreePositionLeft, _settings.FreePositionTop);
        Left = clamped.X;
        Top = clamped.Y;
    }

    public void Shutdown()
    {
        _timer.Stop();
        _aggregator.Dispose();
        NativeMethods.UnregisterToggleVisibilityHotkey(_hwnd);
        NativeMethods.UnregisterForegroundChangedHook();
    }
}

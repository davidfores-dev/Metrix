using System.Collections.Generic;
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
    private double _smoothedGraphMax = 33.0;

    // Real frame deltas arrive irregularly (anything under ~60fps won't have one every single
    // 33ms redraw) -- plotting FrameTimeHistory directly made the line's scroll speed lurch
    // depending on how many (0, 1, or more) new frames happened to land in each tick. This
    // buffer instead gets exactly one sample appended per redraw, always: the newest real frame
    // time if one arrived since last redraw, otherwise a repeat of the last one -- same idea as
    // RTSS/Afterburner's own graphs, which scroll at a constant rate tied to the display, not to
    // the raw data's own (uneven) arrival rate.
    private const int GraphSampleCapacity = 260;
    private readonly List<double> _graphSamples = new();
    private double _lastPlottedFrameTime;
    private double? _lastSeenHistoryValue;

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
        _frameTimer = new DispatcherTimer(DispatcherPriority.Background)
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
        }
        else
        {
            SecondaryGpuTextBlock.Visibility = Visibility.Collapsed;
        }
        SetTitledText(CpuTextBlock, _viewModel.CpuLine);
        SetTitledText(TempTextBlock, _viewModel.GpuTempLine);
        SetTitledText(CpuTempTextBlock, _viewModel.CpuTempLine);
        SetTitledText(CpuFreqTextBlock, _viewModel.CpuFreqLine);
        SetTitledText(RamTextBlock, _viewModel.RamLine);
        SetTitledText(VramTextBlock, _viewModel.VramLine);
        SetTitledText(FanTextBlock, _viewModel.FanLine);
        SetCompactText();

        RefreshCpuCoreLines();
    }

    // Guards against two frame-ticks' background reads overlapping, same reasoning as
    // _refreshInProgress above but for the fast (33ms) timer.
    private bool _frameRefreshInProgress;

    private async Task RefreshFrameDisplay()
    {
        if (_frameRefreshInProgress)
        {
            return;
        }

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

    /// <summary>Renders a title+value row as two colored Runs: the title in its hardware-brand
    /// color, the value in its own fixed (never themeable) severity color.</summary>
    private static void SetTitledText(TextBlock block, HudViewModel.TitledLine line)
    {
        block.Inlines.Clear();
        block.Inlines.Add(new Run(line.Title) { Foreground = line.TitleBrush });
        block.Inlines.Add(new Run(" " + line.Value) { Foreground = line.ValueBrush });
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

            CompactTextBlock.Inlines.Add(new Run(lines[i].Title) { Foreground = lines[i].TitleBrush });
            CompactTextBlock.Inlines.Add(new Run(" " + lines[i].Value) { Foreground = lines[i].ValueBrush });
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
            var block = new TextBlock { FontFamily = CpuFreqTextBlock.FontFamily, FontSize = 12 };
            SetTitledText(block, line);
            CpuCoresDetailPanel.Children.Add(block);
        }
    }

    private void UpdateFrameGraph()
    {
        // Resample the irregular real-frame history onto this call's own fixed cadence: exactly
        // one sample appended per redraw, always -- the newest real frame time if one arrived
        // since the last redraw, otherwise a repeat of the last one. This is what makes the line
        // scroll at a constant, fluid rate (like RTSS/Afterburner) instead of lurching forward by
        // an uneven amount depending how many real frames happened to land in each 33ms tick.
        var history = _viewModel.FrameTimeHistory;
        if (history.Count > 0)
        {
            var newest = history[^1];
            if (_lastSeenHistoryValue is null || newest != _lastSeenHistoryValue.Value)
            {
                _lastPlottedFrameTime = newest;
                _lastSeenHistoryValue = newest;
            }
        }

        if (_lastSeenHistoryValue is not null)
        {
            _graphSamples.Add(_lastPlottedFrameTime);
            while (_graphSamples.Count > GraphSampleCapacity)
            {
                _graphSamples.RemoveAt(0);
            }
        }

        if (_graphSamples.Count < 2)
        {
            FrameGraphLine.Points.Clear();
            return;
        }

        var width = FrameGraphCanvas.Width;
        var height = FrameGraphCanvas.Height;

        // Scale to a multiple of the typical (average) frame time, not the single worst spike in
        // view: tying the axis to history.Max() meant one brief, modest-in-absolute-terms hitch
        // (e.g. 4ms baseline spiking to 8ms) redefined the whole chart's height, squashing all the
        // real, expected baseline variance into a flat-looking line. A real hitch still shows --
        // Math.Min(.../max, 1.0) below already clips anything over the scale into a flat-topped
        // peak instead of stretching the axis to fit it, same as RTSS/Afterburner's own graphs.
        var targetMax = Math.Max(_graphSamples.Average() * 2.0, 8.0);
        _smoothedGraphMax = targetMax > _smoothedGraphMax
            ? targetMax
            : Math.Max(targetMax, _smoothedGraphMax * 0.9);
        var max = _smoothedGraphMax;

        // A capped/high-FPS game's raw per-frame deltas naturally ping-pong between two close
        // values (e.g. 4.0ms / 4.3ms) purely from Windows timer-resolution quantization, not any
        // real variance -- plotted raw, that alternation reads as a constant "wobbling wave" even
        // on a perfectly steady game. A short trailing moving average cancels that frame-to-frame
        // alternation while still tracking a genuine multi-frame hitch (which lasts far longer
        // than this window) almost immediately.
        const int SmoothingWindow = 6;
        var smoothed = new double[_graphSamples.Count];
        double runningSum = 0;
        for (var i = 0; i < _graphSamples.Count; i++)
        {
            runningSum += _graphSamples[i];
            if (i >= SmoothingWindow)
            {
                runningSum -= _graphSamples[i - SmoothingWindow];
            }
            smoothed[i] = runningSum / Math.Min(i + 1, SmoothingWindow);
        }

        var points = new PointCollection();
        for (var i = 0; i < smoothed.Length; i++)
        {
            var x = width * i / (smoothed.Length - 1);
            var y = height - height * Math.Min(smoothed[i] / max, 1.0);
            points.Add(new System.Windows.Point(x, y));
        }

        FrameGraphLine.Points = points;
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
        RamTextBlock.Visibility = ToVisibility(_settings.ShowRam);
        VramTextBlock.Visibility = ToVisibility(_settings.ShowVram);
        FanTextBlock.Visibility = ToVisibility(_settings.ShowFan);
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

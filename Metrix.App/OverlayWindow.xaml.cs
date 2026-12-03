using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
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
        _timer.Tick += (_, _) => RefreshDisplay();
        _timer.Start();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.SetClickThrough(_hwnd, _settings.Locked);

        NativeMethods.RegisterToggleVisibilityHotkey(_hwnd);
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
    }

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

    private void RefreshDisplay()
    {
        if (_settings.Visible)
        {
            NativeMethods.EnsureTopmost(_hwnd);
        }

        _viewModel.Tick();

        FpsTextBlock.Text = _viewModel.FpsText;
        FrameTimeTextBlock.Text = _viewModel.FrameTimeText;
        GpuTextBlock.Text = _viewModel.GpuText;
        GpuTextBlock.Foreground = _viewModel.GpuBrush;
        CpuTextBlock.Text = _viewModel.CpuText;
        CpuTextBlock.Foreground = _viewModel.CpuBrush;
        TempTextBlock.Text = _viewModel.TempText;
        TempTextBlock.Foreground = _viewModel.GpuTempBrush;
        CpuTempTextBlock.Text = _viewModel.CpuTempText;
        CpuTempTextBlock.Foreground = _viewModel.CpuTempBrush;
        CpuFreqTextBlock.Text = _viewModel.CpuFreqText;
        RamTextBlock.Text = _viewModel.RamText;
        RamTextBlock.Foreground = _viewModel.RamBrush;
        VramTextBlock.Text = _viewModel.VramText;
        VramTextBlock.Foreground = _viewModel.VramBrush;
        FanTextBlock.Text = _viewModel.FanText;
        CompactTextBlock.Text = _viewModel.CompactText;

        RefreshCpuCoreLines();
        UpdateFrameGraph();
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
            CpuCoresDetailPanel.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = line.Text,
                Foreground = line.Brush,
                FontFamily = CpuFreqTextBlock.FontFamily,
                FontSize = 10
            });
        }
    }

    private void UpdateFrameGraph()
    {
        var history = _viewModel.FrameTimeHistory;
        if (history.Count < 2)
        {
            FrameGraphLine.Points.Clear();
            return;
        }

        var width = FrameGraphCanvas.Width;
        var height = FrameGraphCanvas.Height;
        var max = Math.Max(1.0, history.Max());

        var points = new PointCollection();
        for (var i = 0; i < history.Count; i++)
        {
            var x = width * i / (history.Count - 1);
            var y = height - height * Math.Min(history[i] / max, 1.0);
            points.Add(new System.Windows.Point(x, y));
        }

        FrameGraphLine.Points = points;
    }

    public void SetLocked(bool locked)
    {
        _settings.Locked = locked;
        NativeMethods.SetClickThrough(_hwnd, locked);
        _settings.Save();
    }

    public void SetCorner(Corner corner)
    {
        _settings.Corner = corner;
        ApplyLayout();
        _settings.Save();
    }

    public void OpenSettings()
    {
        var window = new SettingsWindow(_settings, ApplyLayout) { Owner = this };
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
            PositionAtCorner();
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

        DragMove();
        SnapToNearestCorner();
    }

    private void SnapToNearestCorner()
    {
        var area = SystemParameters.WorkArea;
        var centerX = Left + ActualWidth / 2;
        var centerY = Top + ActualHeight / 2;

        var isLeft = centerX < area.Left + area.Width / 2;
        var isTop = centerY < area.Top + area.Height / 2;

        _settings.Corner = (isLeft, isTop) switch
        {
            (true, true) => Corner.TopLeft,
            (false, true) => Corner.TopRight,
            (true, false) => Corner.BottomLeft,
            _ => Corner.BottomRight
        };

        PositionAtCorner();
        _settings.Save();
    }

    public void Shutdown()
    {
        _timer.Stop();
        _aggregator.Dispose();
        NativeMethods.UnregisterToggleVisibilityHotkey(_hwnd);
    }
}

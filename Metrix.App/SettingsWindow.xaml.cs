using System.Windows;
using System.Windows.Input;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using Metrix.App.Models;
using Metrix.App.Services;
using Metrix.App.Settings;

namespace Metrix.App;

public partial class SettingsWindow : Window
{
    private readonly HudSettings _settings;
    private readonly Action _onApplied;

    private string _cpuTitleColor;
    private string _cpuValueColor;
    private string _gpuTitleColor;
    private string _gpuValueColor;

    public SettingsWindow(HudSettings settings, Action onApplied)
    {
        InitializeComponent();

        _settings = settings;
        _onApplied = onApplied;

        VisibleCheck.IsChecked = settings.Visible;
        ClickThroughCheck.IsChecked = settings.ClickThroughEnabled;
        CheckUpdatesCheck.IsChecked = settings.CheckForUpdatesOnStartup;

        OpacitySlider.Value = settings.HudOpacity;
        UpdateOpacityValueText();

        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        VersionText.Text = version is null ? string.Empty : $"v{version.ToString(3)}";

        AdvancedModeRadio.IsChecked = settings.Mode == HudDisplayMode.Advanced;
        CompactModeRadio.IsChecked = settings.Mode == HudDisplayMode.Compact;

        ShortNamesCheck.IsChecked = settings.UseShortHardwareNames;

        _cpuTitleColor = settings.CustomCpuTitleColor;
        _cpuValueColor = settings.CustomCpuValueColor;
        _gpuTitleColor = settings.CustomGpuTitleColor;
        _gpuValueColor = settings.CustomGpuValueColor;
        CpuTitleColorSwatch.Background = BrushFromHex(_cpuTitleColor);
        CpuValueColorSwatch.Background = BrushFromHex(_cpuValueColor);
        GpuTitleColorSwatch.Background = BrushFromHex(_gpuTitleColor);
        GpuValueColorSwatch.Background = BrushFromHex(_gpuValueColor);
        DefaultColorsRadio.IsChecked = !settings.UseCustomColors;
        CustomColorsRadio.IsChecked = settings.UseCustomColors;
        CustomColorsPanel.Visibility = settings.UseCustomColors ? Visibility.Visible : Visibility.Collapsed;

        ShowFpsCheck.IsChecked = settings.ShowFps;
        CompactShowFpsCheck.IsChecked = settings.CompactShowFps;
        ShowGpuUsageCheck.IsChecked = settings.ShowGpuUsage;
        CompactShowGpuUsageCheck.IsChecked = settings.CompactShowGpuUsage;
        ShowGpuNameCheck.IsChecked = settings.ShowGpuName;
        CompactShowGpuNameCheck.IsChecked = settings.CompactShowGpuName;
        ShowTempCheck.IsChecked = settings.ShowTemp;
        CompactShowTempCheck.IsChecked = settings.CompactShowTemp;
        ShowFanCheck.IsChecked = settings.ShowFan;
        CompactShowFanCheck.IsChecked = settings.CompactShowFan;
        ShowGpuClockCheck.IsChecked = settings.ShowGpuClock;
        CompactShowGpuClockCheck.IsChecked = settings.CompactShowGpuClock;
        ShowVramCheck.IsChecked = settings.ShowVram;
        CompactShowVramCheck.IsChecked = settings.CompactShowVram;
        VramAsFreeCheck.IsChecked = settings.ShowVramAsFree;
        ShowSecondaryGpuCheck.IsChecked = settings.ShowSecondaryGpu;
        CompactShowSecondaryGpuCheck.IsChecked = settings.CompactShowSecondaryGpu;
        ShowEgpuBandwidthCheck.IsChecked = settings.ShowEgpuBandwidth;

        ShowCpuUsageCheck.IsChecked = settings.ShowCpuUsage;
        CompactShowCpuUsageCheck.IsChecked = settings.CompactShowCpuUsage;
        ShowCpuNameCheck.IsChecked = settings.ShowCpuName;
        CompactShowCpuNameCheck.IsChecked = settings.CompactShowCpuName;
        ShowCpuTempCheck.IsChecked = settings.ShowCpuTemp;
        CompactShowCpuTempCheck.IsChecked = settings.CompactShowCpuTemp;
        UsePawnIoCheck.IsChecked = settings.UsePawnIoForCpuTemp;
        ShowCpuFreqCheck.IsChecked = settings.ShowCpuFrequency;
        CompactShowCpuFreqCheck.IsChecked = settings.CompactShowCpuFrequency;
        ShowCpuCoresDetailCheck.IsChecked = settings.ShowCpuCoresDetail;
        CompactShowCpuCoresDetailCheck.IsChecked = settings.CompactShowCpuCoresDetail;
        ShowCpuCoreUsageCheck.IsChecked = settings.ShowCpuCoreUsage;
        ShowCpuThreadsDetailCheck.IsChecked = settings.ShowCpuThreadsDetail;
        CompactShowCpuThreadsDetailCheck.IsChecked = settings.CompactShowCpuThreadsDetail;
        ShowCpuThreadUsageCheck.IsChecked = settings.ShowCpuThreadUsage;
        ShowRamCheck.IsChecked = settings.ShowRam;
        CompactShowRamCheck.IsChecked = settings.CompactShowRam;
        RamAsFreeCheck.IsChecked = settings.ShowRamAsFree;
    }

    private static SolidColorBrush BrushFromHex(string hex) =>
        new((Color)ColorConverter.ConvertFromString(hex));

    private void UpdateOpacityValueText() =>
        OpacityValueText.Text = $"{OpacitySlider.Value * 100:F0}%";

    // Live-applies like every other instant-apply control in this window (colors, click-through)
    // -- dragging the slider is meant to show the HUD's actual see-through-ness right away.
    private void OnOpacitySliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // The Slider's Minimum="0.15" in XAML coerces its default Value (0) up into range the
        // instant InitializeComponent() sets that property -- which fires this handler before
        // the constructor body has run at all, so _settings is still null and OpacityValueText
        // hasn't even been assigned yet (it's declared later in the XAML). That's what crashed
        // every single time Settings was opened. The constructor's own
        // "OpacitySlider.Value = settings.HudOpacity" line right after InitializeComponent()
        // re-raises this for real once construction is actually done.
        if (_settings is null)
        {
            return;
        }

        UpdateOpacityValueText();
        _settings.HudOpacity = OpacitySlider.Value;
        _settings.Save();
        _onApplied();
    }

    private void OnResetOpacityClicked(object sender, RoutedEventArgs e)
    {
        // 1.0 is how every existing install already looks (fully opaque) -- "default" here
        // means "same as before this setting existed", not an arbitrary preset.
        OpacitySlider.Value = 1.0;
    }

    private void OnColorModeChanged(object sender, RoutedEventArgs e)
    {
        CustomColorsPanel.Visibility = CustomColorsRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ApplyCustomColorsLive();
    }

    // Applies the in-progress color choices straight to the live settings/HUD, instead of
    // waiting for "Guardar" -- picking a color (or switching Predeterminado/Personalizado) is
    // meant to be seen instantly, same as every other instant-apply control in this window.
    private void ApplyCustomColorsLive()
    {
        _settings.UseCustomColors = CustomColorsRadio.IsChecked == true;
        _settings.CustomCpuTitleColor = _cpuTitleColor;
        _settings.CustomCpuValueColor = _cpuValueColor;
        _settings.CustomGpuTitleColor = _gpuTitleColor;
        _settings.CustomGpuValueColor = _gpuValueColor;
        _settings.Save();
        _onApplied();
    }

    // Opens the native Windows color-picker dialog (its "Define Custom Colors" panel is the
    // Photoshop-style hue/saturation matrix the user asked for) pre-set to the current color,
    // and returns the chosen one as "#RRGGBB", or null if the user cancelled.
    private static string? PickColor(string currentHex)
    {
        using var dialog = new System.Windows.Forms.ColorDialog
        {
            FullOpen = true,
            Color = System.Drawing.ColorTranslator.FromHtml(currentHex)
        };

        return dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK
            ? $"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}"
            : null;
    }

    private void OnCpuTitleColorClicked(object sender, MouseButtonEventArgs e)
    {
        if (PickColor(_cpuTitleColor) is { } hex)
        {
            _cpuTitleColor = hex;
            CpuTitleColorSwatch.Background = BrushFromHex(hex);
            ApplyCustomColorsLive();
        }
    }

    private void OnCpuValueColorClicked(object sender, MouseButtonEventArgs e)
    {
        if (PickColor(_cpuValueColor) is { } hex)
        {
            _cpuValueColor = hex;
            CpuValueColorSwatch.Background = BrushFromHex(hex);
            ApplyCustomColorsLive();
        }
    }

    private void OnGpuTitleColorClicked(object sender, MouseButtonEventArgs e)
    {
        if (PickColor(_gpuTitleColor) is { } hex)
        {
            _gpuTitleColor = hex;
            GpuTitleColorSwatch.Background = BrushFromHex(hex);
            ApplyCustomColorsLive();
        }
    }

    private void OnGpuValueColorClicked(object sender, MouseButtonEventArgs e)
    {
        if (PickColor(_gpuValueColor) is { } hex)
        {
            _gpuValueColor = hex;
            GpuValueColorSwatch.Background = BrushFromHex(hex);
            ApplyCustomColorsLive();
        }
    }

    private async void OnUsePawnIoClicked(object sender, RoutedEventArgs e)
    {
        if (UsePawnIoCheck.IsChecked != true || PawnIoInstaller.IsInstalled())
        {
            return;
        }

        var result = System.Windows.MessageBox.Show(
            this,
            "La temperatura real de CPU necesita instalar PawnIO, un controlador firmado y de " +
            "código abierto (github.com/namazso/PawnIO) que solo permite lecturas puntuales de " +
            "los registros térmicos del procesador. Se descargará el instalador oficial desde " +
            "GitHub y se abrirá para que lo completes tú mismo (con su propio aviso de UAC).\n\n" +
            "¿Descargar e iniciar el instalador oficial de PawnIO ahora?",
            "Instalar PawnIO",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result != MessageBoxResult.Yes)
        {
            UsePawnIoCheck.IsChecked = false;
            return;
        }

        var launched = await PawnIoInstaller.DownloadAndLaunchOfficialInstallerAsync();
        if (!launched)
        {
            System.Windows.MessageBox.Show(
                this,
                "No se pudo verificar la firma del instalador descargado, así que no se ha " +
                "iniciado. Puedes instalarlo manualmente desde pawnio.eu.",
                "Instalación cancelada",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            UsePawnIoCheck.IsChecked = false;
        }
    }

    private void OnSaveClicked(object sender, RoutedEventArgs e)
    {
        _settings.Visible = VisibleCheck.IsChecked == true;
        _settings.ClickThroughEnabled = ClickThroughCheck.IsChecked == true;
        _settings.CheckForUpdatesOnStartup = CheckUpdatesCheck.IsChecked == true;
        _settings.HudOpacity = OpacitySlider.Value;
        _settings.Mode = CompactModeRadio.IsChecked == true ? HudDisplayMode.Compact : HudDisplayMode.Advanced;

        _settings.UseShortHardwareNames = ShortNamesCheck.IsChecked == true;

        _settings.UseCustomColors = CustomColorsRadio.IsChecked == true;
        _settings.CustomCpuTitleColor = _cpuTitleColor;
        _settings.CustomCpuValueColor = _cpuValueColor;
        _settings.CustomGpuTitleColor = _gpuTitleColor;
        _settings.CustomGpuValueColor = _gpuValueColor;

        _settings.ShowFps = ShowFpsCheck.IsChecked == true;
        _settings.CompactShowFps = CompactShowFpsCheck.IsChecked == true;
        _settings.ShowGpuUsage = ShowGpuUsageCheck.IsChecked == true;
        _settings.CompactShowGpuUsage = CompactShowGpuUsageCheck.IsChecked == true;
        _settings.ShowGpuName = ShowGpuNameCheck.IsChecked == true;
        _settings.CompactShowGpuName = CompactShowGpuNameCheck.IsChecked == true;
        _settings.ShowTemp = ShowTempCheck.IsChecked == true;
        _settings.CompactShowTemp = CompactShowTempCheck.IsChecked == true;
        _settings.ShowFan = ShowFanCheck.IsChecked == true;
        _settings.CompactShowFan = CompactShowFanCheck.IsChecked == true;
        _settings.ShowGpuClock = ShowGpuClockCheck.IsChecked == true;
        _settings.CompactShowGpuClock = CompactShowGpuClockCheck.IsChecked == true;
        _settings.ShowVram = ShowVramCheck.IsChecked == true;
        _settings.CompactShowVram = CompactShowVramCheck.IsChecked == true;
        _settings.ShowSecondaryGpu = ShowSecondaryGpuCheck.IsChecked == true;
        _settings.CompactShowSecondaryGpu = CompactShowSecondaryGpuCheck.IsChecked == true;
        _settings.ShowEgpuBandwidth = ShowEgpuBandwidthCheck.IsChecked == true;
        _settings.ShowVramAsFree = VramAsFreeCheck.IsChecked == true;

        _settings.ShowCpuUsage = ShowCpuUsageCheck.IsChecked == true;
        _settings.CompactShowCpuUsage = CompactShowCpuUsageCheck.IsChecked == true;
        _settings.ShowCpuName = ShowCpuNameCheck.IsChecked == true;
        _settings.CompactShowCpuName = CompactShowCpuNameCheck.IsChecked == true;
        _settings.ShowCpuTemp = ShowCpuTempCheck.IsChecked == true;
        _settings.CompactShowCpuTemp = CompactShowCpuTempCheck.IsChecked == true;
        _settings.UsePawnIoForCpuTemp = UsePawnIoCheck.IsChecked == true;
        _settings.ShowCpuFrequency = ShowCpuFreqCheck.IsChecked == true;
        _settings.CompactShowCpuFrequency = CompactShowCpuFreqCheck.IsChecked == true;
        _settings.ShowCpuCoresDetail = ShowCpuCoresDetailCheck.IsChecked == true;
        _settings.CompactShowCpuCoresDetail = CompactShowCpuCoresDetailCheck.IsChecked == true;
        _settings.ShowCpuCoreUsage = ShowCpuCoreUsageCheck.IsChecked == true;
        _settings.ShowCpuThreadsDetail = ShowCpuThreadsDetailCheck.IsChecked == true;
        _settings.CompactShowCpuThreadsDetail = CompactShowCpuThreadsDetailCheck.IsChecked == true;
        _settings.ShowCpuThreadUsage = ShowCpuThreadUsageCheck.IsChecked == true;
        _settings.ShowRam = ShowRamCheck.IsChecked == true;
        _settings.CompactShowRam = CompactShowRamCheck.IsChecked == true;
        _settings.ShowRamAsFree = RamAsFreeCheck.IsChecked == true;

        _settings.Save();
        _onApplied();
        Close();
    }
}

using System.Windows;
using Metrix.App.Models;
using Metrix.App.Settings;

namespace Metrix.App;

public partial class SettingsWindow : Window
{
    private readonly HudSettings _settings;
    private readonly Action _onApplied;

    public SettingsWindow(HudSettings settings, Action onApplied)
    {
        InitializeComponent();

        _settings = settings;
        _onApplied = onApplied;

        VisibleCheck.IsChecked = settings.Visible;
        ClickThroughCheck.IsChecked = settings.ClickThroughEnabled;

        AdvancedModeRadio.IsChecked = settings.Mode == HudDisplayMode.Advanced;
        CompactModeRadio.IsChecked = settings.Mode == HudDisplayMode.Compact;

        ShowFpsCheck.IsChecked = settings.ShowFps;
        ShowGpuUsageCheck.IsChecked = settings.ShowGpuUsage;
        ShowCpuUsageCheck.IsChecked = settings.ShowCpuUsage;
        ShowTempCheck.IsChecked = settings.ShowTemp;
        ShowCpuTempCheck.IsChecked = settings.ShowCpuTemp;
        UseHwInfoCheck.IsChecked = settings.UseHwInfoForCpuTemp;
        ShowCpuFreqCheck.IsChecked = settings.ShowCpuFrequency;
        ShowCpuCoresDetailCheck.IsChecked = settings.ShowCpuCoresDetail;
        ShowRamCheck.IsChecked = settings.ShowRam;
        ShowVramCheck.IsChecked = settings.ShowVram;
        ShowFanCheck.IsChecked = settings.ShowFan;
    }

    private void OnSaveClicked(object sender, RoutedEventArgs e)
    {
        _settings.Visible = VisibleCheck.IsChecked == true;
        _settings.ClickThroughEnabled = ClickThroughCheck.IsChecked == true;
        _settings.Mode = CompactModeRadio.IsChecked == true ? HudDisplayMode.Compact : HudDisplayMode.Advanced;

        _settings.ShowFps = ShowFpsCheck.IsChecked == true;
        _settings.ShowGpuUsage = ShowGpuUsageCheck.IsChecked == true;
        _settings.ShowCpuUsage = ShowCpuUsageCheck.IsChecked == true;
        _settings.ShowTemp = ShowTempCheck.IsChecked == true;
        _settings.ShowCpuTemp = ShowCpuTempCheck.IsChecked == true;
        _settings.UseHwInfoForCpuTemp = UseHwInfoCheck.IsChecked == true;
        _settings.ShowCpuFrequency = ShowCpuFreqCheck.IsChecked == true;
        _settings.ShowCpuCoresDetail = ShowCpuCoresDetailCheck.IsChecked == true;
        _settings.ShowRam = ShowRamCheck.IsChecked == true;
        _settings.ShowVram = ShowVramCheck.IsChecked == true;
        _settings.ShowFan = ShowFanCheck.IsChecked == true;

        _settings.Save();
        _onApplied();
        Close();
    }
}

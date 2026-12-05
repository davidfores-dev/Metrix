using System.Windows;
using Metrix.App.Models;
using Metrix.App.Services;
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
        ShowHardwareNamesCheck.IsChecked = settings.ShowHardwareNames;
        ShowTempCheck.IsChecked = settings.ShowTemp;
        ShowCpuTempCheck.IsChecked = settings.ShowCpuTemp;
        UsePawnIoCheck.IsChecked = settings.UsePawnIoForCpuTemp;
        UseHwInfoCheck.IsChecked = settings.UseHwInfoForCpuTemp;
        ShowCpuFreqCheck.IsChecked = settings.ShowCpuFrequency;
        ShowCpuCoresDetailCheck.IsChecked = settings.ShowCpuCoresDetail;
        ShowCpuCoreUsageCheck.IsChecked = settings.ShowCpuCoreUsage;
        ShowRamCheck.IsChecked = settings.ShowRam;
        ShowVramCheck.IsChecked = settings.ShowVram;
        ShowFanCheck.IsChecked = settings.ShowFan;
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
        _settings.Mode = CompactModeRadio.IsChecked == true ? HudDisplayMode.Compact : HudDisplayMode.Advanced;

        _settings.ShowFps = ShowFpsCheck.IsChecked == true;
        _settings.ShowGpuUsage = ShowGpuUsageCheck.IsChecked == true;
        _settings.ShowCpuUsage = ShowCpuUsageCheck.IsChecked == true;
        _settings.ShowHardwareNames = ShowHardwareNamesCheck.IsChecked == true;
        _settings.ShowTemp = ShowTempCheck.IsChecked == true;
        _settings.ShowCpuTemp = ShowCpuTempCheck.IsChecked == true;
        _settings.UsePawnIoForCpuTemp = UsePawnIoCheck.IsChecked == true;
        _settings.UseHwInfoForCpuTemp = UseHwInfoCheck.IsChecked == true;
        _settings.ShowCpuFrequency = ShowCpuFreqCheck.IsChecked == true;
        _settings.ShowCpuCoresDetail = ShowCpuCoresDetailCheck.IsChecked == true;
        _settings.ShowCpuCoreUsage = ShowCpuCoreUsageCheck.IsChecked == true;
        _settings.ShowRam = ShowRamCheck.IsChecked == true;
        _settings.ShowVram = ShowVramCheck.IsChecked == true;
        _settings.ShowFan = ShowFanCheck.IsChecked == true;

        _settings.Save();
        _onApplied();
        Close();
    }
}

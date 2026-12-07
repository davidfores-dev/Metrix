using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using System.Windows.Forms;
using Metrix.App.Services;
using Metrix.App.Settings;
using Application = System.Windows.Application;

namespace Metrix.App;

public partial class App : Application
{
    private const int ErrorCancelled = 1223; // User declined the UAC prompt.

    private NotifyIcon? _trayIcon;
    private OverlayWindow? _overlay;
    private Mutex? _singleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Forces WPF to composite this app's windows on the CPU instead of through the GPU.
        // The overlay is a separate, non-hooked window (by design -- that's what keeps it
        // anti-cheat-safe), so unlike RTSS/Afterburner (drawn directly into the game's own
        // already-rendering frame) it depends on Windows actually scheduling GPU time to
        // recomposite it. Confirmed today that the process never hangs (Responding stays true,
        // the ETW data pipeline keeps flowing in real time) while the overlay still visibly
        // freezes on screen only during real gameplay, never on the desktop -- that split points
        // at GPU composition contention with the game, not a bug in Metrix's own code. Rendering
        // in software removes Metrix from that contention entirely, at the cost of using CPU
        // instead of GPU to draw a handful of text rows and a 160x40 line graph, which is cheap.
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
            LogCrash(ex.ExceptionObject as Exception);
        DispatcherUnhandledException += (_, ex) =>
        {
            LogCrash(ex.Exception);
            ex.Handled = true;
        };

        try
        {
            RunStartup();
        }
        catch (Exception ex)
        {
            LogCrash(ex);
            Shutdown();
        }
    }

    private void RunStartup()
    {
        // A second Metrix process running at the same time (the user launching it twice, or a
        // redeploy that starts the new build before the old process has fully exited) would
        // show two fully independent, overlapping HUD windows -- doubling every element,
        // including the FPS/frametime graph, instead of replacing the first one. This Mutex (one
        // per machine session, named so an elevated and a non-elevated instance still see each
        // other) makes every instance past the first one exit immediately instead of running
        // alongside it.
        _singleInstanceMutex = new Mutex(true, "Global\\Metrix-SingleInstance-7F3B1C2A9E41", out var createdNew);
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        // FPS/frametime is the main reason this app exists, and it only works elevated
        // (starting a real-time ETW session needs SeSystemProfilePrivilege). Relaunch
        // elevated automatically instead of relying on the user remembering "Run as
        // administrator" every time. If they decline the UAC prompt, fall back to running
        // unelevated: every other metric still works, only FPS stays unavailable.
        if (!IsElevated() && TryRelaunchElevated())
        {
            // Release before shutting down (rather than relying on process exit to release it)
            // so the newly-launched elevated instance never has to wait on this one actually
            // finishing teardown before it can acquire the Mutex itself.
            _singleInstanceMutex.ReleaseMutex();
            Shutdown();
            return;
        }

        var settings = HudSettings.Load();
        _overlay = new OverlayWindow(settings);
        _overlay.Show();

        _trayIcon = BuildTrayIcon(_overlay, settings);

        // Fire-and-forget: never delay startup for a network call. Downloads automatically in
        // the background (per the app's GitHub-only distribution model) but only ever asks
        // before closing the running app to install it -- never replaces files underneath it.
        if (settings.CheckForUpdatesOnStartup)
        {
            _ = CheckForUpdatesAsync();
        }
    }

    private async Task CheckForUpdatesAsync()
    {
        var update = await UpdateChecker.CheckAsync();
        if (update is null)
        {
            return;
        }

        var installerPath = await UpdateChecker.DownloadInstallerAsync(update);
        if (installerPath is null)
        {
            return;
        }

        var result = System.Windows.MessageBox.Show(
            $"Hay una nueva versión de Metrix (v{update.Version}) y ya se ha descargado.\n\n" +
            "¿Reiniciar Metrix ahora para instalarla?",
            "Actualización disponible",
            MessageBoxButton.YesNo,
            MessageBoxImage.Information);

        if (result != MessageBoxResult.Yes)
        {
            return;
        }

        Process.Start(new ProcessStartInfo(installerPath)
        {
            Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
            UseShellExecute = true
        });
        Shutdown();
    }

    private static void LogCrash(Exception? ex)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "metrix-crash.log");
            File.AppendAllText(path, $"[{DateTime.Now:O}]\n{ex}\n\n");
        }
        catch
        {
            // Nothing more we can do if we can't even log.
        }
    }

    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static bool TryRelaunchElevated()
    {
        try
        {
            var exePath = Process.GetCurrentProcess().MainModule!.FileName;
            Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true, Verb = "runas" });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private NotifyIcon BuildTrayIcon(OverlayWindow overlay, HudSettings settings)
    {
        var menu = new ContextMenuStrip();

        var lockItem = new ToolStripMenuItem("Bloqueado (fijo, no se puede mover)")
        {
            CheckOnClick = true,
            Checked = settings.Locked
        };
        lockItem.Click += (_, _) => overlay.SetLocked(lockItem.Checked);
        menu.Items.Add(lockItem);

        menu.Items.Add(new ToolStripSeparator());

        var settingsItem = new ToolStripMenuItem("Configuracion...");
        settingsItem.Click += (_, _) =>
        {
            try
            {
                overlay.OpenSettings();
            }
            catch (Exception ex)
            {
                // A ToolStripMenuItem.Click handler runs inside WinForms' own exception
                // handling (NotifyIcon pulls in just enough WinForms machinery to intercept this
                // before it ever reaches our WPF DispatcherUnhandledException hook below), which
                // is what was popping that ugly "Object reference not set..." WinForms dialog
                // instead of going through LogCrash -- catching it here routes it the same place
                // every other crash goes.
                LogCrash(ex);
            }
        };
        menu.Items.Add(settingsItem);

        menu.Items.Add(new ToolStripSeparator());

        var cornerMenu = new ToolStripMenuItem("Esquina");
        AddCornerItem(cornerMenu, overlay, Models.Corner.TopLeft, "Arriba izquierda");
        AddCornerItem(cornerMenu, overlay, Models.Corner.TopRight, "Arriba derecha");
        AddCornerItem(cornerMenu, overlay, Models.Corner.BottomLeft, "Abajo izquierda");
        AddCornerItem(cornerMenu, overlay, Models.Corner.BottomRight, "Abajo derecha");
        menu.Items.Add(cornerMenu);

        menu.Items.Add(new ToolStripSeparator());

        var exitItem = new ToolStripMenuItem("Salir");
        exitItem.Click += (_, _) => Shutdown();
        menu.Items.Add(exitItem);

        return new NotifyIcon
        {
            Icon = LoadAppIcon(),
            Visible = true,
            Text = "Metrix",
            ContextMenuStrip = menu
        };
    }

    // Reuses the same Metrix.App.ico already packed into this exe as a WPF resource (via the
    // csproj's <Resource Include="Metrix.App.ico">), so the tray icon always matches the
    // window/taskbar/installer icon exactly. Loads it directly rather than via
    // Icon.ExtractAssociatedIcon: that API always returns a single fixed-size frame (the large
    // shell-icon size, ~32x32) and lets Windows re-scale it down for the tray, which blurs/mangles
    // it -- passing the small-icon size to the Icon(Stream, Size) constructor instead picks the
    // closest matching frame already baked into the .ico, so it stays crisp at tray size.
    private static System.Drawing.Icon LoadAppIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Metrix.App.ico", UriKind.Absolute);
            var streamInfo = System.Windows.Application.GetResourceStream(uri);
            if (streamInfo is not null)
            {
                using var stream = streamInfo.Stream;
                var smallSize = System.Windows.Forms.SystemInformation.SmallIconSize;
                return new System.Drawing.Icon(stream, smallSize);
            }
        }
        catch
        {
            // Fall through to the exe-association fallback below.
        }

        var exePath = System.Diagnostics.Process.GetCurrentProcess().MainModule!.FileName;
        return System.Drawing.Icon.ExtractAssociatedIcon(exePath) ?? System.Drawing.SystemIcons.Application;
    }

    private static void AddCornerItem(ToolStripMenuItem parent, OverlayWindow overlay, Models.Corner corner, string label)
    {
        var item = new ToolStripMenuItem(label);
        item.Click += (_, _) => overlay.SetCorner(corner);
        parent.DropDownItems.Add(item);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _overlay?.Shutdown();
        _trayIcon?.Dispose();
        base.OnExit(e);
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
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

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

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
        // FPS/frametime is the main reason this app exists, and it only works elevated
        // (starting a real-time ETW session needs SeSystemProfilePrivilege). Relaunch
        // elevated automatically instead of relying on the user remembering "Run as
        // administrator" every time. If they decline the UAC prompt, fall back to running
        // unelevated: every other metric still works, only FPS stays unavailable.
        if (!IsElevated() && TryRelaunchElevated())
        {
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
        settingsItem.Click += (_, _) => overlay.OpenSettings();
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
            Icon = CreateChartIcon(),
            Visible = true,
            Text = "Metrix",
            ContextMenuStrip = menu
        };
    }

    // A small monochrome line-chart glyph, drawn at runtime instead of shipping an .ico asset --
    // reads clearly at tray size on both light and dark taskbars.
    private static System.Drawing.Icon CreateChartIcon()
    {
        const int size = 32;
        using var bitmap = new System.Drawing.Bitmap(size, size);
        using (var g = System.Drawing.Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(System.Drawing.Color.Transparent);

            using var whitePen = new System.Drawing.Pen(System.Drawing.Color.White, 2.5f)
            {
                StartCap = System.Drawing.Drawing2D.LineCap.Round,
                EndCap = System.Drawing.Drawing2D.LineCap.Round,
                LineJoin = System.Drawing.Drawing2D.LineJoin.Round
            };
            using var blackOutline = new System.Drawing.Pen(System.Drawing.Color.Black, 4.5f)
            {
                StartCap = System.Drawing.Drawing2D.LineCap.Round,
                EndCap = System.Drawing.Drawing2D.LineCap.Round,
                LineJoin = System.Drawing.Drawing2D.LineJoin.Round
            };

            System.Drawing.Point[] points =
            {
                new(4, 24),
                new(11, 15),
                new(16, 20),
                new(22, 7),
                new(28, 12)
            };

            // Black outline first so the white line reads on light taskbars too, then the
            // white line on top for dark taskbars -- same approach the OS uses for its own
            // monochrome tray glyphs.
            g.DrawLines(blackOutline, points);
            g.DrawLines(whitePen, points);

            foreach (var p in points)
            {
                g.FillEllipse(System.Drawing.Brushes.White, p.X - 2, p.Y - 2, 4, 4);
            }
        }

        var handle = bitmap.GetHicon();
        return System.Drawing.Icon.FromHandle(handle);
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

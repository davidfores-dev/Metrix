using System.IO;
using System.Text.Json;
using Metrix.App.Models;
using Metrix.App.Services.Gpu;

namespace Metrix.App.Settings;

public sealed class HudSettings
{
    public Corner Corner { get; set; } = Corner.TopLeft;

    // 0: the four automatic corners touch the screen's edges directly, not floating off them.
    public int MarginX { get; set; } = 0;
    public int MarginY { get; set; } = 0;

    // Locked = can't move the HUD (tray "Bloqueado"). Independent of click-through: dragging
    // needs the window to receive mouse input, so it's forced non-click-through while unlocked
    // regardless of ClickThroughEnabled -- see OverlayWindow.EffectiveClickThrough.
    public bool Locked { get; set; } = true;

    // Whether mouse clicks pass through the HUD to the game/window behind it. Separate from
    // Locked: this is "can the game still be clicked", not "can the HUD be moved".
    public bool ClickThroughEnabled { get; set; } = true;

    // Set by a free drag (see OverlayWindow.OnMouseLeftButtonUp). When true, the HUD is placed
    // at FreePositionLeft/Top instead of snapping to Corner; picking a corner from the tray
    // menu clears it again.
    public bool UseFreePosition { get; set; } = false;
    public double FreePositionLeft { get; set; } = 0;
    public double FreePositionTop { get; set; } = 0;

    public bool Visible { get; set; } = true;
    public HudDisplayMode Mode { get; set; } = HudDisplayMode.Advanced;

    // Qué mostrar, en orden de prioridad para configurar partidas: FPS primero (imprescindible),
    // luego uso de GPU/CPU (cuello de botella), luego temperaturas; el resto es opcional.
    public bool ShowFps { get; set; } = true;
    public bool ShowGpuUsage { get; set; } = true;
    public bool ShowCpuUsage { get; set; } = true;
    public bool ShowTemp { get; set; } = true;
    public bool ShowCpuTemp { get; set; } = true;
    public bool UseHwInfoForCpuTemp { get; set; } = true;

    // Toggles the "(model name)" label on the CPU/GPU usage, temp and clock rows. On by
    // default; this just lets whoever doesn't want it turn it off without losing the detection
    // itself (the name is still read, just not displayed -- see HudViewModel.Tick).
    public bool ShowHardwareNames { get; set; } = true;

    // Off by default: unlike every other source in this app, this one needs a driver (PawnIO)
    // installed on the machine. Only turned on from Settings, with an explicit install prompt --
    // see SettingsWindow and PawnIoInstaller.
    public bool UsePawnIoForCpuTemp { get; set; } = false;

    // Null = show the auto-detected name. Set by clicking the CPU/GPU row while unlocked
    // (OverlayWindow.EditName) -- lets the user override it if they don't like the raw
    // WMI/driver string (or the laptop's dGPU/iGPU naming is confusing them).
    public string? CpuNameOverride { get; set; }
    public string? GpuNameOverride { get; set; }

    // Cycled with the mouse wheel over the unlocked HUD (see OverlayWindow.OnMouseWheel) --
    // picks one of HudViewModel.TitleColors. Only recolors each row's static title/label text
    // (e.g. "CPU", "GPU temp"); telemetry values always keep their fixed severity color.
    public int TitleColorIndex { get; set; } = 0;
    public bool ShowCpuFrequency { get; set; } = true;
    public bool ShowCpuCoresDetail { get; set; } = false;
    public bool ShowRam { get; set; } = true;
    public bool ShowVram { get; set; } = true;
    public bool ShowFan { get; set; } = true;

    private static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Metrix", "settings.json");

    public static HudSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var loaded = JsonSerializer.Deserialize<HudSettings>(json);
                if (loaded is not null)
                {
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults if the settings file is missing or corrupt.
        }

        var settings = new HudSettings();

        // No NVAPI call exposes GPU fan RPM on NVIDIA (see NvidiaNvApiSensorProvider) -- on a
        // first run with an NVIDIA GPU, default the row off rather than showing a permanent
        // "N/D". AMD (and everything else) keeps it on: fan RPM is verified working there.
        if (GpuVendorDetector.DetectPrimaryVendor() == GpuVendor.Nvidia)
        {
            settings.ShowFan = false;
        }

        return settings;
    }

    public void Save()
    {
        var dir = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(FilePath, json);
    }
}

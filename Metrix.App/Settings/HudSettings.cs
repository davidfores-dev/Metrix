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

    // Overall opacity of the HUD window itself (background, border and text together, via
    // Window.Opacity), separate from the semi-transparent background color already baked into
    // AdvancedBorder/CompactBorder -- this is the user-facing "how see-through is the whole
    // thing" control. 1.0 = fully opaque, matches every existing install's look unchanged.
    public double HudOpacity { get; set; } = 1.0;

    // On by default -- gates the fire-and-forget GitHub-release check in App.RunStartup. Never
    // delays startup or installs anything by itself either way (see UpdateChecker); this just
    // lets someone who doesn't want the network call or the "reiniciar para actualizar" prompt
    // turn it off.
    public bool CheckForUpdatesOnStartup { get; set; } = true;

    // Every item below has an Advanced-mode flag (the original name) and a Compact-mode
    // counterpart (prefixed "Compact") -- the two display modes can show a different subset of
    // items, picked independently from Settings. Qué mostrar, en orden de prioridad para
    // configurar partidas: FPS primero (imprescindible), luego uso de GPU/CPU (cuello de
    // botella), luego temperaturas; el resto es opcional.
    public bool ShowFps { get; set; } = true;
    public bool CompactShowFps { get; set; } = true;
    public bool ShowGpuUsage { get; set; } = true;
    public bool CompactShowGpuUsage { get; set; } = true;
    public bool ShowCpuUsage { get; set; } = true;
    public bool CompactShowCpuUsage { get; set; } = true;
    public bool ShowTemp { get; set; } = true;
    public bool CompactShowTemp { get; set; } = true;
    public bool ShowCpuTemp { get; set; } = true;
    public bool CompactShowCpuTemp { get; set; } = true;

    // Toggles the "(model name)" label on the GPU/CPU usage, temp and clock rows -- split in two
    // (rather than one shared flag) so each can be grouped with its own hardware's other items in
    // Settings. On by default; this just lets whoever doesn't want it turn it off without losing
    // the detection itself (the name is still read, just not displayed -- see HudViewModel.Tick).
    public bool ShowGpuName { get; set; } = true;
    public bool CompactShowGpuName { get; set; } = true;
    public bool ShowCpuName { get; set; } = true;
    public bool CompactShowCpuName { get; set; } = true;

    // Trims manufacturer boilerplate ("NVIDIA GeForce ", "(TM)", "8-Core Processor", ...) off
    // whichever name is shown above, in both modes alike -- a formatting choice, not a
    // per-mode visibility one, so there's a single flag rather than Advanced/Compact copies.
    public bool UseShortHardwareNames { get; set; } = false;

    // Off by default: every title/value row stays colored automatically by hardware brand (see
    // HudViewModel.CpuTitleBrush etc). Turning this on lets the user pick their own flat color for
    // each of the four below instead, via the Settings color-picker dialog ("matriz" / Photoshop
    // -style swatch grid) -- stored as "#RRGGBB" since that's what the dialog and
    // ColorConverter.ConvertFromString both speak natively.
    public bool UseCustomColors { get; set; } = false;
    public string CustomCpuTitleColor { get; set; } = "#0071C5";
    public string CustomCpuValueColor { get; set; } = "#29B6F6";
    public string CustomGpuTitleColor { get; set; } = "#76B900";
    public string CustomGpuValueColor { get; set; } = "#7CFC00";

    // On by default: unlike every other source in this app, this one needs a driver (PawnIO)
    // installed on the machine, but enabling the flag alone doesn't install anything -- it just
    // lets MetricsAggregator try that source (LibreHardwareMonitorCpuTempService silently
    // returns null if the driver isn't there). The actual install only ever happens from the
    // explicit Settings prompt (see OnUsePawnIoClicked and PawnIoInstaller), never automatically.
    public bool UsePawnIoForCpuTemp { get; set; } = true;

    // Null = show the auto-detected name. Set by clicking the CPU/GPU row while unlocked
    // (OverlayWindow.EditName) -- lets the user override it if they don't like the raw
    // WMI/driver string (or the laptop's dGPU/iGPU naming is confusing them).
    public string? CpuNameOverride { get; set; }
    public string? GpuNameOverride { get; set; }

    // The raw auto-detected GPU name GpuNameOverride was set for (captured at edit time). With
    // two real GPUs that can each become "the active one" (see GpuMetricsService), applying the
    // override unconditionally showed the wrong card's nickname whenever the OTHER real GPU
    // became active. Null means "set under the old single-GPU behavior, before this field
    // existed" -- applied unconditionally so existing single-GPU users see no change; it only
    // starts gating once the user edits the name again (which re-captures this field).
    public string? GpuNameOverrideFor { get; set; }

    public bool ShowCpuFrequency { get; set; } = true;
    public bool CompactShowCpuFrequency { get; set; } = true;
    public bool ShowCpuCoresDetail { get; set; } = false;
    public bool CompactShowCpuCoresDetail { get; set; } = false;

    // Only takes effect alongside ShowCpuCoresDetail -- appends each core's live usage % next
    // to its clock speed instead of showing clock alone. Advanced-only: the compact line only
    // ever lists each core's clock, never its usage, to keep the single line from running away.
    public bool ShowCpuCoreUsage { get; set; } = false;

    // Same idea as ShowCpuCoresDetail/ShowCpuCoreUsage above (one row per clock+usage reading,
    // Afterburner-style) but per logical THREAD instead of per physical core -- so an SMT
    // sibling pair shows as two separate rows ("Hilo N", deliberately not "Core N") instead of
    // being collapsed into their core's best reading.
    public bool ShowCpuThreadsDetail { get; set; } = false;
    public bool CompactShowCpuThreadsDetail { get; set; } = false;

    // Only takes effect alongside ShowCpuThreadsDetail -- appends each thread's live usage %
    // next to its clock speed instead of showing clock alone.
    public bool ShowCpuThreadUsage { get; set; } = false;
    public bool ShowRam { get; set; } = true;
    public bool CompactShowRam { get; set; } = true;

    // Shows the free amount ("3.2 GB libres / 16 GB") instead of the used one ("12.8 / 16 GB")
    // -- a formatting choice like UseShortHardwareNames above, so one flag covers both modes.
    public bool ShowRamAsFree { get; set; } = false;
    public bool ShowVram { get; set; } = true;
    public bool CompactShowVram { get; set; } = true;
    public bool ShowVramAsFree { get; set; } = false;
    public bool ShowFan { get; set; } = true;
    public bool CompactShowFan { get; set; } = true;

    // GPU core clock in MHz (NVIDIA only for now, via NvidiaNvApiSensorProvider -- AMD/Intel
    // show N/D until their own sensor providers add it). Off by default, opt-in like the other
    // rows added this session.
    public bool ShowGpuClock { get; set; } = false;
    public bool CompactShowGpuClock { get; set; } = false;

    // Master on/off for the whole GPU2 block (name+usage, temp, VRAM, fan, eGPU bandwidth) --
    // separate from the per-row toggles above, which only apply once this is on.
    public bool ShowSecondaryGpu { get; set; } = true;
    public bool CompactShowSecondaryGpu { get; set; } = true;

    // Real-time Thunderbolt/PCIe throughput row for the second GPU (see
    // NvidiaEgpuBandwidthMonitor) -- NVIDIA-only, shows "N/D" otherwise.
    public bool ShowEgpuBandwidth { get; set; } = true;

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
            settings.CompactShowFan = false;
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

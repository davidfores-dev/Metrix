using System.IO;
using System.Text.Json;
using Metrix.App.Models;
using Metrix.App.Services.Gpu;

namespace Metrix.App.Settings;

public sealed class HudSettings
{
    public Corner Corner { get; set; } = Corner.TopLeft;
    public int MarginX { get; set; } = 16;
    public int MarginY { get; set; } = 16;
    public bool Locked { get; set; } = true;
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

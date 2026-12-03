namespace HardwareHud.App.Services.Gpu;

public static class GpuSensorProviderFactory
{
    /// <summary>
    /// Detects the active GPU vendor and returns an initialized sensor provider for it,
    /// or null if detection/initialization failed (temp/fan simply stay unavailable).
    /// </summary>
    public static IGpuSensorProvider? CreateForDetectedVendor()
    {
        var vendor = GpuVendorDetector.DetectPrimaryVendor();

        IGpuSensorProvider? provider = vendor switch
        {
            GpuVendor.Amd => new AmdAdlSensorProvider(),
            GpuVendor.Nvidia => new NvidiaNvApiSensorProvider(),
            GpuVendor.Intel => new IntelSensorProvider(),
            _ => null
        };

        if (provider is null)
        {
            return null;
        }

        try
        {
            if (provider.TryInitialize())
            {
                return provider;
            }
        }
        catch
        {
            // Fall through to dispose + null below.
        }

        provider.Dispose();
        return null;
    }
}

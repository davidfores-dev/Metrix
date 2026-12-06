using System.Management;

namespace Metrix.App.Services.Gpu;

public static class GpuVendorDetector
{
    public static GpuVendor DetectPrimaryVendor()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, AdapterCompatibility FROM Win32_VideoController");

            GpuVendor best = GpuVendor.Unknown;
            long bestRam = -1;

            foreach (ManagementObject obj in searcher.Get())
            {
                try
                {
                    var name = obj["Name"] as string ?? string.Empty;
                    var compat = obj["AdapterCompatibility"] as string ?? string.Empty;
                    var vendor = ClassifyVendor(name + " " + compat);

                    if (vendor == GpuVendor.Unknown)
                    {
                        continue;
                    }

                    long ram = 0;
                    try
                    {
                        ram = obj["AdapterRAM"] is uint r ? r : 0;
                    }
                    catch
                    {
                        // Some virtual/software display adapters don't populate this property
                        // at all (WMI throws instead of returning null) -- treat as 0.
                    }

                    // Prefer the adapter reporting the most dedicated memory, i.e. the discrete
                    // GPU rather than an integrated one, when both are present.
                    if (ram > bestRam)
                    {
                        bestRam = ram;
                        best = vendor;
                    }
                }
                catch
                {
                    // Skip any adapter entry WMI can't fully describe.
                }
            }

            return best;
        }
        catch
        {
            return GpuVendor.Unknown;
        }
    }

    // Shared by DetectPrimaryVendor above (one vendor for the whole system, used for the
    // sensor-provider choice) and GpuMetricsService (one vendor per adapter, used to color a
    // second GPU's own row when two real GPUs are both actively working at once).
    public static GpuVendor ClassifyVendor(string nameOrText)
    {
        var text = nameOrText.ToUpperInvariant();
        return text switch
        {
            _ when text.Contains("NVIDIA") => GpuVendor.Nvidia,
            _ when text.Contains("AMD") || text.Contains("ADVANCED MICRO") || text.Contains("ATI") => GpuVendor.Amd,
            _ when text.Contains("INTEL") => GpuVendor.Intel,
            _ => GpuVendor.Unknown
        };
    }
}

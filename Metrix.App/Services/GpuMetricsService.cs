using System.Management;
using System.Text.RegularExpressions;
using Metrix.App.Services.Gpu;

namespace Metrix.App.Services;

public readonly record struct GpuUsageReading(double Percent, string? AdapterName, bool MultipleAdaptersPresent);

/// <summary>
/// GPU usage and VRAM via WMI's "Win32_PerfFormattedData_GPUPerformanceCounters_*" classes --
/// the same underlying data Task Manager's Performance tab shows, vendor-agnostic (works the
/// same on AMD/NVIDIA/Intel). Temperature/fan additionally use a per-vendor provider (AMD ADL /
/// NVIDIA NVAPI / Intel), auto-detected once at startup.
///
/// Deliberately going through WMI instead of System.Diagnostics.PerformanceCounter: the
/// PerformanceCounter API queries these same counters through the legacy, in-process
/// "extensible counter" mechanism, which loads every registered legacy perf-counter provider
/// DLL (netfxperf, perfdisk, tapiperf, rasctrs, usbperf, and dozens more) directly into this
/// process. On this machine one of those DLLs corrupted the native heap and crashed the app a
/// few seconds to a couple of minutes after startup. WMI collects the same data out-of-process
/// (inside wmiprvse.exe), so none of that gets loaded here.
///
/// With more than one GPU installed (e.g. an eGPU added alongside a laptop's internal GPU),
/// summing every adapter's 3D engine usage together would be meaningless (could read over
/// 100%, or blend an idle card with the one actually rendering). Instead this groups by
/// physical adapter (the "phys_N" segment WMI puts in each counter instance's Name) and reports
/// only whichever adapter currently has the highest 3D usage -- the one actually doing the
/// work -- along with its friendly name, always, so the HUD shows which GPU that is.
/// </summary>
public sealed class GpuMetricsService : IDisposable
{
    private static readonly Regex PhysIndexPattern = new(@"phys_(\d+)", RegexOptions.Compiled);

    private readonly double _totalVramMb;
    private readonly IGpuSensorProvider? _sensorProvider;
    private readonly IReadOnlyList<string?> _adapterNamesInOrder;

    // Read once: which vendor's card is installed never changes while the app is running --
    // used only to pick the HUD's per-vendor title color (see HudViewModel).
    public GpuVendor Vendor { get; }

    public GpuMetricsService()
    {
        _adapterNamesInOrder = ReadAdapterNamesInOrder();
        _totalVramMb = ReadTotalVramMb();
        _sensorProvider = GpuSensorProviderFactory.CreateForDetectedVendor();
        Vendor = GpuVendorDetector.DetectPrimaryVendor();
    }

    public GpuSensorReading ReadSensors() =>
        _sensorProvider?.Read() ?? new GpuSensorReading(null, null);

    public void Dispose() => _sensorProvider?.Dispose();

    public GpuUsageReading ReadUsagePercent()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine");

            var perAdapter = new Dictionary<int, double>();
            foreach (ManagementObject obj in searcher.Get())
            {
                var name = obj["Name"] as string ?? string.Empty;
                if (!name.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (obj["UtilizationPercentage"] is not ulong value)
                {
                    continue;
                }

                var physIndex = ExtractPhysIndex(name);
                if (!IsRealGpuIndex(physIndex))
                {
                    // Not a real PCI graphics card -- a virtual display adapter (e.g. Meta Quest
                    // Link's "Meta Virtual Monitor") still gets its own phys_N slot here even
                    // when no headset is connected. Counting it made a single-GPU system look
                    // like it had a second card, and could even get picked as "the active one".
                    continue;
                }

                perAdapter[physIndex] = perAdapter.GetValueOrDefault(physIndex) + value;
            }

            if (perAdapter.Count == 0)
            {
                return new GpuUsageReading(0, null, false);
            }

            var active = perAdapter.OrderByDescending(kv => kv.Value).First();
            var multiple = perAdapter.Count > 1;
            var name2 = active.Key < _adapterNamesInOrder.Count ? _adapterNamesInOrder[active.Key] : null;

            return new GpuUsageReading(Math.Clamp(active.Value, 0, 100), name2, multiple);
        }
        catch
        {
            return new GpuUsageReading(0, null, false);
        }
    }

    public (double usedMb, double totalMb) ReadVram()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, DedicatedUsage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUAdapterMemory");

            var activePhysIndex = ReadUsagePercent() is { } reading && reading.AdapterName is not null
                ? _adapterNamesInOrder.ToList().IndexOf(reading.AdapterName)
                : -1;

            var perAdapter = new Dictionary<int, double>();
            foreach (ManagementObject obj in searcher.Get())
            {
                var name = obj["Name"] as string ?? string.Empty;
                if (obj["DedicatedUsage"] is not ulong value)
                {
                    continue;
                }

                var physIndex = ExtractPhysIndex(name);
                if (!IsRealGpuIndex(physIndex))
                {
                    continue;
                }

                perAdapter[physIndex] = perAdapter.GetValueOrDefault(physIndex) + value;
            }

            if (perAdapter.Count == 0)
            {
                return (0, _totalVramMb);
            }

            // Report VRAM for whichever adapter is actually active (same one ReadUsagePercent
            // picked), not an arbitrary sum across every installed GPU.
            var usedBytes = activePhysIndex >= 0 && perAdapter.TryGetValue(activePhysIndex, out var v)
                ? v
                : perAdapter.Values.Max();

            var usedMb = usedBytes / 1024.0 / 1024.0;

            // Win32_VideoController.AdapterRAM is a 32-bit field and wraps/truncates on cards
            // with more than ~4GB of VRAM, which would otherwise show a "total" smaller than
            // the actual "used" value. Prefer showing "unknown" over a number that is visibly
            // wrong.
            var totalMb = _totalVramMb > usedMb ? _totalVramMb : 0;

            return (usedMb, totalMb);
        }
        catch
        {
            return (0, _totalVramMb);
        }
    }

    private static int ExtractPhysIndex(string counterInstanceName)
    {
        var match = PhysIndexPattern.Match(counterInstanceName);
        return match.Success && int.TryParse(match.Groups[1].Value, out var index) ? index : 0;
    }

    // A "phys_N" slot only counts as a real GPU if that position in the adapter list is a
    // real PCI card (see ReadAdapterNamesInOrder). Virtual adapters keep their slot (as null)
    // instead of being removed, so every other adapter's index stays correctly aligned.
    private bool IsRealGpuIndex(int physIndex) =>
        physIndex >= 0 && physIndex < _adapterNamesInOrder.Count && _adapterNamesInOrder[physIndex] is not null;

    // Best-effort name lookup: WMI's GPU performance counters only give a "phys_N" index, with
    // no documented, reliable way to map that back to a friendly adapter name without pulling
    // in DXGI/COM interop. Win32_VideoController's enumeration order matches "phys_N" in
    // practice on every system tested so far, but this is an assumption worth re-checking once
    // a second real GPU (e.g. an eGPU) is actually installed to confirm against.
    //
    // Virtual/software display adapters (e.g. Meta Quest Link's "Meta Virtual Monitor") also
    // get their own "phys_N" slot in the performance counters even when idle, and would
    // otherwise be mistaken for a second real GPU. Win32_VideoController's PNPDeviceID starts
    // with "PCI\" only for adapters actually sitting on the PCI bus (real graphics cards);
    // anything else is a virtual adapter, kept as a null placeholder so every real adapter's
    // index stays aligned with its "phys_N" slot.
    private static IReadOnlyList<string?> ReadAdapterNamesInOrder()
    {
        var names = new List<string?>();
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, PNPDeviceID FROM Win32_VideoController");
            foreach (ManagementObject obj in searcher.Get())
            {
                var pnpDeviceId = obj["PNPDeviceID"] as string ?? string.Empty;
                var isRealGpu = pnpDeviceId.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase);
                names.Add(isRealGpu ? (obj["Name"] as string ?? "GPU") : null);
            }
        }
        catch
        {
            // Leave whatever was collected; callers treat a short/empty list as "name unknown".
        }

        return names;
    }

    private static double ReadTotalVramMb()
    {
        var fromRegistry = ReadTotalVramMbFromRegistry();
        if (fromRegistry > 0)
        {
            return fromRegistry;
        }

        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT AdapterRAM FROM Win32_VideoController");
            foreach (ManagementObject obj in searcher.Get())
            {
                try
                {
                    if (obj["AdapterRAM"] is uint ram && ram > 0)
                    {
                        return ram / 1024.0 / 1024.0;
                    }
                }
                catch
                {
                    // Some virtual/software display adapters don't populate this property at
                    // all (WMI throws instead of returning null) -- skip and keep looking.
                }
            }
        }
        catch
        {
            // WMI not available or query failed; VRAM total stays unknown (0).
        }

        return 0;
    }

    // Win32_VideoController.AdapterRAM is a 32-bit field: drivers clamp it to ~4095 MB
    // (0xFFFFFFFF bytes) once the card actually has more than that, which is why a 12 GB
    // card was showing as "4 GB total". Modern AMD/NVIDIA/Intel drivers also publish the
    // real, 64-bit VRAM size in the registry -- the same place tools like GPU-Z read it
    // from -- which avoids needing DXGI/COM interop just for this one number.
    private static double ReadTotalVramMbFromRegistry()
    {
        const string classKeyPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        double best = 0;
        try
        {
            using var classKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(classKeyPath);
            if (classKey is null)
            {
                return 0;
            }

            foreach (var subKeyName in classKey.GetSubKeyNames())
            {
                if (!int.TryParse(subKeyName, out _))
                {
                    continue;
                }

                using var adapterKey = classKey.OpenSubKey(subKeyName);
                if (adapterKey?.GetValue("HardwareInformation.qwMemorySize") is long qwMemorySize && qwMemorySize > 0)
                {
                    best = Math.Max(best, qwMemorySize / 1024.0 / 1024.0);
                }
            }
        }
        catch
        {
            // Key not present on this driver/OS version -- caller falls back to AdapterRAM.
        }

        return best;
    }
}

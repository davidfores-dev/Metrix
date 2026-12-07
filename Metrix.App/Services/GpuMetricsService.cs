using System.Management;
using System.Text.RegularExpressions;
using Metrix.App.Services.Gpu;

namespace Metrix.App.Services;

public readonly record struct GpuUsageReading(double Percent, string? AdapterName, bool MultipleAdaptersPresent);

// A second real GPU actively doing its own work at the same time as the primary one (e.g. an
// iGPU running Lossless Scaling's frame generation while a dGPU renders the game) -- see
// GpuMetricsService.ReadSecondaryActiveAdapter.
public readonly record struct GpuAdapterReading(string Name, GpuVendor Vendor, double UsagePercent, double UsedVramMb, double TotalVramMb);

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
    private static readonly Regex EngIndexPattern = new(@"phys_\d+_eng_\d+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex VenDevPattern = new(@"VEN_[0-9A-F]{4}&DEV_[0-9A-F]{4}", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Fallback only, used when the active adapter's index isn't known (e.g. 0% usage that
    // tick) -- the max VRAM across every real adapter. With two real GPUs installed (dGPU +
    // iGPU) this can be wrong for whichever one isn't the biggest; _adapterTotalVramMbInOrder
    // below (matched per-device, not by index) is what ReadVram() actually prefers.
    private readonly double _totalVramMb;
    private readonly IGpuSensorProvider? _sensorProvider;
    private readonly IReadOnlyList<string?> _adapterNamesInOrder;
    private readonly IReadOnlyList<double> _adapterTotalVramMbInOrder;

    // Read once: which vendor's card is installed never changes while the app is running --
    // used only to pick the HUD's per-vendor title color (see HudViewModel).
    public GpuVendor Vendor { get; }

    public GpuMetricsService()
    {
        (_adapterNamesInOrder, _adapterTotalVramMbInOrder) = ReadAdapterInfoInOrder();
        _totalVramMb = _adapterTotalVramMbInOrder.Count > 0 ? _adapterTotalVramMbInOrder.Max() : 0;
        _sensorProvider = GpuSensorProviderFactory.CreateForDetectedVendor();
        Vendor = GpuVendorDetector.DetectPrimaryVendor();
    }

    public GpuSensorReading ReadSensors() =>
        _sensorProvider?.Read() ?? new GpuSensorReading(null, null);

    public void Dispose() => _sensorProvider?.Dispose();

    // Single combined read result for one tick: usage% and VRAM for the active adapter, plus a
    // secondary adapter if a second real GPU is also actively working. Computed from exactly one
    // WMI "GPUEngine" query and one "GPUAdapterMemory" query per call -- ReadUsagePercent(),
    // ReadVram() and ReadSecondaryActiveAdapter() used to each independently re-run those same
    // two WMI queries (3x + 2x per tick, i.e. every 500ms), which is pure wasted WMI/COM overhead
    // on top of whatever cost those queries already have.
    public readonly record struct GpuTickReading(GpuUsageReading Usage, double VramUsedMb, double VramTotalMb, GpuAdapterReading? Secondary);

    public GpuTickReading ReadTick()
    {
        var usagePerAdapter = ReadPerAdapterUsage3DPercent();
        var vramPerAdapter = ReadPerAdapterVramBytes();

        var usage = ComputeUsage(usagePerAdapter);
        var (vramUsedMb, vramTotalMb) = ComputeVram(usagePerAdapter, vramPerAdapter);
        var secondary = ComputeSecondaryActiveAdapter(usage.AdapterName, usagePerAdapter, vramPerAdapter);

        return new GpuTickReading(usage, vramUsedMb, vramTotalMb, secondary);
    }

    private GpuUsageReading ComputeUsage(Dictionary<int, double> perAdapter)
    {
        if (perAdapter.Count == 0)
        {
            return new GpuUsageReading(0, null, false);
        }

        var active = perAdapter.OrderByDescending(kv => kv.Value).First();
        var multiple = perAdapter.Count > 1;
        var name = active.Key < _adapterNamesInOrder.Count ? _adapterNamesInOrder[active.Key] : null;

        return new GpuUsageReading(Math.Clamp(active.Value, 0, 100), name, multiple);
    }

    private (double usedMb, double totalMb) ComputeVram(Dictionary<int, double> usagePerAdapter, Dictionary<int, double> vramPerAdapter)
    {
        var activePhysIndex = -1;
        if (usagePerAdapter.Count > 0)
        {
            var active = usagePerAdapter.OrderByDescending(kv => kv.Value).First();
            if (active.Key < _adapterNamesInOrder.Count && _adapterNamesInOrder[active.Key] is not null)
            {
                activePhysIndex = active.Key;
            }
        }

        if (vramPerAdapter.Count == 0)
        {
            return (0, _totalVramMb);
        }

        // Report VRAM for whichever adapter is actually active (same one ReadUsagePercent
        // picked), not an arbitrary sum across every installed GPU.
        var usedBytes = activePhysIndex >= 0 && vramPerAdapter.TryGetValue(activePhysIndex, out var v)
            ? v
            : vramPerAdapter.Values.Max();

        var usedMb = usedBytes / 1024.0 / 1024.0;

        // Prefer the active adapter's own VRAM size (matched by hardware ID, see
        // ReadAdapterInfoInOrder) over the across-every-GPU max -- with two real GPUs
        // installed (dGPU + iGPU, or a Lossless Scaling-style dual-GPU setup) the active
        // one isn't always the biggest. Win32_VideoController.AdapterRAM is also a 32-bit
        // field that wraps/truncates past ~4GB, which is why this prefers the registry
        // value and falls back to "unknown" rather than a visibly wrong number.
        var activeTotalMb = activePhysIndex >= 0 && activePhysIndex < _adapterTotalVramMbInOrder.Count
            ? _adapterTotalVramMbInOrder[activePhysIndex]
            : 0;
        var totalMb = activeTotalMb > usedMb ? activeTotalMb : (_totalVramMb > usedMb ? _totalVramMb : 0);

        return (usedMb, totalMb);
    }

    // A second real GPU actively working (nonzero 3D usage) in the same tick as the primary
    // one, besides it rather than instead of it -- e.g. a Lossless Scaling-style setup where an
    // iGPU does frame generation while the dGPU renders the game. Returns null the vast
    // majority of the time (single-GPU systems, or a second real GPU that's simply idle).
    private GpuAdapterReading? ComputeSecondaryActiveAdapter(string? primaryAdapterName, Dictionary<int, double> usagePerAdapter, Dictionary<int, double> vramPerAdapter)
    {
        try
        {
            if (usagePerAdapter.Count < 2)
            {
                return null;
            }

            var primaryPhysIndex = primaryAdapterName is not null
                ? _adapterNamesInOrder.ToList().IndexOf(primaryAdapterName)
                : -1;

            var secondaryEntries = usagePerAdapter
                .Where(kv => kv.Key != primaryPhysIndex && kv.Value > 0)
                .OrderByDescending(kv => kv.Value)
                .ToList();
            if (secondaryEntries.Count == 0)
            {
                return null;
            }

            var (physIndex, percent) = secondaryEntries[0];
            var name = physIndex < _adapterNamesInOrder.Count ? _adapterNamesInOrder[physIndex] : null;
            if (name is null)
            {
                return null;
            }

            var usedMb = vramPerAdapter.TryGetValue(physIndex, out var bytes) ? bytes / 1024.0 / 1024.0 : 0;
            var totalMb = physIndex < _adapterTotalVramMbInOrder.Count ? _adapterTotalVramMbInOrder[physIndex] : 0;
            var effectiveTotalMb = totalMb > usedMb ? totalMb : 0;

            return new GpuAdapterReading(name, GpuVendorDetector.ClassifyVendor(name), Math.Clamp(percent, 0, 100), usedMb, effectiveTotalMb);
        }
        catch
        {
            return null;
        }
    }

    // Keyed by "phys_N" (a real PCI adapter's own slot, see IsRealGpuIndex) -> summed 3D-engine
    // utilization percentage for that adapter.
    private Dictionary<int, double> ReadPerAdapterUsage3DPercent()
    {
        // Same method as Task Manager: sum every process's share of each individual engine
        // ("eng_N"), then the adapter's load is its busiest engine. Counting only engtype_3D read
        // ~8% in D3D12 games such as Shadow of the Tomb Raider, which do most of their work on
        // compute queues, while RTSS/the driver showed ~97%.
        var perEngine = new Dictionary<(int phys, string eng), double>();
        var perAdapter = new Dictionary<int, double>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine");

            foreach (ManagementObject obj in searcher.Get())
            {
                var name = obj["Name"] as string ?? string.Empty;
                var engMatch = EngIndexPattern.Match(name);
                if (!engMatch.Success)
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

                var key = (physIndex, engMatch.Value.ToLowerInvariant());
                perEngine[key] = perEngine.GetValueOrDefault(key) + value;
            }

            foreach (var ((phys, _), engineTotal) in perEngine)
            {
                perAdapter[phys] = Math.Max(perAdapter.GetValueOrDefault(phys), engineTotal);
            }
        }
        catch
        {
            // Leave whatever was collected so far (possibly empty) -- callers treat an empty
            // dictionary as "no usage data this tick".
        }

        return perAdapter;
    }

    // Keyed by "phys_N" -> summed dedicated-VRAM usage in bytes for that adapter.
    private Dictionary<int, double> ReadPerAdapterVramBytes()
    {
        var perAdapter = new Dictionary<int, double>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, DedicatedUsage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUAdapterMemory");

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
        }
        catch
        {
            // Leave whatever was collected so far.
        }

        return perAdapter;
    }

    private static int ExtractPhysIndex(string counterInstanceName)
    {
        var match = PhysIndexPattern.Match(counterInstanceName);
        return match.Success && int.TryParse(match.Groups[1].Value, out var index) ? index : 0;
    }

    // A "phys_N" slot only counts as a real GPU if that position is within the real-adapter
    // list (see ReadAdapterInfoInOrder) -- every entry in that list is already a real PCI card.
    private bool IsRealGpuIndex(int physIndex) =>
        physIndex >= 0 && physIndex < _adapterNamesInOrder.Count;

    // Best-effort name + VRAM-total lookup, one entry per *real* GPU, in the order the OS's GPU
    // scheduler assigns "phys_N" slots in the performance counters.
    //
    // This used to build one entry per Win32_VideoController row (keeping virtual/software
    // display adapters, e.g. Meta Quest Link's "Meta Virtual Monitor", as a null placeholder)
    // on the theory that WMI's row order lines up with "phys_N". That's wrong: a virtual
    // adapter with no 3D engine doesn't consume a "phys_N" slot at all -- confirmed on a
    // single-real-GPU machine where WMI enumerated a virtual "Virtual Desktop Monitor" adapter
    // *before* the real NVIDIA card, yet the perf counters still reported the card alone as
    // "phys_0". Keeping the virtual entry as a placeholder shifted every real adapter's index
    // by one and made the real GPU look like it wasn't a real GPU at all (0% usage, 0 VRAM).
    // "phys_N" numbers only real adapters, so this list must too: skip virtual rows entirely
    // instead of reserving a slot for them. Win32_VideoController's PNPDeviceID starts with
    // "PCI\" only for adapters actually sitting on the PCI bus (real graphics cards).
    private static (IReadOnlyList<string?> Names, IReadOnlyList<double> TotalVramMb) ReadAdapterInfoInOrder()
    {
        var names = new List<string?>();
        var totals = new List<double>();
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, PNPDeviceID, AdapterRAM FROM Win32_VideoController");
            foreach (ManagementObject obj in searcher.Get())
            {
                var pnpDeviceId = obj["PNPDeviceID"] as string ?? string.Empty;
                if (!pnpDeviceId.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                names.Add(obj["Name"] as string ?? "GPU");

                // Prefer the registry's 64-bit size for this exact device (matched by its
                // VEN_/DEV_ hardware ID, not by assuming registry subkey order lines up with
                // this query's order) -- Win32_VideoController.AdapterRAM is a 32-bit field
                // that wraps/truncates past ~4GB, which is why a 12 GB card was showing as
                // "4 GB total".
                var totalMb = ReadTotalVramMbForDevice(pnpDeviceId);
                if (totalMb <= 0 && obj["AdapterRAM"] is uint ram && ram > 0)
                {
                    totalMb = ram / 1024.0 / 1024.0;
                }

                totals.Add(totalMb);
            }
        }
        catch
        {
            // Leave whatever was collected; callers treat a short/empty list as "unknown".
        }

        return (names, totals);
    }

    // Modern AMD/NVIDIA/Intel drivers publish the real, 64-bit VRAM size in the registry --
    // the same place tools like GPU-Z read it from -- under a per-adapter subkey identified by
    // its own "MatchingDeviceId" hardware ID. Matching on that (rather than assuming registry
    // subkey order matches Win32_VideoController's order) is what lets this pick the right
    // adapter's size when two real GPUs are installed at once (dGPU + iGPU, or a Lossless
    // Scaling-style dual-GPU setup).
    private static double ReadTotalVramMbForDevice(string pnpDeviceId)
    {
        var venDevMatch = VenDevPattern.Match(pnpDeviceId);
        if (!venDevMatch.Success)
        {
            return 0;
        }
        var venDevToken = venDevMatch.Value;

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
                var matchingDeviceId = adapterKey?.GetValue("MatchingDeviceId") as string;
                if (matchingDeviceId is null ||
                    !matchingDeviceId.Contains(venDevToken, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (adapterKey!.GetValue("HardwareInformation.qwMemorySize") is long qwMemorySize && qwMemorySize > 0)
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

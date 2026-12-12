using System.Management;
using System.Text.RegularExpressions;
using Metrix.App.Services.Gpu;
using Microsoft.Win32;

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
/// physical adapter and reports only whichever adapter currently has the highest 3D usage --
/// the one actually doing the work -- along with its friendly name, always, so the HUD shows
/// which GPU that is.
///
/// Adapters are identified by LUID (parsed from the "luid_0xHIGH_0xLOW" segment every counter
/// instance name carries), not by the "phys_N" segment that used to be assumed to be a stable
/// per-physical-adapter index. Confirmed wrong on a dual-dGPU laptop (internal GPU + Thunderbolt
/// eGPU): every counter instance from BOTH real adapters reported "phys_0" -- this OS/driver
/// combination doesn't split them by phys_N at all, which silently merged the two cards' usage
/// into one. The LUID segment is what actually differs per adapter, and DXGI's AdapterLuid
/// (see DxgiAdapterEnumerator) is exactly that same value, queried once at startup alongside
/// each adapter's friendly name and real 64-bit VRAM size.
/// </summary>
public sealed class GpuMetricsService : IDisposable
{
    private static readonly Regex LuidPattern = new(@"luid_0x([0-9A-Fa-f]+)_0x([0-9A-Fa-f]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EngIndexPattern = new(@"phys_\d+_eng_\d+", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Fallback only, used when the active adapter's LUID isn't known (e.g. 0% usage that tick)
    // -- the max VRAM across every real adapter.
    private readonly double _totalVramMb;
    private readonly IGpuSensorProvider? _sensorProvider;
    private readonly IReadOnlyDictionary<long, DxgiAdapterEnumerator.Adapter> _adaptersByLuid;
    private readonly NvidiaEgpuBandwidthMonitor _egpuBandwidthMonitor = new();

    // Read once: which vendor's card is installed never changes while the app is running --
    // used only to pick the HUD's per-vendor title color (see HudViewModel).
    public GpuVendor Vendor { get; }

    // DXGI's own placeholder name for an adapter it can't otherwise identify. Confirmed on a
    // hybrid internal-GPU + Thunderbolt eGPU laptop: the internal GTX 1060 reports itself to
    // DXGI under this generic name -- while still actively rendering, and while Device Manager/
    // Win32_VideoController both correctly show it as "NVIDIA GeForce GTX 1060" -- a driver/
    // hybrid-graphics quirk, not a software/WARP adapter (those are already filtered out by
    // DxgiAdapterEnumerator via DXGI_ADAPTER_FLAG_SOFTWARE).
    private const string GenericDxgiName = "Microsoft Basic Render Driver";

    public GpuMetricsService()
    {
        _adaptersByLuid = ResolveAdapters().ToDictionary(a => a.Luid);
        _totalVramMb = _adaptersByLuid.Count > 0 ? _adaptersByLuid.Values.Max(a => a.TotalVramMb) : 0;
        _sensorProvider = GpuSensorProviderFactory.CreateForDetectedVendor();
        Vendor = GpuVendorDetector.DetectPrimaryVendor();
    }

    // DXGI gives the authoritative LUID (what the GPUEngine/GPUAdapterMemory counters key by)
    // and, usually, the right name + a real 64-bit VRAM size. When it instead reports
    // GenericDxgiName for a real adapter, this substitutes the name (and VRAM, since DXGI's
    // figure for a misidentified entry can't be trusted either) from Win32_VideoController --
    // but only when exactly one real GPU there isn't already claimed by a properly-named DXGI
    // entry, so a genuinely ambiguous case falls back to an honest generic label instead of a
    // guess that could be wrong.
    private static IReadOnlyList<DxgiAdapterEnumerator.Adapter> ResolveAdapters()
    {
        var dxgiAdapters = DxgiAdapterEnumerator.EnumerateAdapters();
        var wmiAdapters = ReadRealAdaptersFromWmi();

        var claimedNames = new HashSet<string>(
            dxgiAdapters.Where(a => a.Name != GenericDxgiName).Select(a => a.Name),
            StringComparer.OrdinalIgnoreCase);
        var unclaimedWmi = wmiAdapters.Where(w => !claimedNames.Contains(w.Name)).ToList();

        var resolved = new List<DxgiAdapterEnumerator.Adapter>();
        foreach (var adapter in dxgiAdapters)
        {
            if (adapter.Name != GenericDxgiName)
            {
                resolved.Add(adapter);
                continue;
            }

            if (unclaimedWmi.Count == 1)
            {
                var real = unclaimedWmi[0];
                unclaimedWmi.RemoveAt(0);
                resolved.Add(adapter with
                {
                    Name = real.Name,
                    TotalVramMb = real.TotalVramMb > 0 ? real.TotalVramMb : adapter.TotalVramMb
                });
            }
            else
            {
                resolved.Add(adapter with { Name = "GPU secundaria" });
            }
        }

        return resolved;
    }

    // Best-effort name + VRAM-total lookup, one entry per *real, currently-present* GPU
    // (Win32_VideoController's PNPDeviceID starts with "PCI\" only for adapters actually sitting
    // on the PCI bus) -- used only to fix up a DXGI entry that reported GenericDxgiName, see
    // ResolveAdapters above.
    //
    // Confirmed on a machine with 3 driver entries for GPUs that have ever been connected
    // through an eGPU dock (two different physical GTX 1060 cards over time, plus the current
    // RTX 2060) but only 2 physically present right now: Win32_VideoController still listed all
    // 3, including the disconnected one, with ConfigManagerErrorCode 45 ("This device is not
    // connected" -- Windows' own phantom/ghost-device code). Without filtering that out, the
    // stale entry could win the "exactly one unclaimed candidate" match in ResolveAdapters
    // instead of the real second card, showing the wrong name entirely (e.g. the old desktop
    // 1060's name instead of the eGPU's).
    private static List<(string Name, double TotalVramMb)> ReadRealAdaptersFromWmi()
    {
        var result = new List<(string, double)>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, PNPDeviceID, AdapterRAM, ConfigManagerErrorCode FROM Win32_VideoController");
            foreach (ManagementObject obj in searcher.Get())
            {
                var pnpDeviceId = obj["PNPDeviceID"] as string ?? string.Empty;
                if (!pnpDeviceId.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (obj["ConfigManagerErrorCode"] is uint errorCode && errorCode != 0)
                {
                    // Not currently present/working (45 = phantom/disconnected device, but any
                    // nonzero code means this isn't a real candidate for "the other active GPU").
                    continue;
                }

                var name = obj["Name"] as string ?? "GPU";
                var totalMb = ReadTotalVramMbForDevice(pnpDeviceId);
                if (totalMb <= 0 && obj["AdapterRAM"] is uint ram && ram > 0)
                {
                    totalMb = ram / 1024.0 / 1024.0;
                }

                result.Add((name, totalMb));
            }
        }
        catch
        {
            // Leave whatever was collected; caller treats a short/empty list as "no fallback
            // name available".
        }

        return result;
    }

    // Modern AMD/NVIDIA/Intel drivers publish the real, 64-bit VRAM size in the registry --
    // matched by hardware ID (VEN_/DEV_) rather than assumed subkey order -- since
    // Win32_VideoController.AdapterRAM is a 32-bit field that wraps/truncates past ~4GB.
    private static double ReadTotalVramMbForDevice(string pnpDeviceId)
    {
        var venDevMatch = Regex.Match(pnpDeviceId, @"VEN_[0-9A-F]{4}&DEV_[0-9A-F]{4}", RegexOptions.IgnoreCase);
        if (!venDevMatch.Success)
        {
            return 0;
        }
        var venDevToken = venDevMatch.Value;

        const string classKeyPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        double best = 0;
        try
        {
            using var classKey = Registry.LocalMachine.OpenSubKey(classKeyPath);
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

    public GpuSensorReading ReadSensors() =>
        _sensorProvider?.Read() ?? new GpuSensorReading(null, null);

    // Only meaningful on an NVIDIA system (nvidia-smi is NVIDIA-only) with a second real GPU --
    // null for anything else (single-GPU systems, non-NVIDIA cards, or if nvidia-smi isn't on
    // PATH at all), which the HUD shows as an honest "N/D" rather than a guessed number. Which
    // adapter is the eGPU is identified inside NvidiaEgpuBandwidthMonitor by PCIe link width, not
    // by name -- see its remarks for why "secondary" (Metrix's own busier/quieter ranking, which
    // flips tick to tick) isn't a safe way to pick it.
    public NvidiaEgpuBandwidthMonitor.EgpuBandwidthReading? ReadEgpuBandwidth(GpuAdapterReading? secondary) =>
        secondary is not null && Vendor == GpuVendor.Nvidia ? _egpuBandwidthMonitor.Read() : null;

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

    private GpuUsageReading ComputeUsage(Dictionary<long, double> perAdapter)
    {
        if (perAdapter.Count == 0)
        {
            return new GpuUsageReading(0, null, false);
        }

        var active = perAdapter.OrderByDescending(kv => kv.Value).First();
        var multiple = perAdapter.Count > 1;
        var name = _adaptersByLuid.TryGetValue(active.Key, out var adapter) ? adapter.Name : null;

        return new GpuUsageReading(Math.Clamp(active.Value, 0, 100), name, multiple);
    }

    private (double usedMb, double totalMb) ComputeVram(Dictionary<long, double> usagePerAdapter, Dictionary<long, double> vramPerAdapter)
    {
        var activeLuid = (long?)null;
        if (usagePerAdapter.Count > 0)
        {
            var active = usagePerAdapter.OrderByDescending(kv => kv.Value).First();
            if (_adaptersByLuid.ContainsKey(active.Key))
            {
                activeLuid = active.Key;
            }
        }

        if (vramPerAdapter.Count == 0)
        {
            return (0, _totalVramMb);
        }

        // Report VRAM for whichever adapter is actually active (same one ReadUsagePercent
        // picked), not an arbitrary sum across every installed GPU.
        var usedBytes = activeLuid is not null && vramPerAdapter.TryGetValue(activeLuid.Value, out var v)
            ? v
            : vramPerAdapter.Values.Max();

        var usedMb = usedBytes / 1024.0 / 1024.0;

        // Prefer the active adapter's own VRAM size over the across-every-GPU max -- with two
        // real GPUs installed (dGPU + iGPU, or a Lossless Scaling-style dual-GPU setup) the
        // active one isn't always the biggest.
        var activeTotalMb = activeLuid is not null && _adaptersByLuid.TryGetValue(activeLuid.Value, out var activeAdapter)
            ? activeAdapter.TotalVramMb
            : 0;
        var totalMb = activeTotalMb > usedMb ? activeTotalMb : (_totalVramMb > usedMb ? _totalVramMb : 0);

        return (usedMb, totalMb);
    }

    // Every real GPU besides the primary one, always shown when a second one is actually
    // installed -- not only while it happens to be doing work. With a laptop's internal GPU
    // plus an eGPU, the user wants both cards' own usage/VRAM visible at all times (e.g. to
    // notice when the "wrong" one is idle while the other one does all the work), not just a
    // row that comes and goes. Usage/VRAM default to 0 for a tick where that adapter produced
    // no WMI counter instance at all (fully idle: no process has any engine open on it).
    private GpuAdapterReading? ComputeSecondaryActiveAdapter(string? primaryAdapterName, Dictionary<long, double> usagePerAdapter, Dictionary<long, double> vramPerAdapter)
    {
        try
        {
            if (_adaptersByLuid.Count < 2)
            {
                return null;
            }

            var primaryLuid = primaryAdapterName is not null
                ? _adaptersByLuid.FirstOrDefault(kv => kv.Value.Name == primaryAdapterName).Key
                : (long?)null;

            var secondaryLuid = _adaptersByLuid.Keys.FirstOrDefault(luid => luid != primaryLuid);
            if (!_adaptersByLuid.TryGetValue(secondaryLuid, out var adapter))
            {
                return null;
            }

            var percent = usagePerAdapter.TryGetValue(secondaryLuid, out var pct) ? pct : 0;
            var usedMb = vramPerAdapter.TryGetValue(secondaryLuid, out var bytes) ? bytes / 1024.0 / 1024.0 : 0;
            var effectiveTotalMb = adapter.TotalVramMb > usedMb ? adapter.TotalVramMb : 0;

            return new GpuAdapterReading(adapter.Name, GpuVendorDetector.ClassifyVendor(adapter.Name), Math.Clamp(percent, 0, 100), usedMb, effectiveTotalMb);
        }
        catch
        {
            return null;
        }
    }

    // Keyed by LUID (see ExtractLuid) -> summed 3D-engine utilization percentage for that adapter.
    private Dictionary<long, double> ReadPerAdapterUsage3DPercent()
    {
        // Same method as Task Manager: sum every process's share of each individual engine
        // ("eng_N"), then the adapter's load is its busiest engine. Counting only engtype_3D read
        // ~8% in D3D12 games such as Shadow of the Tomb Raider, which do most of their work on
        // compute queues, while RTSS/the driver showed ~97%.
        var perEngine = new Dictionary<(long luid, string eng), double>();
        var perAdapter = new Dictionary<long, double>();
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

                var luid = ExtractLuid(name);
                if (luid is null || !IsRealGpuLuid(luid.Value))
                {
                    // Not a real PCI graphics card -- a virtual display adapter (e.g. Meta Quest
                    // Link's "Meta Virtual Monitor") or DXGI's own WARP/software adapter still
                    // shows up here. Counting it made a single-GPU system look like it had a
                    // second card, and could even get picked as "the active one".
                    continue;
                }

                var key = (luid.Value, engMatch.Value.ToLowerInvariant());
                perEngine[key] = perEngine.GetValueOrDefault(key) + value;
            }

            foreach (var ((luid, _), engineTotal) in perEngine)
            {
                perAdapter[luid] = Math.Max(perAdapter.GetValueOrDefault(luid), engineTotal);
            }
        }
        catch
        {
            // Leave whatever was collected so far (possibly empty) -- callers treat an empty
            // dictionary as "no usage data this tick".
        }

        return perAdapter;
    }

    // Keyed by LUID -> summed dedicated-VRAM usage in bytes for that adapter.
    private Dictionary<long, double> ReadPerAdapterVramBytes()
    {
        var perAdapter = new Dictionary<long, double>();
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

                var luid = ExtractLuid(name);
                if (luid is null || !IsRealGpuLuid(luid.Value))
                {
                    continue;
                }

                perAdapter[luid.Value] = perAdapter.GetValueOrDefault(luid.Value) + value;
            }
        }
        catch
        {
            // Leave whatever was collected so far.
        }

        return perAdapter;
    }

    private static long? ExtractLuid(string counterInstanceName)
    {
        var match = LuidPattern.Match(counterInstanceName);
        if (!match.Success)
        {
            return null;
        }

        if (!uint.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out var high) ||
            !uint.TryParse(match.Groups[2].Value, System.Globalization.NumberStyles.HexNumber, null, out var low))
        {
            return null;
        }

        return ((long)high << 32) | low;
    }

    // A LUID only counts as a real GPU if DXGI itself enumerated it (see DxgiAdapterEnumerator) --
    // that list already excludes the software/WARP adapter and is the same identity space these
    // counters' LUID segment comes from.
    private bool IsRealGpuLuid(long luid) => _adaptersByLuid.ContainsKey(luid);
}

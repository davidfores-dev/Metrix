using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Metrix.App.Services;

/// <summary>
/// CPU usage via GetSystemTimes (kernel32) -- the same primitive Task Manager itself uses --
/// and per-physical-core clock speed via WMI's "% Processor Performance" counters. No driver,
/// no process access.
///
/// Deliberately NOT using System.Diagnostics.PerformanceCounter: querying even one legacy
/// perf-counter category ("Processor", "GPU Engine", ...) makes Windows load every registered
/// legacy performance-counter provider DLL into this process (netfxperf, perfdisk, tapiperf,
/// rasctrs, usbperf, and dozens more -- confirmed via the process's own module list). That
/// extensible-counter mechanism is known to be fragile, and on this machine one of those DLLs
/// corrupted the native heap badly enough to crash the whole app a few seconds to a couple of
/// minutes after startup (STATUS_STACK_BUFFER_OVERRUN, always at the same faulting address,
/// confirmed by bisecting every other native call in this app down to zero before finding this
/// one). GetSystemTimes avoids that subsystem entirely.
///
/// Also deliberately NOT using CallNtPowerInformation(ProcessorInformation) for the live clock:
/// on real hardware (confirmed against HWiNFO on the user's own PC, 8c/16t) that API reports a
/// static, nominal number that never reflects turbo/Speed Shift/CPPC boosting, so the HUD
/// showed a clock that never moved even while the real clock was visibly rising with voltage in
/// HWiNFO. WMI's "% Processor Performance" counter
/// (Win32_PerfFormattedData_PerfOS_Processor) is the same ratio-of-base-clock Task Manager uses
/// to show a live, moving GHz value -- it can exceed 100% under turbo, so multiplying it by the
/// processor's rated MaxClockSpeed gives a real, moving effective clock per logical processor.
///
/// Windows exposes one performance-counter instance per *logical* processor (thread), but a
/// hyperthreaded/SMT core should only ever show up once in the HUD (8 cores, not 16 threads).
/// GetLogicalProcessorInformationEx(RelationProcessorCore) gives the real topology -- which
/// logical processor indices share a physical core -- without guessing that sibling threads are
/// simply adjacent indices, so this also holds up on hybrid CPUs where some cores have no SMT
/// sibling at all.
/// </summary>
public sealed class CpuMetricsService : IDisposable
{
    private const int RelationProcessorCore = 0;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(int relationshipType, IntPtr buffer, ref uint returnedLength);

    private long _prevIdle;
    private long _prevKernel;
    private long _prevUser;
    private bool _havePrevious;

    private readonly int[][] _physicalCoreThreadIndices;
    private readonly double _baseClockMhz;

    // Read once: the processor model/vendor never change while the app is running, so there's
    // no reason to hit WMI for them on every tick like the live counters above.
    public string? Name { get; }
    public CpuVendor Vendor { get; }

    // Real physical core count (e.g. 4 on an i7-7700HQ) and logical thread count (8 on the same
    // CPU, with hyperthreading/SMT) -- from the same topology query ReadPerCoreFrequencyMhz/
    // ReadPerCoreUsagePercent already use, not Environment.ProcessorCount alone (which only gives
    // the thread count, not the physical split).
    public int PhysicalCoreCount { get; }
    public int LogicalThreadCount { get; }

    public CpuMetricsService()
    {
        _physicalCoreThreadIndices = DetectPhysicalCoreTopology();
        PhysicalCoreCount = _physicalCoreThreadIndices.Length;
        LogicalThreadCount = _physicalCoreThreadIndices.Sum(core => core.Length);
        _baseClockMhz = ReadBaseClockMhz();
        (Name, Vendor) = ReadProcessorInfo();
    }

    public double ReadUsagePercent()
    {
        try
        {
            if (!GetSystemTimes(out var idle, out var kernel, out var user))
            {
                return 0;
            }

            if (!_havePrevious)
            {
                _prevIdle = idle;
                _prevKernel = kernel;
                _prevUser = user;
                _havePrevious = true;
                return 0;
            }

            var idleDelta = idle - _prevIdle;
            var kernelDelta = kernel - _prevKernel;
            var userDelta = user - _prevUser;

            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;

            var totalDelta = kernelDelta + userDelta;
            if (totalDelta <= 0)
            {
                return 0;
            }

            var busy = totalDelta - idleDelta;
            return Math.Clamp(100.0 * busy / totalDelta, 0, 100);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// One live MHz value per physical core (sized to the real core count -- e.g. 8 on an
    /// 8-core/16-thread CPU, not 16). For a core with SMT siblings, the highest of its
    /// siblings' live frequency is reported, since whichever thread is actually busy reflects
    /// the core's real current boost state.
    /// </summary>
    public double[] ReadPerCoreFrequencyMhz()
    {
        if (_physicalCoreThreadIndices.Length == 0 || _baseClockMhz <= 0)
        {
            return Array.Empty<double>();
        }

        try
        {
            var perThreadPercent = ReadPerThreadPerformancePercent();
            if (perThreadPercent.Count == 0)
            {
                return Array.Empty<double>();
            }

            var result = new double[_physicalCoreThreadIndices.Length];
            for (var coreIndex = 0; coreIndex < _physicalCoreThreadIndices.Length; coreIndex++)
            {
                double best = 0;
                foreach (var threadIndex in _physicalCoreThreadIndices[coreIndex])
                {
                    if (perThreadPercent.TryGetValue(threadIndex, out var percent))
                    {
                        best = Math.Max(best, _baseClockMhz * percent / 100.0);
                    }
                }

                result[coreIndex] = best;
            }

            return result;
        }
        catch
        {
            return Array.Empty<double>();
        }
    }

    /// <summary>
    /// One live usage % per physical core (same sizing/sibling rules as
    /// ReadPerCoreFrequencyMhz). Uses the legacy "Processor" WMI class's basic %busy counter --
    /// exactly what's needed here, unlike the newer "Processor Information" class used above for
    /// frequency scaling. Queried directly via WMI (out-of-process, inside wmiprvse.exe), not
    /// through System.Diagnostics.PerformanceCounter -- see the class-level doc comment for why
    /// that in-process API is avoided entirely in this app.
    /// </summary>
    public double[] ReadPerCoreUsagePercent()
    {
        if (_physicalCoreThreadIndices.Length == 0)
        {
            return Array.Empty<double>();
        }

        try
        {
            var perThreadPercent = ReadPerThreadUsagePercent();
            if (perThreadPercent.Count == 0)
            {
                return Array.Empty<double>();
            }

            var result = new double[_physicalCoreThreadIndices.Length];
            for (var coreIndex = 0; coreIndex < _physicalCoreThreadIndices.Length; coreIndex++)
            {
                double best = 0;
                foreach (var threadIndex in _physicalCoreThreadIndices[coreIndex])
                {
                    if (perThreadPercent.TryGetValue(threadIndex, out var percent))
                    {
                        best = Math.Max(best, percent);
                    }
                }

                result[coreIndex] = best;
            }

            return result;
        }
        catch
        {
            return Array.Empty<double>();
        }
    }

    /// <summary>
    /// One live MHz value per logical thread (sized to LogicalThreadCount, e.g. 8 on an
    /// 8-thread CPU) -- unlike ReadPerCoreFrequencyMhz, does NOT collapse SMT siblings into one
    /// value per physical core.
    /// </summary>
    public double[] ReadPerThreadFrequencyMhz()
    {
        if (LogicalThreadCount == 0 || _baseClockMhz <= 0)
        {
            return Array.Empty<double>();
        }

        try
        {
            var perThreadPercent = ReadPerThreadPerformancePercent();
            if (perThreadPercent.Count == 0)
            {
                return Array.Empty<double>();
            }

            var result = new double[LogicalThreadCount];
            for (var i = 0; i < LogicalThreadCount; i++)
            {
                result[i] = perThreadPercent.TryGetValue(i, out var percent) ? _baseClockMhz * percent / 100.0 : 0;
            }

            return result;
        }
        catch
        {
            return Array.Empty<double>();
        }
    }

    /// <summary>
    /// One live usage % per logical thread (same sizing as ReadPerThreadFrequencyMhz) -- unlike
    /// ReadPerCoreUsagePercent, does NOT collapse SMT siblings into one value per physical core.
    /// </summary>
    public double[] ReadPerThreadUsagePercentArray()
    {
        if (LogicalThreadCount == 0)
        {
            return Array.Empty<double>();
        }

        try
        {
            var perThread = ReadPerThreadUsagePercent();
            if (perThread.Count == 0)
            {
                return Array.Empty<double>();
            }

            var result = new double[LogicalThreadCount];
            for (var i = 0; i < LogicalThreadCount; i++)
            {
                result[i] = perThread.TryGetValue(i, out var v) ? v : 0;
            }

            return result;
        }
        catch
        {
            return Array.Empty<double>();
        }
    }

    private static Dictionary<int, double> ReadPerThreadUsagePercent()
    {
        var result = new Dictionary<int, double>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, PercentProcessorTime FROM Win32_PerfFormattedData_PerfOS_Processor");

            foreach (ManagementObject obj in searcher.Get())
            {
                var name = obj["Name"] as string;
                if (name is null || name == "_Total" || !int.TryParse(name, out var threadIndex))
                {
                    continue;
                }

                result[threadIndex] = Math.Clamp(Convert.ToDouble(obj["PercentProcessorTime"]), 0, 100);
            }
        }
        catch
        {
            // Leave whatever was collected (possibly nothing); callers treat an empty map as
            // "unavailable".
        }

        return result;
    }

    private static Dictionary<int, double> ReadPerThreadPerformancePercent()
    {
        var result = new Dictionary<int, double>();
        try
        {
            // "% Processor Performance" lives on the newer "Processor Information" perfmon
            // object (WMI class below), NOT on the legacy "Processor" object
            // (Win32_PerfFormattedData_PerfOS_Processor) -- that older one only has basic
            // %busy/%idle counters and has no frequency-scaling-aware property at all.
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, PercentProcessorPerformance FROM Win32_PerfFormattedData_Counters_ProcessorInformation");

            foreach (ManagementObject obj in searcher.Get())
            {
                var name = obj["Name"] as string;
                if (name is null)
                {
                    continue;
                }

                // Instance names here are "<NUMA node>,<logical processor index>" (e.g. "0,0",
                // "0,15") or "_Total" -- take whatever follows the last comma.
                var indexPart = name.Contains(',') ? name[(name.LastIndexOf(',') + 1)..] : name;
                if (!int.TryParse(indexPart, out var threadIndex))
                {
                    continue; // skips "_Total" and anything else unparseable.
                }

                result[threadIndex] = Convert.ToDouble(obj["PercentProcessorPerformance"]);
            }
        }
        catch
        {
            // Leave whatever was collected (possibly nothing); callers treat an empty map as
            // "unavailable".
        }

        return result;
    }

    private static double ReadBaseClockMhz()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT MaxClockSpeed FROM Win32_Processor");
            foreach (ManagementObject obj in searcher.Get())
            {
                if (obj["MaxClockSpeed"] is uint mhz && mhz > 0)
                {
                    return mhz;
                }
            }
        }
        catch
        {
            // WMI not available; live clock stays unavailable (0).
        }

        return 0;
    }

    // Win32_Processor.Name comes back as a marketing string like
    // "Intel(R) Core(TM) i7-7700HQ CPU @ 2.80GHz" -- strip the (R)/(TM) legal noise and the
    // trailing clock speed (already shown live, separately, by ReadPerCoreFrequencyMhz) so the
    // HUD shows just "Intel Core i7-7700HQ". Manufacturer comes back as the raw CPUID vendor
    // string ("GenuineIntel"/"AuthenticAMD") -- used only to pick the HUD's per-vendor title
    // color (see HudViewModel), not shown anywhere itself.
    private static (string? Name, CpuVendor Vendor) ReadProcessorInfo()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, Manufacturer FROM Win32_Processor");
            foreach (ManagementObject obj in searcher.Get())
            {
                var rawName = obj["Name"] as string;
                var name = !string.IsNullOrWhiteSpace(rawName) ? CleanProcessorName(rawName) : null;

                var manufacturer = (obj["Manufacturer"] as string ?? string.Empty).ToUpperInvariant();
                var vendor = manufacturer switch
                {
                    _ when manufacturer.Contains("AMD") => CpuVendor.Amd,
                    _ when manufacturer.Contains("INTEL") => CpuVendor.Intel,
                    _ => CpuVendor.Unknown
                };

                return (name, vendor);
            }
        }
        catch
        {
            // WMI not available; name/vendor stay unknown.
        }

        return (null, CpuVendor.Unknown);
    }

    private static string CleanProcessorName(string rawName)
    {
        var cleaned = rawName
            .Replace("(R)", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("(TM)", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("(C)", string.Empty, StringComparison.OrdinalIgnoreCase);

        cleaned = Regex.Replace(cleaned, @"\s*CPU\s*@\s*[\d.]+\s*GHz\s*$", string.Empty, RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"\s{2,}", " ");

        return cleaned.Trim();
    }

    private static int[][] DetectPhysicalCoreTopology()
    {
        var buffer = IntPtr.Zero;
        try
        {
            uint length = 0;
            GetLogicalProcessorInformationEx(RelationProcessorCore, IntPtr.Zero, ref length);
            if (length == 0)
            {
                return FallbackOneThreadPerCore();
            }

            buffer = Marshal.AllocHGlobal((int)length);
            if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buffer, ref length))
            {
                return FallbackOneThreadPerCore();
            }

            var cores = new List<int[]>();
            var offset = 0;
            while (offset < length)
            {
                var recordPtr = buffer + offset;
                var relationship = Marshal.ReadInt32(recordPtr);
                var size = (uint)Marshal.ReadInt32(recordPtr + 4);
                if (size == 0)
                {
                    break; // malformed; stop rather than loop forever.
                }

                if (relationship == RelationProcessorCore)
                {
                    var groupCount = Marshal.ReadInt16(recordPtr + 30);
                    if (groupCount >= 1)
                    {
                        // Only the first group is read: consumer desktops have a single
                        // processor group (up to 64 logical processors), which covers every
                        // real system this app targets.
                        var mask = (ulong)Marshal.ReadInt64(recordPtr + 32);
                        var threads = new List<int>();
                        for (var bit = 0; bit < 64; bit++)
                        {
                            if ((mask & (1UL << bit)) != 0)
                            {
                                threads.Add(bit);
                            }
                        }

                        if (threads.Count > 0)
                        {
                            cores.Add(threads.ToArray());
                        }
                    }
                }

                offset += (int)size;
            }

            return cores.Count > 0 ? cores.ToArray() : FallbackOneThreadPerCore();
        }
        catch
        {
            return FallbackOneThreadPerCore();
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    private static int[][] FallbackOneThreadPerCore()
    {
        var count = Environment.ProcessorCount;
        var cores = new int[count][];
        for (var i = 0; i < count; i++)
        {
            cores[i] = new[] { i };
        }

        return cores;
    }

    public void Dispose()
    {
    }
}

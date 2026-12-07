using System.Collections.Concurrent;
using System.Security.Principal;
using Metrix.App.Native;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace Metrix.App.Services;

/// <summary>
/// FPS / frame-time / 1% low, captured the same passive way PresentMon and CapFrameX do it:
/// by listening to the "Microsoft-Windows-DXGI" ETW provider, which the OS and GPU driver
/// already emit a Present event into for every frame. This is read-only consumption of an
/// OS-level trace — it never attaches to, hooks, or injects into the game process, so it is
/// invisible to anti-cheat process/memory monitoring. It does need the app to run elevated,
/// because starting any real-time ETW session requires SeSystemProfilePrivilege — that's an
/// OS requirement unrelated to anti-cheat.
/// </summary>
public sealed class FrameMetricsService : IDisposable
{
    // Confirmed empirically (2026-12-03) with a standalone probe dumping every event
    // TraceEvent reports for this provider: the DXGI manifest's "Present" task/"Start"
    // opcode comes through as EventName "Present/Start", not "Present_Start" -- matching
    // on TaskName+OpcodeName instead of the formatted EventName avoids depending on that
    // exact separator.
    private const string PresentTaskName = "Present";
    private const string StartOpcodeName = "Start";
    private const int MaxSamples = 2000;
    private const uint DxgiPresentTest = 0x1;

    // Diagnostic: how many presents arrived with each value of (Flags & 0x3), to confirm in
    // metrix-diag.log that the extra presents really are DXGI_PRESENT_TEST ones.
    private readonly int[] _flagCounts = new int[4];

    private readonly ConcurrentQueue<(DateTime timestamp, int pid, ulong swapChain)> _presents = new();
    private readonly object _sessionLock = new();
    private TraceEventSession? _session;
    private Task? _processingTask;
    private int _trackedPid = -1;

    // Only ever re-reads presents newer than this, so two calls close together split the
    // frames between them instead of both re-averaging the same overlapping window -- that
    // overlap was what made ReadFrameStats effectively resample the same few frames repeatedly.
    private DateTime _lastReadTimestamp = DateTime.MinValue;

    // Throttle for the temporary diagnostic logging in ReadFrameStats below.
    private DateTime _lastDiagLog = DateTime.MinValue;

    public bool IsAvailable { get; private set; }

    public FrameMetricsService()
    {
        if (!IsElevated())
        {
            IsAvailable = false;
            Diag("not elevated");
            return;
        }

        try
        {
            StartEtwSession();
            IsAvailable = true;
            Diag("ETW session started OK");
        }
        catch (Exception ex)
        {
            IsAvailable = false;
            Diag("StartEtwSession threw: " + ex);
        }
    }

    private static void Diag(string message)
    {
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "metrix-diag.log"),
                $"[{DateTime.Now:O}] {message}\n");
        }
        catch
        {
        }
    }

    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    private void StartEtwSession()
    {
        var sessionName = "Metrix-" + Guid.NewGuid();
        _session = new TraceEventSession(sessionName) { StopOnDispose = true };
        _session.EnableProvider("Microsoft-Windows-DXGI");

        _session.Source.Dynamic.All += OnEtwEvent;

        _processingTask = Task.Factory.StartNew(
            () => _session.Source.Process(),
            TaskCreationOptions.LongRunning);
    }

    private void OnEtwEvent(TraceEvent data)
    {
        if (data.TaskName != PresentTaskName || data.OpcodeName != StartOpcodeName)
        {
            return;
        }

        // A single process can drive more than one DXGI swapchain at once (its own render
        // target plus, say, an in-process overlay's swapchain) -- those present at unrelated
        // rates and interleave in this same ETW stream. Tagging each sample with its swapchain
        // lets ReadFrameStats isolate the one that's actually the game's render loop instead of
        // averaging deltas across unrelated present cadences, which is what produced wild,
        // meaningless spikes before. Falls back to 0 (treated as "unknown/single swapchain")
        // if this particular provider version ever doesn't carry the field.
        ulong swapChain = 0;
        try
        {
            var raw = data.PayloadByName("pIDXGISwapChain");
            if (raw is not null)
            {
                swapChain = Convert.ToUInt64(raw);
            }
        }
        catch
        {
            // Field not present on this OS/driver's manifest -- keep swapChain at 0.
        }

        // DXGI_PRESENT_TEST (0x1): the game is only asking "would a present succeed / is my
        // window occluded?" -- nothing is rendered or shown, but the OS still emits a
        // Present/Start event for it. Some games (Shadow of the Tomb Raider, D3D12) issue one of
        // these next to every real present, which doubled the FPS and gave sub-millisecond
        // frametimes. PresentMon ignores them the same way.
        uint flags = 0;
        try
        {
            var rawFlags = data.PayloadByName("Flags");
            if (rawFlags is not null)
            {
                flags = Convert.ToUInt32(rawFlags);
            }
        }
        catch
        {
        }

        Interlocked.Increment(ref _flagCounts[flags & 0x3]);
        if ((flags & DxgiPresentTest) != 0)
        {
            return;
        }

        _presents.Enqueue((data.TimeStamp, data.ProcessID, swapChain));
        while (_presents.Count > MaxSamples && _presents.TryDequeue(out _))
        {
        }
    }

    public (double fps, double fps1PercentLow, double frameTimeMs, double[] recentFrameTimesMs) ReadFrameStats()
    {
        if (!IsAvailable)
        {
            return (0, 0, 0, Array.Empty<double>());
        }

        var foregroundPid = ForegroundWindow.GetForegroundProcessId();
        if (foregroundPid != _trackedPid)
        {
            _trackedPid = foregroundPid;
            // Drain stale samples from the previous foreground process.
            while (_presents.TryDequeue(out _))
            {
            }
            _lastReadTimestamp = DateTime.MinValue;
            return (0, 0, 0, Array.Empty<double>());
        }

        var samples = _presents
            .Where(p => p.pid == foregroundPid && p.timestamp > _lastReadTimestamp)
            .OrderBy(p => p.timestamp)
            .ToArray();

        if (samples.Length < 2)
        {
            return (0, 0, 0, Array.Empty<double>());
        }

        // Pick whichever swapchain presented the most in this batch -- that's the game's real
        // render loop. A secondary swapchain (an overlay, a loading-screen spinner) presents far
        // less often and would otherwise inject unrelated, wildly different deltas into the mix.
        // If the field wasn't available at all (every sample tagged 0), this just picks the only
        // group there is, i.e. behaves exactly like before.
        var swapChainGroups = samples.GroupBy(p => p.swapChain).OrderByDescending(g => g.Count()).ToArray();
        var dominantSwapChain = swapChainGroups.First().Key;

        // TEMP DIAGNOSTIC (2026-12-06): dumping raw swapchain grouping to find out why FPS
        // reads ~2x real -- remove once root-caused. Throttled to ~once/sec to avoid flooding
        // the log at a 33ms poll rate.
        if ((DateTime.Now - _lastDiagLog).TotalSeconds >= 1)
        {
            _lastDiagLog = DateTime.Now;
            var groupsSummary = string.Join(", ", swapChainGroups.Select(g => $"0x{g.Key:X}={g.Count()}"));
            var flagSummary = $"flags0={Interlocked.Exchange(ref _flagCounts[0], 0)} test={Interlocked.Exchange(ref _flagCounts[1], 0)} noseq={Interlocked.Exchange(ref _flagCounts[2], 0)} both={Interlocked.Exchange(ref _flagCounts[3], 0)}";
            Diag($"pid={foregroundPid} batchSamples={samples.Length} groups=[{groupsSummary}] dominant=0x{dominantSwapChain:X} {flagSummary}");
        }

        var timestamps = samples
            .Where(p => p.swapChain == dominantSwapChain)
            .Select(p => p.timestamp)
            .OrderBy(t => t)
            .ToArray();

        // Advance the cursor past everything in this batch regardless of which swapchain it
        // belonged to, so a discarded secondary-swapchain sample is never re-considered later.
        _lastReadTimestamp = samples[^1].timestamp;

        if (timestamps.Length < 2)
        {
            return (0, 0, 0, Array.Empty<double>());
        }

        var frameTimes = new List<double>(timestamps.Length - 1);
        for (var i = 1; i < timestamps.Length; i++)
        {
            var deltaMs = (timestamps[i] - timestamps[i - 1]).TotalMilliseconds;
            if (deltaMs > 0)
            {
                frameTimes.Add(deltaMs);
            }
        }

        if (frameTimes.Count == 0)
        {
            return (0, 0, 0, Array.Empty<double>());
        }

        var avgFrameTimeMs = frameTimes.Average();
        var fps = 1000.0 / avgFrameTimeMs;

        var worstCount = Math.Max(1, frameTimes.Count / 100);
        var worstFrameTimes = frameTimes.OrderDescending().Take(worstCount).Average();
        var fps1PercentLow = 1000.0 / worstFrameTimes;

        // The frametime number is "how long did the last actual frame take", a single real
        // measurement -- not an average over the whole batch (that's what FPS already is, just
        // inverted). Averaging it would make it redundant with the FPS figure instead of telling
        // the user anything distinct.
        var lastFrameTimeMs = frameTimes[^1];

        return (fps, fps1PercentLow, lastFrameTimeMs, frameTimes.ToArray());
    }

    public void Dispose()
    {
        lock (_sessionLock)
        {
            _session?.Dispose();
            _session = null;
        }
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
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
    private System.Threading.Timer? _flushTimer;

    // Only ever re-reads presents newer than this, so two calls close together split the
    // frames between them instead of both re-averaging the same overlapping window -- that
    // overlap was what made ReadFrameStats effectively resample the same few frames repeatedly.
    private DateTime _lastReadTimestamp = DateTime.MinValue;

    // Throttle for the temporary diagnostic logging in ReadFrameStats below -- also doubles as
    // the recompute interval for _cachedDominantSwapChain (see ReadFrameStats).
    private DateTime _lastDiagLog = DateTime.MinValue;
    private ulong _cachedDominantSwapChain;

    // The pid ReadFrameStats actually reads from -- see the long comment in ReadFrameStats for
    // why this is NOT simply "whatever GetForegroundProcessId() says right now".
    private int? _trackedPid;
    private int? _candidatePid;
    private int _candidateStreak;
    private const int CandidateStreakThreshold = 5;

    // Set whenever a read comes back with nothing to report (no tracked pid yet, or it's gone
    // quiet -- e.g. alt-tabbed out) so the NEXT successful read knows the very first delta it
    // would compute spans that gap, not one real frame -- see ReadFrameStats.
    private bool _resumedAfterGap = true;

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

    // A plain existence check (Process.GetProcessById throws if the pid is gone) -- the same
    // read-only query Task Manager itself performs. Never opens a handle for memory access, never
    // attaches a debugger, never touches the target process's own memory/threads in any way, so
    // this carries none of the anti-cheat risk actual hooking/injection would.
    private static bool IsProcessRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    // Fixed, not a fresh Guid per launch: TraceEventSession(name) with its default
    // TraceEventSessionOptions.Create stops and replaces any existing ETW session of the same
    // name before creating the new one. A unique-per-launch name instead meant every run left
    // its own independent session behind if the process ever ended without running Dispose() --
    // a crash, a forced kill (Task Manager, "Stop-Process -Force"), anything that skips normal
    // shutdown. Windows caps the number of concurrently active trace sessions (observed failure:
    // COMException 0x800705AA, ERROR_NO_SYSTEM_RESOURCES); enough orphaned sessions accumulate
    // over time and every future launch's StartEtwSession throws that, permanently disabling FPS
    // ("ejecuta como administrador") until someone manually stops them (`logman query -ets`).
    // Reusing one fixed name makes every launch self-heal: it closes out whatever the previous
    // run left running, however it ended, before opening its own.
    private const string EtwSessionName = "Metrix-FrameMetrics";

    private void StartEtwSession()
    {
        _session = new TraceEventSession(EtwSessionName) { StopOnDispose = true };
        _session.EnableProvider("Microsoft-Windows-DXGI");

        _session.Source.Dynamic.All += OnEtwEvent;

        _processingTask = Task.Factory.StartNew(
            () => _session.Source.Process(),
            TaskCreationOptions.LongRunning);

        // Real-time ETW sessions don't hand events to this process the instant they happen --
        // Windows only flushes a session's trace buffers to its real-time consumer on its own
        // internal timer, which defaults to roughly one second. Between flushes, _presents gets
        // nothing new at all: the graph's newest real sample stays frozen while wall-clock "now"
        // keeps moving, so a growing gap opens up at the right edge -- then the flush finally
        // delivers everything that piled up and it all lands at once, snapping the gap shut in
        // one visible jump. That's "se queda sin linea y luego aparece de golpe el trozo",
        // repeating roughly once a second ("tap... tap... tap"). Calling Flush() ourselves on a
        // short timer forces Windows to hand over whatever's buffered right now instead of
        // waiting for its own timer, turning that once-a-second burst into a steady trickle small
        // enough per tick to never show as a visible jump.
        _flushTimer = new System.Threading.Timer(_ => _session?.Flush(), null, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50));
    }

    // How many times OnEtwEvent has caught and swallowed an exception -- logged (throttled) so a
    // recurrence is visible in metrix-diag.log without flooding it.
    private int _eventExceptionCount;
    private DateTime _lastEventExceptionLog = DateTime.MinValue;

    private void OnEtwEvent(TraceEvent data)
    {
        // The whole body is wrapped: Dynamic.All delivers EVERY event this provider emits, not
        // just "Present/Start" -- the DXGI manifest has many other event types (Blt, Flip,
        // PresentHistoryToken, etc.), and touching .TaskName/.OpcodeName/PayloadByName on one
        // whose actual payload doesn't match what TraceEvent's dynamic parser expects can throw.
        // Before this try/catch existed, that exception propagated out of this callback into
        // TraceEventSession's real-time processing loop (_processingTask below), which silently
        // killed that loop for the rest of the process's lifetime -- every metric (FPS, frametime,
        // the graph) froze at once with no crash and nothing in any log, exactly matching "toda la
        // telemetria se queda colgada, incluidos fps" after playing for a while. One malformed
        // event must never be able to take down the entire capture for the rest of the session.
        try
        {
            if (data.TaskName != PresentTaskName || data.OpcodeName != StartOpcodeName)
            {
                return;
            }

            // Microsoft-Windows-DXGI is a SYSTEM-WIDE provider -- every DXGI-presenting process on
            // the machine feeds this same callback: the game, the browser, Explorer/DWM, Radeon
            // ReLive's own capture, Afterburner's OSD, and Metrix's own WPF overlay window (WPF
            // renders through DXGI too). _presents is one shared, fixed-size ring buffer
            // (MaxSamples), so every one of those unrelated processes was competing for the same
            // 2000 slots as the game. A burst of presents from anything else could evict the
            // game's own real samples before ReadFrameStats ever got to read them -- an
            // intermittent freeze that depends on what else happens to be presenting at that
            // moment, not on anything wrong with the game's own frame pacing or with the drawing
            // code. Dropping every other process's events right here, before they ever reach the
            // shared buffer, means the game in foreground always has the full 2000-sample budget
            // to itself.
            var foregroundPid = ForegroundWindow.GetForegroundProcessId();
            if (data.ProcessID != foregroundPid)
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
        catch (Exception ex)
        {
            Interlocked.Increment(ref _eventExceptionCount);
            if ((DateTime.Now - _lastEventExceptionLog).TotalSeconds >= 5)
            {
                _lastEventExceptionLog = DateTime.Now;
                Diag($"OnEtwEvent swallowed exception (count={_eventExceptionCount}): {ex}");
            }
        }
    }

    public (double fps, double fps1PercentLow, double frameTimeMs, (DateTime Timestamp, double Ms)[] recentFrames) ReadFrameStats()
    {
        if (!IsAvailable)
        {
            _resumedAfterGap = true;
            return (0, 0, 0, Array.Empty<(DateTime, double)>());
        }

        // Which process's presents actually get read is deliberately NOT just "whatever has
        // focus right now". OnEtwEvent (above) only enqueues presents from the CURRENT foreground
        // process, so the instant the user alt-tabs away (desktop, Radeon ReLive's own UI, a
        // tooltip, anything), the game's own presents stop arriving entirely. Blindly re-filtering
        // by the new foreground pid here used to mean FPS/frametime/the graph switched to
        // reporting whatever that other window happens to present instead -- rare, irregular, and
        // from a completely unrelated render path, which is exactly what produced numbers that
        // don't even agree with each other (seen live: "FPS 10, 4.3 ms" while sitting on ReLive's
        // own recording screen -- 10 fps implies roughly 100ms, not 4.3).
        //
        // _trackedPid only ever gets adopted/replaced when the candidate has ACTUALLY produced a
        // real new DXGI present -- not merely "it has focus right now". An earlier version of
        // this used "replace it once the old one exits" instead, which broke completely: at
        // launch, whatever happens to be foreground for the very first read (explorer.exe behind
        // a UAC prompt, before the game's own window even has focus yet) got locked in, and since
        // explorer.exe is long-lived and never "exits", _trackedPid stayed stuck on it for the
        // rest of the session -- the graph, FPS and 1% low never showed anything again.
        //
        // "Has it actually produced a real present" turned out not to be enough on its own
        // either: practically every windowed app on Windows emits SOME Microsoft-Windows-DXGI
        // Present events too (that's how DWM composites ordinary windows, not just games) --
        // confirmed live by Metrix showing "FPS 135" while the foreground window was a photo
        // editor, nothing to do with any game. Gating on "is the foreground window fullscreen"
        // was tried next, but that broke windowed/borderless play entirely -- Metrix has to work
        // in fullscreen, borderless-fullscreen, AND plain windowed mode, and a windowed game
        // never covers the whole monitor.
        //
        // What actually tells a real game apart from a window that merely presents SOMETHING
        // (a UI repaint, a single frame) is SUSTAINED presenting: a real render loop keeps
        // producing new presents tick after tick, where an incidental one-off repaint doesn't.
        // A candidate pid only gets adopted as _trackedPid once it's shown new presents for
        // CandidateStreakThreshold consecutive polls in a row (~165ms). That alone turned out to
        // be not quite enough either: Radeon Software's own "Grabando ahora" screen keeps an
        // indicator animating continuously while a recording is active, which sustains that same
        // streak just as well as a real game loop does -- live-captured proof was Metrix showing
        // "FPS 1123 / 1,4 ms" while sitting on that exact screen (no game in sight), right after
        // the user alt-tabbed there mid-recording. The sustained-presenting check alone can only
        // tell "is something actively rendering", never "is that something a game" -- so it must
        // not be allowed to steal _trackedPid away from a game that's merely gone quiet because
        // the user tabbed out (still running, just not foreground, so OnEtwEvent stops seeing its
        // presents). It's only safe to look for a NEW candidate once the OLD tracked process has
        // actually exited -- checked via a plain, read-only Process.GetProcessById existence
        // check (the same kind of call Task Manager itself makes; it does not attach, hook, or
        // inject into the game in any way). Until then, _trackedPid simply stays put: no new
        // samples arrive for it while it's backgrounded, so FPS/frametime/the graph correctly
        // freeze instead of being repainted with whatever else happens to be sustaining presents
        // at that moment -- restoring the old "alt-tab corta la metrica" behaviour, in all three
        // window modes, with no fullscreen/window-geometry gating at all.
        if (_trackedPid is { } currentTrackedPid && IsProcessRunning(currentTrackedPid))
        {
            _candidatePid = null;
            _candidateStreak = 0;
        }
        else
        {
            _trackedPid = null;

            var foregroundPid = ForegroundWindow.GetForegroundProcessId();
            var foregroundHasNewSamples = _presents.Any(p => p.pid == foregroundPid && p.timestamp > _lastReadTimestamp);

            if (foregroundHasNewSamples)
            {
                if (_candidatePid == foregroundPid)
                {
                    _candidateStreak++;
                }
                else
                {
                    _candidatePid = foregroundPid;
                    _candidateStreak = 1;
                }

                if (_candidateStreak >= CandidateStreakThreshold)
                {
                    _trackedPid = foregroundPid;
                    _candidatePid = null;
                    _candidateStreak = 0;
                }
            }
            else
            {
                _candidatePid = null;
                _candidateStreak = 0;
            }
        }

        if (_trackedPid is not { } trackedPid)
        {
            _resumedAfterGap = true;
            return (0, 0, 0, Array.Empty<(DateTime, double)>());
        }

        // _presents is enqueued in the order the single ETW processing thread receives events --
        // but that is delivery order, not necessarily true present order. A real-time ETW
        // session buffers events per-CPU, and forcing frequent Flush() calls (see
        // StartEtwSession) makes the normal cross-CPU-buffer reordering far more visible: an
        // event whose real timestamp is slightly OLDER than ones already delivered can still
        // arrive a little late and land after them in this queue. Below, frame deltas are
        // computed as (this timestamp - previous timestamp in the array); feeding that an
        // out-of-order pair produces a delta against a timestamp that isn't really the
        // immediately-preceding frame, which can be far larger than any real frame actually
        // took -- a fake spike that "fattens" the line with values that never happened. Sorting
        // here (over just this small batch, not the full MaxSamples buffer) restores true
        // chronological order before any delta math touches it.
        var samples = _presents
            .Where(p => p.pid == trackedPid && p.timestamp > _lastReadTimestamp)
            .OrderBy(p => p.timestamp)
            .ToArray();

        if (samples.Length < 2)
        {
            _resumedAfterGap = true;
            return (0, 0, 0, Array.Empty<(DateTime, double)>());
        }

        // Pick whichever swapchain presents most OVERALL for this process (every buffered sample,
        // up to MaxSamples -- several real seconds), not just this call's tiny new-since-last-read
        // batch. That batch can be as few as 2 presents in one 33ms poll; if those 2 happen to
        // belong to a secondary swapchain (an overlay's own -- RTSS, Radeon ReLive, Game Bar, which
        // present far less often and far more irregularly than the game's real render loop), the
        // entire 1-second stats window below would get built from that overlay's irregular cadence
        // instead of the game's, producing large, completely fake "stutter" deltas that don't
        // correspond to anything that actually happened on screen. Grouping over the full buffer
        // instead makes the dominant pick stable poll-to-poll.
        //
        // Recomputed at most once a second (piggybacking on the existing diag throttle below),
        // not on every 33ms poll: a full scan + group-by over up to MaxSamples buffered presents,
        // 30 times a second, forever, is real sustained CPU and allocation work -- which game and
        // dominant swapchain is active doesn't change nearly that fast. That churn was generating
        // enough GC pressure to periodically stall the whole process, which is what read as "la
        // app dibuja, se queda colgada, dibuja, se queda colgada" in a steady cycle.
        if ((DateTime.Now - _lastDiagLog).TotalSeconds >= 1)
        {
            _lastDiagLog = DateTime.Now;
            var allPidSamples = _presents.Where(p => p.pid == trackedPid).ToArray();
            var swapChainGroups = allPidSamples.GroupBy(p => p.swapChain).OrderByDescending(g => g.Count()).ToArray();
            _cachedDominantSwapChain = swapChainGroups.First().Key;

            var groupsSummary = string.Join(", ", swapChainGroups.Select(g => $"0x{g.Key:X}={g.Count()}"));
            var flagSummary = $"flags0={Interlocked.Exchange(ref _flagCounts[0], 0)} test={Interlocked.Exchange(ref _flagCounts[1], 0)} noseq={Interlocked.Exchange(ref _flagCounts[2], 0)} both={Interlocked.Exchange(ref _flagCounts[3], 0)}";
            Diag($"pid={trackedPid} batchSamples={samples.Length} groups=[{groupsSummary}] dominant=0x{_cachedDominantSwapChain:X} {flagSummary}");
        }
        var dominantSwapChain = _cachedDominantSwapChain;

        var previousCursor = _lastReadTimestamp;
        // Advance the cursor past everything in this batch regardless of which swapchain it
        // belonged to, so a discarded secondary-swapchain sample is never re-considered later.
        _lastReadTimestamp = samples[^1].timestamp;

        // FPS/1% low are computed over a trailing ~1 second window of the dominant swapchain's
        // ENTIRE recent history (not just this call's tiny new-since-last-read batch) -- same
        // window RTSS/Afterburner use for their own OSD. Averaging only the 2-10 samples that
        // happened to land in one ~33ms poll made the number jump around far more than theirs,
        // which is why side-by-side they never agreed even once the double-counting bug (above)
        // was fixed.
        var statsWindowStart = samples[^1].timestamp - TimeSpan.FromSeconds(1);
        // Sorted for the same reason `samples` above is: this still reads straight off _presents,
        // which real-time, Flush()-forced ETW delivery can hand us very slightly out of
        // chronological order. newFrames below (built from this array) is what actually becomes
        // OverlayWindow's FrameTimeHistory, and that code's reverse scan assumes it's strictly
        // chronological to know when it's safe to stop early -- a single out-of-order timestamp
        // sneaking in here broke that assumption, which looked like the graph's left edge no
        // longer dropping old samples ("entra pero no sale") even while new ones kept arriving.
        var windowTimestamps = _presents
            .Where(p => p.pid == trackedPid && p.swapChain == dominantSwapChain && p.timestamp >= statsWindowStart)
            .Select(p => p.timestamp)
            .OrderBy(t => t)
            .ToArray();

        if (windowTimestamps.Length < 2)
        {
            _resumedAfterGap = true;
            return (0, 0, 0, Array.Empty<(DateTime, double)>());
        }

        var frameTimes = new List<double>(windowTimestamps.Length - 1);
        // Real ETW timestamp paired with each new delta -- NOT reconstructed/approximated from
        // DateTime.Now minus accumulated deltas (what this used to do). That approximation was
        // anchored fresh to "now" every single tick, independent of previous ticks, so it wasn't
        // guaranteed to stay monotonically increasing across tick boundaries (a tick that lagged
        // slightly less than the previous one could produce a timestamp earlier than one already
        // stored) -- OverlayWindow.UpdateFrameGraph assumes FrameTimeHistory is strictly
        // chronological, so that produced a tangled, self-crossing line instead of a clean
        // left-to-right trace. Using the real ETW-captured timestamp for each present removes the
        // approximation (and the bug) entirely.
        var newFrames = new List<(DateTime Timestamp, double Ms)>();
        // Whenever the previous call(s) had nothing to report (no tracked pid yet, alt-tabbed
        // out, a dry spell), _resumedAfterGap is left set -- so the FIRST genuinely-new delta
        // computed this call is between a present from before that gap and one from after it,
        // which is real elapsed time but not a real single frame's cost. Reporting it as one
        // would draw a tall, fake-looking spike (and specifically the near-vertical segment seen
        // right at the point data resumes) for something that was never an actual in-game
        // stutter. Skipping just that first one lets the rest of the real data through untouched.
        var skipFirstNewFrame = _resumedAfterGap;
        _resumedAfterGap = false;
        for (var i = 1; i < windowTimestamps.Length; i++)
        {
            var deltaMs = (windowTimestamps[i] - windowTimestamps[i - 1]).TotalMilliseconds;
            if (deltaMs <= 0)
            {
                continue;
            }

            frameTimes.Add(deltaMs);
            if (windowTimestamps[i] > previousCursor)
            {
                if (skipFirstNewFrame)
                {
                    skipFirstNewFrame = false;
                    continue;
                }

                // Only the genuinely new-since-last-read deltas go to the caller's per-frame
                // graph/history -- that still needs exactly-once-per-real-frame data, unlike the
                // FPS figure above which deliberately re-examines the same trailing window every
                // call for stability.
                newFrames.Add((windowTimestamps[i], deltaMs));
            }
        }

        if (frameTimes.Count == 0)
        {
            _resumedAfterGap = true;
            return (0, 0, 0, Array.Empty<(DateTime, double)>());
        }

        var avgFrameTimeMs = frameTimes.Average();
        var fps = 1000.0 / avgFrameTimeMs;

        var worstCount = Math.Max(1, frameTimes.Count / 100);
        var worstFrameTimes = frameTimes.OrderDescending().Take(worstCount).Average();
        var fps1PercentLow = 1000.0 / worstFrameTimes;

        // The frametime number is "how long did the last actual frame take", a single real
        // measurement -- not an average over the whole window (that's what FPS already is, just
        // inverted). Averaging it would make it redundant with the FPS figure instead of telling
        // the user anything distinct.
        var lastFrameTimeMs = frameTimes[^1];

        return (fps, fps1PercentLow, lastFrameTimeMs, newFrames.ToArray());
    }

    public void Dispose()
    {
        lock (_sessionLock)
        {
            _flushTimer?.Dispose();
            _flushTimer = null;
            _session?.Dispose();
            _session = null;
        }
    }
}

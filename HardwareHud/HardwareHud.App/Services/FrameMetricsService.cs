using System.Collections.Concurrent;
using System.Security.Principal;
using HardwareHud.App.Native;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace HardwareHud.App.Services;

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
    private const int MaxSamples = 1000;

    private readonly ConcurrentQueue<(DateTime timestamp, int pid)> _presents = new();
    private readonly object _sessionLock = new();
    private TraceEventSession? _session;
    private Task? _processingTask;
    private int _trackedPid = -1;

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
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hardwarehud-diag.log"),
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
        var sessionName = "HardwareHud-" + Guid.NewGuid();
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

        _presents.Enqueue((data.TimeStamp, data.ProcessID));
        while (_presents.Count > MaxSamples && _presents.TryDequeue(out _))
        {
        }
    }

    public (double fps, double fps1PercentLow, double frameTimeMs) ReadFrameStats()
    {
        if (!IsAvailable)
        {
            return (0, 0, 0);
        }

        var foregroundPid = ForegroundWindow.GetForegroundProcessId();
        if (foregroundPid != _trackedPid)
        {
            _trackedPid = foregroundPid;
            // Drain stale samples from the previous foreground process.
            while (_presents.TryDequeue(out _))
            {
            }
            return (0, 0, 0);
        }

        var timestamps = _presents
            .Where(p => p.pid == foregroundPid)
            .Select(p => p.timestamp)
            .OrderBy(t => t)
            .ToArray();

        if (timestamps.Length < 2)
        {
            return (0, 0, 0);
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
            return (0, 0, 0);
        }

        var avgFrameTimeMs = frameTimes.Average();
        var fps = 1000.0 / avgFrameTimeMs;

        var worstCount = Math.Max(1, frameTimes.Count / 100);
        var worstFrameTimes = frameTimes.OrderDescending().Take(worstCount).Average();
        var fps1PercentLow = 1000.0 / worstFrameTimes;

        return (fps, fps1PercentLow, frameTimes[^1]);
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

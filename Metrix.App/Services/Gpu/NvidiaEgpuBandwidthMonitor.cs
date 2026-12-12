using System.Diagnostics;
using System.Globalization;

namespace Metrix.App.Services.Gpu;

/// <summary>
/// Real-time PCIe throughput for the Thunderbolt eGPU specifically, read from "nvidia-smi" --
/// the command-line tool that ships with every NVIDIA driver install, no extra download. The
/// eGPU's only path to the CPU is the PCIe tunnel Thunderbolt carries, so the card's live PCIe
/// rx/tx throughput is exactly what's flowing through the cable right now, and its currently
/// negotiated link generation/width is the cable+dock's actual, present, possibly-degraded
/// capacity -- not a spec-sheet number.
///
/// Which of the (two or more) NVIDIA adapters nvidia-smi lists *is* the eGPU is found by its PCIe
/// link width, not by name or by "whichever Metrix currently considers the busier/secondary GPU"
/// -- that ranking flips tick to tick with whichever card is doing more work, which made this
/// occasionally read the internal GPU's own link info instead (seen live: "x16 Gen1" -- the
/// internal card's native slot at idle -- alternating with the eGPU's real "x4 Gen3"). A
/// Thunderbolt-tunneled PCIe link is physically limited to 4 lanes by the Thunderbolt controller
/// itself, independent of power state, while a card in its native slot trains to its full lane
/// count (confirmed on this hardware: the internal GPU reported width 16 even while idle, only
/// its *generation* dropped for power saving) -- so the adapter with the narrowest current width
/// among the installed NVIDIA cards is reliably the eGPU. If every installed NVIDIA adapter
/// reports the same width (no eGPU installed, or a topology this heuristic can't tell apart),
/// this returns null rather than guessing which one it is.
///
/// Two separate nvidia-smi invocations are needed (one query for the static-ish gen/width, one
/// "dmon" sample for live rx/tx) -- a single dmon sample alone takes ~1.1s. Running that inline
/// on the main metrics tick (even throttled) delayed that tick's completion by over a second
/// whenever it fired, which in turn delayed OverlayWindow's "keep the HUD topmost over the game"
/// SetWindowPos call enough for the game to win the window-order race and cover the HUD.
/// Refreshing on its own free-running background loop instead means Read() always returns
/// instantly from the last cached sample, completely decoupled from the main tick's timing.
/// </summary>
public sealed class NvidiaEgpuBandwidthMonitor
{
    // GT/s per PCIe generation, after line-encoding overhead (8b/10b for Gen1/2, 128b/130b from
    // Gen3 on) -- converted to MB/s per lane. Values are well-known, not guessed: this is the
    // same arithmetic every PCIe bandwidth calculator uses.
    private static readonly Dictionary<int, double> MbpsPerLaneByGen = new()
    {
        [1] = 250.0,
        [2] = 500.0,
        [3] = 984.6,
        [4] = 1969.0,
        [5] = 3938.0,
    };

    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);

    private readonly object _lock = new();
    private EgpuBandwidthReading? _lastReading;
    private bool _loopStarted;

    public readonly record struct EgpuBandwidthReading(
        double RxMbps, double TxMbps, double CeilingMbps, int PcieGen, int PcieWidth);

    // The adapterName parameter is unused -- the eGPU is identified by link width (see class
    // remarks), not by whatever Metrix's own primary/secondary usage ranking currently calls
    // "the second GPU" -- but kept so callers don't need to special-case this provider. Always
    // returns instantly: the real nvidia-smi work happens on its own background loop (started on
    // first call), never inline on the caller's thread.
    public EgpuBandwidthReading? Read(string? adapterName = null)
    {
        lock (_lock)
        {
            if (!_loopStarted)
            {
                _loopStarted = true;
                _ = Task.Run(RunLoopAsync);
            }

            return _lastReading;
        }
    }

    private async Task RunLoopAsync()
    {
        while (true)
        {
            EgpuBandwidthReading? reading;
            try
            {
                reading = ReadNow();
            }
            catch
            {
                // Covers both "nvidia-smi.exe isn't on PATH at all" (not an NVIDIA system, or a
                // driver install that doesn't ship it) and any transient failure -- either way,
                // honest "unavailable" beats a guessed number.
                reading = null;
            }

            lock (_lock)
            {
                _lastReading = reading;
            }

            await Task.Delay(RefreshInterval).ConfigureAwait(false);
        }
    }

    private static EgpuBandwidthReading? ReadNow()
    {
        var linkLines = RunNvidiaSmi(
            "--query-gpu=index,pcie.link.gen.current,pcie.link.width.current --format=csv,noheader,nounits");

        var adapters = new List<(string Index, int Gen, int Width)>();
        foreach (var line in linkLines)
        {
            var parts = line.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length == 3 &&
                int.TryParse(parts[1], out var gen) &&
                int.TryParse(parts[2], out var width))
            {
                adapters.Add((parts[0], gen, width));
            }
        }

        if (adapters.Count < 2)
        {
            return null;
        }

        var minWidth = adapters.Min(a => a.Width);
        var narrowest = adapters.Where(a => a.Width == minWidth).ToList();
        // Every adapter reports the same width (no eGPU here, or this heuristic can't tell them
        // apart) -- an honest "can't tell" beats guessing which one is the eGPU.
        if (narrowest.Count != 1 || minWidth == adapters.Max(a => a.Width))
        {
            return null;
        }

        var match = narrowest[0];

        var dmonLines = RunNvidiaSmi("dmon -s pct -c 1");
        foreach (var line in dmonLines)
        {
            if (line.StartsWith('#'))
            {
                continue;
            }

            var cols = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            // gpu pwr gtemp mtemp mclk pclk rxpci txpci
            if (cols.Length < 8 || cols[0] != match.Index)
            {
                continue;
            }

            if (!double.TryParse(cols[6], NumberStyles.Any, CultureInfo.InvariantCulture, out var rx) ||
                !double.TryParse(cols[7], NumberStyles.Any, CultureInfo.InvariantCulture, out var tx))
            {
                continue;
            }

            var perLane = MbpsPerLaneByGen.TryGetValue(match.Gen, out var v) ? v : 0;
            var ceiling = perLane * match.Width;
            return new EgpuBandwidthReading(rx, tx, ceiling, match.Gen, match.Width);
        }

        return null;
    }

    private static List<string> RunNvidiaSmi(string arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = arguments,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            }
        };

        process.Start();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(5000);

        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }
}

using System.Diagnostics;
using System.Globalization;

namespace Metrix.App.Services.Gpu;

/// <summary>
/// Real-time PCIe throughput for a specific NVIDIA GPU, read from "nvidia-smi" -- the
/// command-line tool that ships with every NVIDIA driver install, no extra download. For a
/// Thunderbolt eGPU this *is* the real Thunderbolt bandwidth: the eGPU's only path to the CPU is
/// the PCIe tunnel Thunderbolt carries, so the card's live PCIe rx/tx throughput is exactly what's
/// flowing through the cable right now, and its currently negotiated link generation/width is the
/// cable+dock's actual, present, possibly-degraded capacity -- not a spec-sheet number. If the
/// dock or cable were only running at half speed, "pcie.link.width.current"/"...gen.current"
/// would show that directly (PCIe link training reports the real negotiated state, not a cached
/// ideal), which is exactly the "is it capped / working as it should" question this answers.
///
/// Two separate nvidia-smi invocations are needed (one query for the static-ish gen/width, one
/// "dmon" sample for live rx/tx) -- a single dmon sample takes ~1.1s on its own, so this is
/// throttled to a slow background cadence and cached in between rather than run on every 500ms
/// tick.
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

    private DateTime _lastRefresh = DateTime.MinValue;
    private EgpuBandwidthReading? _lastReading;
    private bool? _nvidiaSmiAvailable;

    public readonly record struct EgpuBandwidthReading(
        double RxMbps, double TxMbps, double CeilingMbps, int PcieGen, int PcieWidth);

    public EgpuBandwidthReading? Read(string adapterName)
    {
        if (_nvidiaSmiAvailable == false)
        {
            return null;
        }

        if (DateTime.UtcNow - _lastRefresh < RefreshInterval)
        {
            return _lastReading;
        }

        _lastRefresh = DateTime.UtcNow;
        try
        {
            var reading = ReadNow(adapterName);
            _nvidiaSmiAvailable = true;
            _lastReading = reading;
            return reading;
        }
        catch
        {
            // Covers both "nvidia-smi.exe isn't on PATH at all" (not an NVIDIA system, or a
            // driver install that doesn't ship it) and any transient failure -- either way,
            // honest "unavailable" beats a guessed number.
            _nvidiaSmiAvailable = false;
            _lastReading = null;
            return null;
        }
    }

    private static EgpuBandwidthReading? ReadNow(string adapterName)
    {
        var linkLines = RunNvidiaSmi(
            "--query-gpu=index,name,pcie.link.gen.current,pcie.link.width.current --format=csv,noheader,nounits");

        (string Index, int Gen, int Width)? matchedIndex = null;
        foreach (var line in linkLines)
        {
            var parts = line.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length != 4)
            {
                continue;
            }

            if (!adapterName.Contains(parts[1], StringComparison.OrdinalIgnoreCase) &&
                !parts[1].Contains(adapterName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (int.TryParse(parts[2], out var gen) && int.TryParse(parts[3], out var width))
            {
                matchedIndex = (parts[0], gen, width);
                break;
            }
        }

        if (matchedIndex is not { } match)
        {
            return null;
        }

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

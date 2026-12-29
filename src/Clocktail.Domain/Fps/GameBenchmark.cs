using System.Globalization;

namespace Clocktail.Domain.Fps;

/// <summary>One fixed-length, foreground interval and the clocks observed during those exact seconds.</summary>
public sealed record RenderLoad(double CoreMhz, double? XbarMhz, double? SysMhz, double PeakC, double BoardW, int Samples);
public sealed record RenderBlock(FrameStats.App Frames, double DisplayLow1, double DisplayShare, double BusyPct,
    double GpuMs, double WorstMs, int Hitches, RenderLoad Load, double AlternatingPct,
    double DisplayLow01, double WorstDisplayMs);
public sealed record GameTrace(string TrialId, int Pid, string Mode, long StartQpc, long Frequency,
    RenderBlock[] Blocks, RenderBlock Total);
public sealed record GameChanges(bool Core, bool Xbar, bool Sys);
public sealed record GameDecision(string Verdict, string Reason, double AvgGainPct, double Low1GainPct,
    double P99ChangePct, double DisplayGainPct, double[] BlockGainsPct, bool Speed = false, bool Pacing = false)
{
    public const string Win = "faster", Tie = "no measurable gain", Loss = "regression", Unknown = "incomparable";
    public const string Pending = "repeat required";
}

/// <summary>Only PresentMon's interval between Present calls belongs to this metric. Require intact
/// time spans on one process and one swap chain. Include stalls and inspect display delivery separately.
/// QPC makes a late ETW flush harmless. CSV arrival time is never a frame timestamp.</summary>
public static class GameBenchmark
{
    public const int CaptureSeconds = 180, WarmupSeconds = 5, BlockSeconds = 12, BlocksPerPass = 3;
    public const int PassSeconds = BlocksPerPass * BlockSeconds, BlockCount = 2 * BlocksPerPass;
    public const int PlaySeconds = BlockSeconds * BlockCount;
    private const double MinBusy = 65;
    private sealed record Row(double At, double Ms, double? Shown, double? Busy, string Chain, string Mode, bool Generated);

    private static double? Number(string value) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture,
        out double v) && double.IsFinite(v) && v >= 0 ? v : null;

    /// <summary>The optional millisecond clock is for offline replay of older captures only. A live
    /// caller supplies system QPC ticks from the same boot and never guesses a CSV time origin.</summary>
    public static GameTrace Read(IEnumerable<string> csv, string trialId, string process, int pid, long startQpc,
        long frequency, IReadOnlyList<RenderLoad> loads, bool historicalMs = false)
    {
        int count = historicalMs ? BlocksPerPass : BlockCount;
        if (loads.Count != count || pid <= 0 || frequency <= 0 || startQpc < 0 || historicalMs && frequency != 1000 ||
            string.IsNullOrWhiteSpace(trialId) || string.IsNullOrWhiteSpace(process))
            throw new InvalidDataException("invalid frame measurement identity or clock");
        using var input = csv.GetEnumerator();
        if (!input.MoveNext()) throw new InvalidDataException("PresentMon returned no frame data");
        var names = input.Current.TrimStart('\uFEFF').Split(',');
        int Column(string name)
        {
            int i = Array.IndexOf(names, name);
            if (i < 0 || Array.LastIndexOf(names, name) != i)
                throw new InvalidDataException($"missing or duplicate PresentMon column {name}");
            return i;
        }
        int app = Column("Application"), id = Column("ProcessID"), swap = Column("SwapChainAddress"),
            clock = Column(historicalMs ? "TimeInMs" : "TimeInQPC"), gap = Column("MsBetweenPresents"),
            shown = Column("MsBetweenDisplayChange"), gpu = Column("MsGPUBusy"), runtime = Column("PresentRuntime"),
            mode = Column("PresentMode"), sync = Column("SyncInterval"), tear = Column("AllowsTearing"),
            frameType = historicalMs ? Array.IndexOf(names, "FrameType") : Column("FrameType");
        string exe = process.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? process : process + ".exe";
        var rows = new List<Row>();
        while (input.MoveNext())
        {
            var l = input.Current;
            if (l.Length > 16_384) throw new InvalidDataException("oversized PresentMon row");
            var a = l.Split(',');
            if (a.Length < names.Length || !a[app].Equals(exe, StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(a[id], NumberStyles.None, CultureInfo.InvariantCulture, out int rowPid) || rowPid != pid) continue;
            double time;
            if (historicalMs)
            {
                if (Number(a[clock]) is not { } ms) continue;
                time = (ms - startQpc) / 1000;
            }
            else
            {
                if (!long.TryParse(a[clock], NumberStyles.None, CultureInfo.InvariantCulture, out long qpc)) continue;
                time = (qpc - startQpc) / (double)frequency;
            }
            if (time < 0 || time >= count * BlockSeconds) continue;
            if (Number(a[gap]) is not { } interval || interval <= 0 || string.IsNullOrWhiteSpace(a[swap]))
                throw new InvalidDataException("a frame has no valid interval or swap chain");
            if (rows.Count >= 150_000) throw new InvalidDataException("excess frame data in the comparison interval");
            bool generated = frameType >= 0 && a[frameType] is not ("Application" or "NotSet" or "NA" or "");
            rows.Add(new(time, interval, Number(a[shown]), Number(a[gpu]), a[swap],
                string.Join("/", a[runtime], a[mode], a[sync], a[tear]), generated));
        }
        var chain = rows.GroupBy(r => r.Chain).MaxBy(g => g.Count())?.ToArray();
        if (chain == null || chain.Length < 600 || chain.Length < rows.Count * 0.95)
            throw new InvalidDataException("insufficient frames for the selected PID or competing swap chains");
        if (chain.Any(p => p.Generated))
            throw new InvalidDataException("generated or repeated frame types present. Compare with frame generation disabled");
        if (chain.Any(p => p.Mode != chain[0].Mode))
            throw new InvalidDataException("presentation mode changed during the measurement");
        for (int i = 1; i < chain.Length; i++)
        {
            double gapMs = (chain[i].At - chain[i - 1].At) * 1000;
            if (gapMs <= 0 || Math.Abs(gapMs - chain[i].Ms) > Math.Max(0.2, gapMs * 0.01))
                throw new InvalidDataException("frame timestamps and presentation intervals disagree or frames are missing");
        }
        var blocks = new RenderBlock[count];
        for (int i = 0; i < count; i++)
        {
            var part = chain.Where(p => p.At >= i * BlockSeconds && p.At < (i + 1) * BlockSeconds).ToArray();
            if (part.Length < 120 || part[0].At - i * BlockSeconds > 0.25 ||
                (i + 1) * BlockSeconds - part[^1].At > 0.25 || Math.Abs(part.Sum(p => p.Ms) - BlockSeconds * 1000) > 250)
                throw new InvalidDataException("an incomplete foreground frame interval cannot be compared");
            blocks[i] = Summarize(part, loads[i]);
        }
        var overall = new RenderLoad(loads.Average(l => l.CoreMhz), loads.Average(l => l.XbarMhz),
            loads.Average(l => l.SysMhz), loads.Max(l => l.PeakC), loads.Average(l => l.BoardW), loads.Sum(l => l.Samples));
        return new(trialId, pid, chain[0].Mode, startQpc, frequency, blocks, Summarize(chain, overall));

        RenderBlock Summarize(Row[] frames, RenderLoad load)
        {
            if (load.Samples < BlockSeconds * 2 || !double.IsFinite(load.CoreMhz) || load.CoreMhz <= 0 ||
                load.BoardW <= 0 || !double.IsFinite(load.BoardW) || !double.IsFinite(load.PeakC) || load.PeakC <= 0)
                throw new InvalidDataException("missing clock, power or temperature during a frame interval");
            var presents = new Frames.Series(exe);
            var displayed = new Frames.Series(exe);
            var gpuTimes = new List<double>();
            foreach (var f in frames)
            {
                presents.Ms.Add(f.Ms);
                presents.MsSum += f.Ms;
                if (f.Shown is > 0 and var d)
                {
                    displayed.Ms.Add(d);
                    displayed.MsSum += d;
                    presents.Shown++;
                    presents.ShownSum += d;
                }
                if (f.Busy is > 0 and var t) gpuTimes.Add(t);
            }
            if (displayed.Ms.Count < frames.Length * 0.65 || gpuTimes.Count < frames.Length * 0.95 ||
                Math.Abs(displayed.MsSum / presents.MsSum - 1) > 0.04)
                throw new InvalidDataException("insufficient GPU time or display delivery for this presentation path");
            // A frame-type provider is optional. Some paths submit a very short frame
            // then a very long one, over and over, even with a steady display rate.
            // Count transitions before the percentile helper sorts its input.
            double mean = presents.MsSum / frames.Length;
            int alternating = 0;
            for (int i = 1; i < frames.Length; i++)
            {
                double a = frames[i - 1].Ms, b = frames[i].Ms;
                if (Math.Min(a, b) < mean * 0.3 && Math.Max(a, b) > mean * 1.6) alternating++;
            }
            var stats = FrameStats.Summarize(exe, [presents], 0);
            var display = FrameStats.Summarize(exe, [displayed], 0);
            double hitch = Math.Max(33.33, 2.5 * stats.P50Ms);
            return new(stats, display.Low1Fps, (double)displayed.Ms.Count / frames.Length,
                100 * gpuTimes.Sum() / presents.MsSum, gpuTimes.Average(), presents.Ms[^1],
                presents.Ms.Count(ms => ms >= hitch), load, 100.0 * alternating / (frames.Length - 1),
                display.Low01Fps, displayed.Ms[^1]);
        }
    }

    public static string? BaselineIssue(GameTrace trace) =>
        trace.Blocks.Any(b => b.AlternatingPct >= 25)
            ? "repeating short/long Present intervals obscure frame pacing. Disable frame generation and check the capture path"
            : trace.Blocks.Any(b => b.BusyPct < MinBusy || b.BusyPct > 125)
            ? "the reference lacks a sustained GPU workload for this process. Check the frame cap, scene and CPU limit"
            : null;

    /// <summary>Screen A1/B1, then restore and measure the original settings A2 before running B2.
    /// Only B2 is eligible for the stable mark. Each B must clear both A runs on the same metric.
    /// Reuse of a trace, a moving baseline or an incomplete crossover cannot establish a win.</summary>
    public static GameDecision CrossCheck(GameTrace a, GameTrace b, GameChanges changed,
        GameTrace? repeatReference = null, GameTrace? repeatCandidate = null)
    {
        var first = Compare(a, b, changed);
        GameDecision Stop(string reason, string verdict = GameDecision.Unknown) =>
            first with { Verdict = verdict, Reason = reason, Speed = false, Pacing = false };
        var runs = new[] { a, b, repeatReference, repeatCandidate }.OfType<GameTrace>().ToArray();
        if (repeatReference == null && repeatCandidate != null || a.Frequency <= 0 ||
            runs.Any(t => t.Frequency != a.Frequency || t.StartQpc < 0 || string.IsNullOrWhiteSpace(t.TrialId)) ||
            runs.DistinctBy(t => t.TrialId).Count() != runs.Length ||
            runs.Zip(runs.Skip(1)).Any(p => (p.Second.StartQpc - p.First.StartQpc) / (double)a.Frequency < PlaySeconds))
            return Stop("comparison requires distinct, ordered, non-overlapping game trials on the same clock");
        if (first.Verdict != GameDecision.Win) return first;
        if (repeatReference == null) return Stop("repeat the starting settings before confirming the candidate", GameDecision.Pending);

        var control = Compare(repeatReference, b, changed);
        if (control.Verdict != GameDecision.Win)
            return control with { Reason = "candidate did not beat the repeated reference. " + control.Reason };
        static double Drift(double x, double y) => 100 * Math.Abs(x - y) / Math.Min(x, y);
        static bool Drifting(GameTrace left, GameTrace right)
        {
            var x = left.Total.Frames;
            var y = right.Total.Frames;
            return Drift(x.AvgFps, y.AvgFps) > 1 || Drift(x.DisplayedFps!.Value, y.DisplayedFps!.Value) > 1 ||
                Drift(x.Low1Fps, y.Low1Fps) > 5 || Drift(x.P99Ms, y.P99Ms) > 5 ||
                left.Blocks.Zip(right.Blocks).Any(p => Drift(p.First.Frames.AvgFps, p.Second.Frames.AvgFps) > 3);
        }
        if (Drifting(a, repeatReference))
            return Stop("the starting settings drifted between reference runs. Warm up and replay the same scene");
        if (!(first.Speed && control.Speed || first.Pacing && control.Pacing))
            return Stop("the same improvement did not survive the repeated reference", GameDecision.Tie);
        if (repeatCandidate == null) return Stop("repeat the candidate and complete the loaded stability window", GameDecision.Pending);

        GameDecision[] pairs = [first, control, Compare(a, repeatCandidate, changed), Compare(repeatReference, repeatCandidate, changed)];
        if (pairs.FirstOrDefault(p => p.Verdict != GameDecision.Win) is { } failed)
            return failed with { Reason = "candidate did not repeat. " + failed.Reason };
        bool speed = pairs.All(p => p.Speed), pacing = pairs.All(p => p.Pacing);
        if (!speed && !pacing) return Stop("no single improvement repeated against both references", GameDecision.Tie);
        if (Drifting(b, repeatCandidate))
            return Stop("the candidate drifted between runs. Repeat the same scene");

        // A short burst can inflate both halves even when the full passes happen to agree.
        // Match the same scene segments. Treat each position as one observation, not four
        // independent pairs or thousands of independent frames. This is a noise allowance,
        // not a confidence interval: successive game segments can be correlated.
        double ConservativeGain(Func<RenderBlock, double> value, bool decrease = false)
        {
            double[] gains = new double[BlockCount];
            for (int i = 0; i < BlockCount; i++)
            {
                double baseline = value(a.Blocks[i]) + value(repeatReference.Blocks[i]);
                double candidate = value(b.Blocks[i]) + value(repeatCandidate.Blocks[i]);
                gains[i] = (decrease ? -100 : 100) * (candidate / baseline - 1);
            }
            double mean = gains.Average();
            double spread = Math.Sqrt(gains.Sum(g => (g - mean) * (g - mean)) / (BlockCount - 1));
            return mean - 2 * spread / Math.Sqrt(BlockCount);
        }
        speed = speed && ConservativeGain(s => s.Frames.AvgFps) >= 1 &&
            ConservativeGain(s => s.Frames.DisplayedFps!.Value) >= 0.5;
        pacing = pacing && ConservativeGain(s => s.Frames.Low1Fps) >= 3 &&
            ConservativeGain(s => s.Frames.P99Ms, decrease: true) >= 2;
        if (!speed && !pacing) return Stop("the measured gain is too close to scene variation", GameDecision.Tie);
        // Report the least favourable result for each metric, never the best pair or a pooled average.
        return new(GameDecision.Win, speed ? "both candidates delivered higher FPS against both references"
                : "both candidates delivered better frame pacing against both references",
            pairs.Min(p => p.AvgGainPct), pairs.Min(p => p.Low1GainPct), pairs.Max(p => p.P99ChangePct),
            pairs.Min(p => p.DisplayGainPct), [.. Enumerable.Range(0, BlockCount).Select(i => pairs.Min(p => p.BlockGainsPct[i]))],
            speed, pacing);
    }

    /// <summary>Single-pair screen only. These are repeatability and usefulness thresholds, not confidence intervals. Similar
    /// GPU work per frame is a screen for incompatible scenes. It cannot identify game content.</summary>
    public static GameDecision Compare(GameTrace a, GameTrace b, GameChanges? changed = null)
    {
        static double Pct(double x, double y) => 100 * (y / x - 1);
        static double R(double x) => Math.Round(x, 2);
        var x = a.Total;
        var y = b.Total;
        double avg = Pct(x.Frames.AvgFps, y.Frames.AvgFps), low = Pct(x.Frames.Low1Fps, y.Frames.Low1Fps),
            tail = Pct(x.Frames.P99Ms, y.Frames.P99Ms), shown = Pct(x.Frames.DisplayedFps!.Value, y.Frames.DisplayedFps!.Value);
        var pairs = a.Blocks.Zip(b.Blocks).ToArray();
        var gains = pairs.Select(p => Pct(p.First.Frames.AvgFps, p.Second.Frames.AvgFps)).ToArray();
        GameDecision Result(string v, string why) => new(v, why, R(avg), R(low), R(tail), R(shown), [.. gains.Select(R)]);
        if ((BaselineIssue(a) ?? BaselineIssue(b)) is { } reason)
            return Result(GameDecision.Unknown, reason);
        if (a.TrialId == b.TrialId || a.Mode != b.Mode || a.Blocks.Length != BlockCount || b.Blocks.Length != BlockCount ||
            !a.Total.Frames.Name.Equals(b.Total.Frames.Name, StringComparison.OrdinalIgnoreCase))
            return Result(GameDecision.Unknown, "trial, game, presentation settings or GPU work are not comparable");
        if (pairs.Any(p => Math.Abs(Pct(p.First.GpuMs * p.First.Load.CoreMhz, p.Second.GpuMs * p.Second.Load.CoreMhz)) > 8 ||
                Math.Abs(p.First.BusyPct - p.Second.BusyPct) > 10) ||
            Math.Abs(Pct(x.GpuMs * x.Load.CoreMhz, y.GpuMs * y.Load.CoreMhz)) > 5 ||
            Math.Abs(x.Load.PeakC - y.Load.PeakC) > 6)
            return Result(GameDecision.Unknown, "work per frame, GPU activity or temperature changed too much. Repeat the same scene");
        if (avg < -0.5 || low < -2 || tail > 2 || shown < -1 || y.DisplayLow1 < x.DisplayLow1 * 0.97 ||
            y.Frames.Low01Fps < x.Frames.Low01Fps * 0.90 || y.DisplayLow01 < x.DisplayLow01 * 0.90 ||
            y.DisplayShare < x.DisplayShare - 0.02 || y.Hitches > x.Hitches + 1 ||
            y.WorstMs > Math.Max(50, x.WorstMs * 1.5) || y.WorstDisplayMs > Math.Max(50, x.WorstDisplayMs * 1.5) ||
            gains.Min() < -2 ||
            pairs.Any(p => p.Second.Frames.Low1Fps < p.First.Frames.Low1Fps * 0.90 ||
                p.Second.Frames.P99Ms > p.First.Frames.P99Ms * 1.08))
            return Result(GameDecision.Loss, "slower frame delivery, worse lows, higher P99 frame time or new stalls");
        // The two halves are fixed before the game starts. Never pick the fastest of
        // several windows. A useful average has to survive the second half separately.
        var halves = pairs.Chunk(BlocksPerPass).ToArray();
        var series = gains.Chunk(BlocksPerPass).ToArray();
        if (gains.Max() - gains.Min() > 5 || Math.Abs(series[0].Average() - series[1].Average()) > 2.5)
            return Result(GameDecision.Unknown, "the size of the gain changed too much across the game intervals");
        bool speed = avg >= 1 && shown >= 0.5 && gains.Min() >= -0.5 &&
            series.All(half => half.Average() >= 1 && half.Count(g => g >= 1) >= 2) &&
            halves.All(half => half.Average(p => Pct(p.First.Frames.DisplayedFps!.Value, p.Second.Frames.DisplayedFps!.Value)) >= 0.5);
        bool pacing = low >= 3 && tail <= -2 && y.DisplayLow1 > x.DisplayLow1 * 1.01 &&
            halves.All(half => half.Count(p => p.Second.Frames.Low1Fps >= p.First.Frames.Low1Fps * 1.02 &&
                p.Second.Frames.P99Ms <= p.First.Frames.P99Ms * 0.99 && p.Second.DisplayLow1 > p.First.DisplayLow1) >= 2);
        if (!speed && !pacing) return Result(GameDecision.Tie, "no repeatable increase in delivered frame rate or smoothness");
        changed ??= new(true, false, false);
        double Advance(Func<RenderLoad, double?> clock)
        {
            return halves.Min(half => half.Select(p => (Before: clock(p.First.Load), After: clock(p.Second.Load)))
                .Where(c => c.Before > 0 && c.After - c.Before >= 7)
                .Select(c => Pct(c.Before!.Value, c.After!.Value)).OrderDescending().Skip(1).FirstOrDefault());
        }
        double core = changed.Core ? Advance(l => l.CoreMhz) : 0;
        double xbar = changed.Xbar ? Advance(l => l.XbarMhz) : 0;
        double sys = changed.Sys ? Advance(l => l.SysMhz) : 0;
        if (changed.Xbar && xbar == 0 || changed.Sys && sys == 0)
            return Result(GameDecision.Tie, "a requested domain increase did not repeat at the game's actual clocks");
        double movement = Math.Max(core, Math.Max(xbar, sys));
        if (movement == 0 || avg > movement + 2)
            return Result(GameDecision.Unknown, "actual game clocks do not support the measured gain");
        return Result(GameDecision.Win, speed ? "higher frame rate with sustained delivery" : "better frame pacing without a throughput loss")
            with { Speed = speed, Pacing = pacing };
    }
}

using Clocktail.Domain.Lab;

namespace Clocktail.Lab;

/// <summary>One steady interval of the rotating multi-pipe load. Retain both the raw peak and the
/// highest clock seen on two consecutive NVML polls. Neither is a voltage measurement.</summary>
public sealed record SweepLevel(double Breadth, double Seconds, int Chunks, double Fill,
    double? Mhz, double? PeakMhz, double? RepeatedMhz, double? EffMhz, double? Watts, bool Valid);

public static class VfSweep
{
    public const int Steps = 8;

    // Only ask the separate fast-switching test to reproduce a jump seen at both
    // ends of the sweep. A single high poll or a flat curve does not qualify.
    public static bool NeedsLeap(IReadOnlyList<SweepLevel> levels) =>
        Judge(levels).Held == true && new[] { 0, Steps - 2 }.All(i =>
            levels[i].Breadth == 1 && levels[i + 1].Breadth == SoloRules.MinBreadth &&
            LeapRules.Leapt(levels[i].Mhz, levels[i + 1].RepeatedMhz) &&
            levels[i + 1].EffMhz >= levels[i + 1].RepeatedMhz * SoloRules.EffHeldRatio);

    // Start and end with the same heavy -> light pair. In between, bisect the largest observed
    // clock gap (then power gap). On a flat curve use the widest remaining interval. Each new
    // share is distinct and there is no reliance on a watts-to-voltage transfer function.
    public static double Next(IReadOnlyList<SweepLevel> levels)
    {
        if (levels.Count is 0 or Steps - 2) return 1;
        if (levels.Count is 1 or Steps - 1) return SoloRules.MinBreadth;
        var a = levels.OrderBy(x => x.Breadth).ToArray();
        return a.Zip(a.Skip(1)).Where(p => p.Second.Breadth - p.First.Breadth >= 0.0999)
            .OrderByDescending(p => p.First.Valid && p.Second.Valid ? Math.Abs(p.Second.Mhz!.Value - p.First.Mhz!.Value) : 0)
            .ThenByDescending(p => p.First.Valid && p.Second.Valid ? Math.Abs(p.Second.Watts!.Value - p.First.Watts!.Value) : 0)
            .ThenByDescending(p => Math.Round(p.Second.Breadth - p.First.Breadth, 2))
            .Select(p => Math.Round((p.First.Breadth + p.Second.Breadth) * 10, MidpointRounding.AwayFromZero) / 20)
            .First();
    }

    public static (bool? Held, string? Why) Judge(IReadOnlyList<SweepLevel> levels)
    {
        if (levels.Count != Steps || levels.Any(l => !l.Valid || l.Seconds < 2))
            return (null, "missing or too short a step, insufficient SM work or incomplete clock/power data");
        foreach (int i in new[] { 0, Steps - 2 })
            if (levels[i + 1].Watts > levels[i].Watts * 0.90)
                return (false, "the repeated full-to-light load did not reduce observed board power by at least 10%");
        return (true, null);
    }

    public static double? Repeated(IReadOnlyList<LabSample> polls)
    {
        double? best = null;
        for (int i = 1; i < polls.Count; i++)
        {
            var (a, b) = (polls[i - 1], polls[i]);
            if (a.SmMhz is > 0 && b.SmMhz is > 0 && b.T - a.T is > 0 and <= 0.3)
                best = Math.Max(best ?? 0, Math.Min(a.SmMhz.Value, b.SmMhz.Value));
        }
        return best;
    }
}

public sealed partial class LabRunner
{
    private SweepLevel PlayLevel(Soloist solo, PhaseResult pr, int index, double breadth,
        double duration, CancellationToken ct)
    {
        double start = _now();
        var utc = DateTimeOffset.UtcNow;
        int from = SampleCount(), chunks = 0, full = 0;
        var eff = new List<double?>();
        while (solo.Alive && !ct.IsCancellationRequested && _now() - start < duration)
        {
            var j = solo.Play(breadth).Judgement;
            if (j == null) break;
            chunks++;
            if (j is { ActiveBlocks: > 0, Fill: >= 0.999999999, EffMhz: > 0 })
            {
                full++;
                eff.Add(j.EffMhz);
            }
        }
        double elapsed = _now() - start;
        var ended = DateTimeOffset.UtcNow;
        List<LabSample> polls;
        lock (_lock) polls = _samples.Skip(from).Where(x => x.Phase == index).ToList();
        var steady = polls.Skip(polls.Count / (pr.Kind == LabPhase.Leap ? 2 : 4)).ToList();
        double? mhz = P50(steady.Select(s => (double?)s.SmMhz)), watts = P50(steady.Select(s => s.BoardW));
        double? effective = P50(eff);
        double fill = chunks == 0 ? 0 : (double)full / chunks;
        bool valid = solo.Alive && !ct.IsCancellationRequested && chunks >= 3 && fill >= SoloRules.FillHeld &&
            steady.Count(s => s.SmMhz > 0 && s.BoardW > 0) >= 3 && mhz > 0 && watts > 0 &&
            effective >= mhz * SoloRules.EffHeldRatio;
        // A level starts with a load change. Keep that part for error detection but do not
        // count its polls toward a sustained V/F dwell.
        var settled = utc.AddSeconds(0.5);
        if (valid && settled < ended) (pr.VfWindows ??= []).Add(new VfWindow(settled, ended));
        var level = new SweepLevel(breadth, Math.Round(elapsed, 3), chunks, Math.Round(fill, 4),
            mhz, polls.Max(s => (double?)s.SmMhz), VfSweep.Repeated(polls), effective, watts, valid);
        if (pr.Kind == LabPhase.Sweep) (pr.Levels ??= []).Add(level);
        return level;
    }

    private PhaseResult RunSweep(int index, double seconds, CancellationToken ct, PhaseResult pr, double t0)
    {
        if (engine.SoloUnavailable is { } why) { pr.HeldWhy = why; return FinishSolo(index, pr, t0, true, ct); }
        var solo = new Soloist(engine, pr, cfg.Seed ^ ((uint)index * 0x9E3779B9u));
        solo.Calibrate(ct);
        pr.Levels = [];
        while (pr.Levels.Count < VfSweep.Steps && solo.Alive && !ct.IsCancellationRequested)
        {
            double left = seconds - (_now() - t0);
            if (left <= 0) break;
            var step = PlayLevel(solo, pr, index, VfSweep.Next(pr.Levels), left / (VfSweep.Steps - pr.Levels.Count), ct);
            log?.Invoke(Inv($"sweep {step.Breadth:P0}: {step.Mhz} MHz, {step.Watts} W, fill {step.Fill:P0}"));
        }
        if (solo.Alive) (pr.Held, pr.HeldWhy) = VfSweep.Judge(pr.Levels);
        pr.EffMhz = P50(pr.Levels.Select(l => l.EffMhz));
        pr.Fill = pr.Levels.Select(l => (double?)l.Fill).Min();
        solo.Report();
        return FinishSolo(index, pr, t0, solo.Alive, ct);
    }
}

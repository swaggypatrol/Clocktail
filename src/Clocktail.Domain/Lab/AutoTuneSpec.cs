using Clocktail.Domain.Profiles;
using Clocktail.Domain.Vf;

namespace Clocktail.Domain.Lab;

/// <summary>Trial scope approved by the person. The live limits and trial identity are re-read by the job.</summary>
public sealed record AutoTuneOptions(string? GameProcess = null, int GameMinutes = 20, int MaxCrashes = 3,
    int MaxGainMhz = 150, int DomainGainMhz = 120, int StepKhz = VfTuning.Half, int MaxTempC = 85,
    bool? CompareGame = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CompareFrames => GameProcess != null && (CompareGame ?? (MaxGainMhz > 0 || DomainGainMhz > 0));

    public void Validate()
    {
        if (StepKhz is not (VfTuning.Half or VfTuning.Whole)) throw new ArgumentException("stepMhz must be 7.5 or 15");
        if (MaxGainMhz is < 0 or > 1000) throw new ArgumentException("maxGainMhz must be 0..1000");
        if (DomainGainMhz is < 0 or > 1000) throw new ArgumentException("domainGainMhz must be 0..1000");
        if (MaxCrashes is < 1 or > 20) throw new ArgumentException("maxCrashes must be 1..20");
        if (GameMinutes is < 1 or > 240) throw new ArgumentException("gameMinutes must be 1..240");
        if (MaxTempC is < 40 or > 100) throw new ArgumentException("maxTempC must be 40..100 for C01 confirmation");
        if (CompareGame == true && (GameProcess == null || MaxGainMhz == 0 && DomainGainMhz == 0))
            throw new ArgumentException("compareGame needs a gameProcess and at least one search enabled");
        if (GameProcess != null && (string.IsNullOrWhiteSpace(GameProcess) || GameProcess.Length > 200 ||
            GameProcess.Any(c => char.IsControl(c) || "/\\:*?\"<>|".Contains(c)) || GameProcess is "." or ".."))
            throw new ArgumentException("gameProcess is an executable name without a path");
    }
}

public sealed record AutoTuneSpec(TuningCard Card, string Pci, AutoTuneOptions Options, DateTimeOffset Session,
    string Binding, IReadOnlyList<TuningFault> Faults)
{
    // Determined at approval. Installing a game later never expands an existing job.
    public bool RunQuake { get; init; }

    // An older MCP did not request frame capture. Never infer consent from a missing
    // CompareGame on its job file when a newer lab reads the file.
    [System.Text.Json.Serialization.JsonRequired]
    public int Protocol { get; init; } = TuningCard.Protocol;

    public void Validate()
    {
        if (Protocol != TuningCard.Protocol) throw new ArgumentException("the MCP and lab tuning protocols differ");
        Card.Validate();
        Options.Validate();
        if (string.IsNullOrWhiteSpace(Card.Id) || string.IsNullOrWhiteSpace(Pci) || string.IsNullOrWhiteSpace(Binding)
            || Session == default) throw new ArgumentException("the job needs a GPU and an approved session");
    }
}

/// <summary>Bound the search by the effective curve at the failed point. An old event cannot subtract
/// another step after the curve is already below it.</summary>
public sealed class CurveSearch(TuningCard start, IReadOnlyList<TuningFault> faults, AutoTuneOptions options)
{
    private sealed record Edge(TuningFault Fault, int[]? Offsets);
    private readonly Edge[] _edges = [.. faults.Where(f => f.Applies && f.OffsetKhz >= start.Limits.LowestKhz &&
        f.OffsetKhz <= start.Limits.HighestKhz && f.Point >= 0 && f.Point < start.Points.Count &&
        TuningHistory.Point(start, f.Uv)?.Index == f.Point)
        .DistinctBy(f => (f.Point, f.Uv, f.OffsetKhz, f.Curve)).Select(f => new Edge(f, HistoryOffsets(f, start)))];
    public int FirstPoint { get; private set; } = VfTuning.First(start);
    public int DeltaKhz { get; private set; }
    public bool Repairing { get; private set; }

    private static int[]? HistoryOffsets(TuningFault fault, TuningCard card)
    {
        if (fault.Curve == null) return null;
        int[] offsets;
        try { offsets = VfOffsets.Decode(fault.Curve); } catch (FormatException) { return null; }
        return offsets.Length == card.Points.Count && offsets[fault.Point] == fault.OffsetKhz &&
            offsets.All(x => x >= card.Limits.LowestKhz && x <= card.Limits.HighestKhz) ? offsets : null;
    }

    private IEnumerable<(TuningFault Fault, long Excess)> Reached(TuningCard card)
    {
        if (_edges.Length == 0) yield break;
        // Project both curves at today's bases. A left neighbour can hold a point on the failed
        // plateau even after its own offset was lowered. A point-only record supplies a lower bound.
        int[] bases = [.. card.Points.Select(p => checked((int)p.BaseKhz))];
        var clocks = VfEffectiveCurve.Predict(bases, card.Curve.Offsets());
        foreach (var (fault, offsets) in _edges)
        {
            int i = fault.Point;
            long failed = offsets != null ? VfEffectiveCurve.Predict(bases, offsets)[i]
                : VfShapes.Landing(card.Points[i].BaseKhz, fault.OffsetKhz!.Value);
            if (clocks[i] >= failed) yield return (fault, clocks[i] - failed);
        }
    }

    public TuningFault? Blocked(TuningCard card) => Reached(card).OrderByDescending(e => e.Excess)
        .Select(e => e.Fault).FirstOrDefault();

    public IEnumerable<TuningFault> FailedEdges => Reached(start).OrderByDescending(e => e.Excess)
        .Select(e => e.Fault).DistinctBy(f => (f.Point, f.Uv));
    public IEnumerable<int> FailedPoints => FailedEdges.Select(f => f.Point).Distinct();

    public void IncludeLoadedPoint(int point) => FirstPoint = Math.Min(FirstPoint, VfTuning.First(start, point));

    public CurveStep? Initial()
    {
        if (Blocked(start) == null) return null;
        // Walk already recorded failures in memory. Never write a known failed setting just to rediscover it.
        var card = start;
        foreach (int point in FailedPoints) IncludeLoadedPoint(point);
        while (Blocked(card) != null)
        {
            var step = BackOff(card);
            if (step.Curve == card.Encoded) throw new InvalidOperationException("the recorded V/F boundary cannot be cleared");
            card = WithOffsets(card, step.Curve);
        }
        return new(card.Encoded, DeltaKhz, FirstPoint);
    }

    public CurveStep? Raise(TuningCard current) => Raise(current, FirstPoint, null, 2 * VfTuning.Whole);

    // A shared ceiling can strand useful headroom on the other side of the curve. Only try the two
    // measured regions when the heavy and light loads consistently reach distinct operating points.
    public CurveStep? Probe(TuningCard current, int burn, int solo, bool heavy)
    {
        if (burn < FirstPoint || solo < burn + 2 || solo >= current.Points.Count) return null;
        int split = (burn + solo) / 2;
        return heavy ? Raise(current, FirstPoint, split, VfTuning.Whole)
            : Raise(current, split + 1, null, VfTuning.Whole);
    }

    private CurveStep? Raise(TuningCard current, int first, int? last, int largest)
    {
        if (Repairing) return null;
        int allowance = options.MaxGainMhz * 1000 - DeltaKhz;
        foreach (int delta in new[] { 2 * VfTuning.Whole, VfTuning.Whole, VfTuning.Half })
        {
            if (delta > allowance || delta > largest || delta < options.StepKhz) continue;
            var candidate = VfTuning.Translate(current, first, delta, last);
            if (candidate != null && Blocked(WithOffsets(current, candidate.Curve)) == null) return candidate;
        }
        return null;
    }

    public void Accepted(CurveStep step) => DeltaKhz += step.DeltaKhz;
    public void ReturnTo(int deltaKhz) => DeltaKhz = deltaKhz;

    public CurveStep BackOff(TuningCard current, int? point = null)
    {
        if (point is { } p) IncludeLoadedPoint(p);
        Repairing = true;
        var step = VfTuning.Lower(current, FirstPoint, options.StepKhz)
            ?? throw new InvalidOperationException("no shape-preserving step fits this card's V/F limits");
        DeltaKhz += step.DeltaKhz;
        return step;
    }

    public static TuningCard WithOffsets(TuningCard card, string curve)
    {
        int[] offsets = VfOffsets.Decode(curve);
        if (offsets.Length != card.Points.Count) throw new InvalidDataException("curve point count changed");
        return card with { Points = [.. card.Points.Select(p => p with { OffsetKhz = offsets[p.Index] })] };
    }
}

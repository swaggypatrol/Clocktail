using Clocktail.Domain.Profiles;
using Clocktail.Domain.Vf;

namespace Clocktail.Domain.Lab;

/// <summary>Half-open UTC windows within one phase. Never join two different loads, even if their
/// boundary is shorter than one poll. Times bound host-observed work, not individual instructions.</summary>
public sealed record VfWindow(DateTimeOffset From, DateTimeOffset To);

public readonly record struct VfPoll(DateTimeOffset At, int ReadMs, uint? Uv, uint? Mhz,
    double? Watts, double? TempC, uint? Util, uint? EffectiveKhz = null)
{
    // Flight timestamps the start of a read. The MCP timestamps its end. Use end times for both.
    public static VfPoll From(FlightSample s) => new(s.At.AddMilliseconds(s.ReadMs), s.ReadMs,
        s.MeasuredUv, s.ClockMhz, s.Watts, s.TempC, s.UtilPercent, s.EffectiveKhz);

    public bool MatchesReadback => Mhz is > 0 && EffectiveKhz is > 0 && Math.Abs(Mhz.Value * 1000L - EffectiveKhz.Value) < 1000;

    // NVML clock and rail are separate reads. A slow/stale pair must break a streak, just like idle.
    public bool Loaded => ReadMs is >= 0 and <= 125 && Uv > 0 && Mhz > 0 && TempC > 0 &&
        Watts > 0 && (Util >= 60 || Util >= 25 && Watts >= 150);
}

/// <summary>A single actually sampled pair. Seconds count only adjacent matching polls, without
/// extrapolating beyond the first/last observation or filling gaps between visits.</summary>
public sealed record VfStreak(uint Uv, uint Mhz, int Samples, double Seconds, double LongestSeconds,
    double EffectiveSeconds = 0, double LongestEffectiveSeconds = 0)
{
    public bool Matches(VfPoint p) => Uv == p.VoltageUv && Math.Abs(Mhz * 1000L - p.EffectiveKhz) < 1000;
    public bool Sustained(double seconds = VfEvidence.TargetSeconds) => LongestSeconds >= seconds;
}

/// <summary>Point indices are compared on their exact voltage axis. A sustained pair under a power
/// limit can be slower than the point's effective clock. Keep these two claims separate.</summary>
public sealed record VfBand(int[] Sustained, int[] Effective, int[] Uncovered, uint[] UnmappedUv, string? Missing)
{
    public static VfBand Assess(IReadOnlyList<VfPoint> points, IEnumerable<(string Phase, VfStreak[] Dwell)> phases,
        double seconds)
    {
        // Legacy tables may contain duplicate voltages. Do not guess which index was active.
        var byUv = points.GroupBy(p => p.VoltageUv).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
        var seen = new SortedSet<int>();
        var matched = new SortedSet<int>();
        var unmapped = new SortedSet<uint>();
        var burn = new HashSet<uint>();
        var fitted = new HashSet<uint>();
        bool hasSweep = false;
        List<string> absent = [];
        foreach (var (phase, dwell) in phases)
        {
            hasSweep |= phase == "sweep";
            bool observed = false;
            foreach (var d in dwell)
            {
                if (!d.Sustained(seconds)) continue;
                bool inRange = points.Count > 0 && d.Uv >= points[0].VoltageUv && d.Uv <= points[^1].VoltageUv;
                if (phase == "burn" && inRange) burn.Add(d.Uv);
                if (!byUv.TryGetValue(d.Uv, out var p))
                {
                    unmapped.Add(d.Uv);
                    if (inRange) observed = true;
                    continue;
                }
                observed = true;
                seen.Add(p.Index);
                if (d.LongestEffectiveSeconds < seconds) continue;
                matched.Add(p.Index);
                if (phase is "solo" or "sweep") fitted.Add(d.Uv);
            }
            if (!observed && phase is "burn" or "solo" or "sweep") absent.Add(phase);
        }
        string? missing = absent.Count > 0 ? "no sustained loaded V/F pair in " + string.Join(", ", absent)
            : seen.Count < 2 ? "fewer than two distinct voltages sustained a loaded V/F pair"
            : matched.Count == 0 ? "no sustained pair matched a read-back effective point"
            : hasSweep && burn.Count > 0 && !fitted.Any(uv => uv > burn.Min())
                ? "no verified Solo or sweep point above a sustained burn voltage" : null;
        return new([.. seen], [.. matched], [.. points.Where(p => !matched.Contains(p.Index)).Select(p => p.Index)],
            [.. unmapped], missing);
    }
}

public static class VfEvidence
{
    // Screening and confirmation policies, not a claim about failure probability or electrical stability.
    public const double ScreenSeconds = 0.75, TargetSeconds = 2;
    public const double MaxGapSeconds = 0.25 * VfDwell.CapFactor;
    public static bool Continuous(DateTimeOffset a, DateTimeOffset b) =>
        (b - a).TotalSeconds is > 0 and <= MaxGapSeconds;

    public static VfStreak[] Measure(IEnumerable<VfPoll> polls, IReadOnlyList<VfWindow> windows)
    {
        if (windows.Count == 0) return [];
        var ranges = windows.OrderBy(w => w.From).ToArray();
        if (ranges.Any(w => w.To <= w.From) ||
            ranges.Zip(ranges.Skip(1)).Any(p => p.First.To > p.Second.From)) return [];
        var results = new Dictionary<(uint, uint), (int Count, long Ticks, long Best, long Matched, long BestMatched)>();
        int i = 0;
        VfPoll? last = null;
        long streak = 0, effective = 0;
        foreach (var group in polls.OrderBy(p => p.At).GroupBy(p => p.At))
        {
            var s = group.First();
            while (i < ranges.Length && s.At >= ranges[i].To) { i++; last = null; }
            if (i == ranges.Length) break;
            if (!s.Loaded || s.At.AddMilliseconds(-s.ReadMs) < ranges[i].From || group.Any(p => p != s))
            {
                last = null;
                continue;
            }
            var key = (s.Uv!.Value, s.Mhz!.Value);
            var bin = results.GetValueOrDefault(key);
            long ticks = last is { } a && a.Uv == s.Uv && a.Mhz == s.Mhz && Continuous(a.At, s.At)
                ? (s.At - a.At).Ticks : 0;
            streak = ticks == 0 ? 0 : streak + ticks;
            long matched = s.MatchesReadback && last?.MatchesReadback == true ? ticks : 0;
            effective = matched == 0 ? 0 : effective + matched;
            results[key] = (bin.Count + 1, bin.Ticks + ticks, Math.Max(bin.Best, streak), bin.Matched + matched,
                Math.Max(bin.BestMatched, effective));
            last = s;
        }
        return [.. results.OrderBy(k => k.Key).Select(k => new VfStreak(k.Key.Item1, k.Key.Item2, k.Value.Count,
            TimeSpan.FromTicks(k.Value.Ticks).TotalSeconds, TimeSpan.FromTicks(k.Value.Best).TotalSeconds,
            TimeSpan.FromTicks(k.Value.Matched).TotalSeconds, TimeSpan.FromTicks(k.Value.BestMatched).TotalSeconds))];
    }
}

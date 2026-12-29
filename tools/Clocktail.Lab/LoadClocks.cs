using Clocktail.Domain.Profiles;
using Clocktail.Domain.Lab;

namespace Clocktail.Lab;

/// <summary>Medians from the same responsive, loaded polls, clipped to a single child phase. A domain
/// missing in most polls has no median. The operating-point histogram reports actual coverage.</summary>
public sealed record LoadClocks(int Samples, double CoreMhz, double? XbarMhz, double? SysMhz,
    IReadOnlyDictionary<uint, int> VoltagesMv)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public VfStreak[] Dwell { get; init; } = [];

    public uint? MedianMv()
    {
        int count = 0;
        foreach (var (mv, n) in VoltagesMv.OrderBy(p => p.Key))
            if ((count += n) > Samples / 2) return mv;
        return null;
    }

    public static LoadClocks? During(PhaseResult phase, IEnumerable<FlightSample> samples)
    {
        if (phase.StartedUtc is not { } start || phase.FinishedUtc is not { } end || end <= start) return null;
        var raw = samples.Where(s => s.At.UtcDateTime >= start && s.At.UtcDateTime < end).ToArray();
        var windows = phase.VfWindows ?? [];
        if (windows.Any(w => w.From.UtcDateTime < start || w.To.UtcDateTime > end)) return null;
        bool steady = phase.Kind is LabPhase.Burn or LabPhase.Light or LabPhase.Solo or LabPhase.Leap or LabPhase.Sweep;
        var loaded = raw.Where(s => VfPoll.From(s).Loaded &&
            (!steady || windows.Any(w => s.At >= w.From && s.At.AddMilliseconds(s.ReadMs) < w.To)))
            .DistinctBy(s => s.At).ToList();
        if (FromLoaded(loaded) is not { } clocks) return null;
        return steady || phase.Kind == LabPhase.C01
            ? clocks with { Dwell = VfEvidence.Measure(raw.Select(VfPoll.From), windows) } : clocks;
    }

    public static LoadClocks? FromLoaded(IReadOnlyCollection<FlightSample> loaded)
    {
        const int minimum = 4;
        if (loaded.Count < minimum) return null;
        double? Median(Func<FlightSample, uint?> metric)
        {
            var valid = loaded.Select(metric).Where(k => k > 0).Select(k => (double?)k / 1000).ToList();
            return valid.Count >= minimum && valid.Count * 2 >= loaded.Count ? LabRunner.P50(valid) : null;
        }
        return new(loaded.Count, LabRunner.P50(loaded.Select(s => (double?)s.ClockMhz))!.Value,
            Median(s => s.XbarKhz), Median(s => s.SysKhz), loaded.GroupBy(s => s.MeasuredUv!.Value / 1000).ToDictionary(g => g.Key, g => g.Count()));
    }
}

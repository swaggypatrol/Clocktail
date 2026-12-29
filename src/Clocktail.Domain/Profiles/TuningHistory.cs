using System.Globalization;
using System.Text.Json;
using Clocktail.Domain.Platform;
using Clocktail.Domain.Vf;

namespace Clocktail.Domain.Profiles;

public sealed record TuningFault(DateTimeOffset At, int Point, uint Uv, uint? Mhz, int? OffsetKhz, string Source,
    bool Applies, string? Curve = null, bool BlocksDomains = false,
    DateTimeOffset? SampleAt = null, uint? XbarKhz = null, uint? SysKhz = null, double? TempC = null);

/// <summary>Keep the measured operating point separate from the settings that failed. A trace by itself has
/// no curve. Only join it to the active daily when both its reset note and its generation agree.</summary>
public static class TuningHistory
{
    // A named preset becomes a new Daily on every load. Its timestamp, display name, notes,
    // write order and temperature-dependent base clocks cannot identify a tuning experiment.
    // Keep the full starting settings (including non-V/F writes), device, driver and voltage axis.
    public static string Binding(TuningCard card, DailyProfile? daily) => "v2-" + Identity(card, daily, null);

    // The preview builds included KeptAt. Accept those stamps only when we can reproduce them
    // exactly. Never guess a past generation from a curve, voltage or process name.
    private static string Identity(TuningCard card, DailyProfile? daily, DateTimeOffset? keptAt) =>
        ProfileSnapshot.Fingerprint(JsonSerializer.Serialize(new
        {
            card.Id, card.Vbios, card.Driver, card.Limits, card.MinUv, card.MaxUv, card.MemoryKhz, card.Xbar, card.Sys,
            card.Encoded, card.Layout, card.Mode, card.Mask, axis = card.Points.Select(p => new { p.VoltageUv, p.ReferenceVoltageUv }),
            KeptAt = keptAt, daily?.Suspended,
        }), daily?.Writes ?? []);

    public static IReadOnlyList<TuningFault> Read(TuningCard card, string dataPath, DailyProfile? daily)
    {
        card.Validate();
        string binding = Binding(card, daily);
        var legacy = new Lazy<HashSet<string>>(() => LegacyStamps(card, daily, dataPath));
        var faults = new List<TuningFault>();
        var trials = Experiment.ReadCrashes(dataPath)
            .Where(p => (Experiment.CurveChange(p.Change) ||
                Experiment.GameWithDomains(p.Change)) && !string.IsNullOrEmpty(p.Curve));
        foreach (var p in trials)
        {
            int[] offsets;
            try { offsets = VfOffsets.Decode(p.Curve); } catch (FormatException) { continue; }
            if (offsets.Length != card.Points.Count) continue;
            var located = Locate(p, card, dataPath);
            if (located == null) continue;
            var (point, uv, mhz, source) = located.Value;
            bool auto = p.Change.StartsWith("auto_tune ", StringComparison.Ordinal);
            string stamp = p.Change[(p.Change.LastIndexOf(' ') + 1)..];
            bool same = auto ? stamp == binding || stamp.Length == 64 && legacy.Value.Contains(stamp)
                : p.Curve == card.Encoded && p.At >= (daily?.KeptAt ?? DateTimeOffset.MinValue)
                    && p.MemoryKhz == null && p.XbarKhz == null && p.XbarVdemandUv == null &&
                    p.Writes is not { Count: > 0 } && p.PowerMw == null && p.NvvddMa == null && p.MsvddMa == null &&
                    p.MsvddRelUv == null && p.MsvddVminUv == null && p.FanPct == null && p.FanCurve == null;
            bool mixed = Experiment.GameWithDomains(p.Change);
            var sample = p.GameFaultSample;
            if (sample != null)
            {
                if (sample.At < p.TrialAt || p.TrialAt == null || sample.At > p.At ||
                    p.At - sample.At > FlightRecorder.DefaultKeep || sample.MeasuredUv != uv ||
                    !Lab.VfPoll.From(sample).Loaded) continue;
                source = "foreground game sample";
            }
            faults.Add(new(p.At, point.Index, uv, sample?.ClockMhz ?? mhz, offsets[point.Index],
                mixed ? $"game with changed domains, {source}" : source, same && !mixed, same ? p.Curve : null, same && mixed,
                sample?.At, sample?.XbarKhz, sample?.SysKhz, sample?.TempC));
        }

        string dir = Path.Combine(Path.GetDirectoryName(dataPath)!, "crash-traces");
        if (Directory.Exists(dir))
        {
            bool current = daily is { Suspended: false } && daily.OtherVbios(card.Vbios) == null &&
                daily.Writes.FirstOrDefault(w => w.Kind == VfWrites.Kind && w.Key == VfWrites.CoreKey)?.Value == card.Encoded;
            foreach (string file in Directory.EnumerateFiles(dir, "trace-*.json").OrderDescending().Take(FlightRecorder.TracesKept))
            {
                try
                {
                    if (new FileInfo(file).Length > 1 << 20) continue;
                    using var trace = JsonDocument.Parse(File.ReadAllBytes(file));
                    var root = trace.RootElement;
                    if (!root.GetProperty("at").TryGetDateTimeOffset(out var at) ||
                        root.GetProperty("crash_point").Deserialize<CrashPoint>()?.Sample is not { CoreMv: > 0 and var mv, ClockMhz: > 0 } s ||
                        !FlightRecorder.Loaded(s) || s.ReadMs >= FlightRecorder.BlockedMs || s.At > at ||
                        at - s.At > FlightRecorder.DefaultKeep || mv > uint.MaxValue / 1000) continue;
                    uint uv = s.MeasuredUv!.Value;
                    var point = Point(card, uv);
                    if (point == null) continue;
                    string? driver = root.GetProperty("driver").GetString();
                    bool same = current && s.At >= daily!.KeptAt && !string.IsNullOrWhiteSpace(card.Driver) &&
                        driver?.Split(' ')[0] == card.Driver && daily.History?.Any(note => DailyReset(note, at, s)) == true;
                    int match = faults.FindIndex(f => (f.At - at).Duration() < TimeSpan.FromSeconds(10) && f.Uv == uv);
                    if (match >= 0)
                    {
                        var existing = faults[match];
                        if (existing.Mhz == null && driver?.Split(' ')[0] == card.Driver)
                            faults[match] = existing with { Mhz = s.ClockMhz, Source = existing.Source + " and reset trace",
                                SampleAt = s.At, XbarKhz = s.XbarKhz, SysKhz = s.SysKhz, TempC = s.TempC };
                        continue;
                    }
                    faults.Add(new(at, point.Index, uv, s.ClockMhz, same ? point.OffsetKhz : null,
                        same ? "daily reset" : "unbound trace", same, same ? card.Encoded : null,
                        false, s.At, s.XbarKhz, s.SysKhz, s.TempC));
                }
                catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or FormatException
                    or InvalidOperationException or UnauthorizedAccessException) { }
            }
        }
        return [.. faults.DistinctBy(f => (f.At, f.Uv, f.Applies, f.BlocksDomains, f.Curve)).OrderByDescending(f => f.At)];
    }

    private static HashSet<string> LegacyStamps(TuningCard card, DailyProfile? daily, string dataPath)
    {
        var stamps = new HashSet<string>(StringComparer.Ordinal) { Identity(card, daily, daily?.KeptAt) };
        if (daily == null) return stamps;
        // The previous atomic generation can prove an old preview stamp after a preset reload.
        // Take only its timestamp. Recompute the entire stamp with today's card and writes.
        // No saved preset, old curve or setting is imported or applied.
        string backup = AtomicFile.BackupPath(DailyProfile.PathBeside(dataPath));
        if (File.Exists(backup) && DailyProfile.Load(backup) is { } prior && prior.KeptAt < daily.KeptAt)
            stamps.Add(Identity(card, daily, prior.KeptAt));
        return stamps;
    }

    private static bool DailyReset(string note, DateTimeOffset at, FlightSample s) =>
        note.Length > 20 && DateTimeOffset.TryParseExact(note[..20], "u", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var time) && (time - at).TotalSeconds is >= -1 and <= 20 &&
        note.EndsWith(": put back unchanged", StringComparison.Ordinal) &&
        note.Contains($"{s.ClockMhz} MHz at {s.CoreMv} mV", StringComparison.Ordinal) &&
        !note.Contains("during an experiment trial", StringComparison.Ordinal);

    public static VfPoint? Point(TuningCard card, uint uv)
    {
        var point = VfCurveSnapshot.Nearest(card.Points, uv);
        return point != null && Math.Abs((long)uv - point.VoltageUv) <= VfShapes.VidStepUv &&
            point.VoltageUv >= card.MinUv && point.VoltageUv <= card.MaxUv ? point : null;
    }

    public static (VfPoint Point, uint Uv, uint? Mhz, string Source)? Locate(DataPoint p, TuningCard card, string dataPath)
    {
        if (p.CrashUv is { } uv)
            return Point(card, uv) is { } direct ? (direct, uv, null, "trial voltage") : null;
        if (p.TrialAt is not { } start || start >= p.At || p.At < DateTimeOffset.MinValue.AddMinutes(1)) return null;
        start = start > p.At.AddSeconds(-30) ? start : p.At.AddSeconds(-30);
        var samples = VfHistoryStore.ReadWindows(VfHistoryFile.DirBeside(dataPath), [(start, p.At)]);
        var obs = VfTimeline.Build(samples).Within(start, p.At);
        if (obs.Count == 0 || p.At - obs[^1].At > FlightRecorder.HangEndsWithin) return null;
        // With no recorder voltage a mixed or brief window cannot identify one point.
        double seconds = obs.Sum(o => o.Seconds);
        var top = obs.GroupBy(o => o.Uv).MaxBy(g => g.Sum(o => o.Seconds));
        return seconds >= 10 && top != null && Point(card, top.Key) is { } point && top.Sum(o => o.Seconds) >= seconds * 0.6
            ? (point, top.Key, VfTimeline.P90Mhz(top.ToList()), "dominant trial voltage") : null;
    }
}

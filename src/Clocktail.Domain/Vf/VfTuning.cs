using System.Text.Json;
using System.Text.Json.Serialization;
using Clocktail.Domain.Clocks;
using Clocktail.Domain.Rails;
using Clocktail.Hw;

namespace Clocktail.Domain.Vf;

public sealed record TuneDomain(int OffsetKhz, int MinMhz, int MaxMhz, string Identity, int NvvddUv, int MsvddUv)
{
    // Never truncate an existing fractional offset to a different starting setting.
    public bool CanSearch => MinMhz < MaxMhz && OffsetKhz % 1000 == 0
        && OffsetKhz / 1000 >= MinMhz && OffsetKhz / 1000 <= MaxMhz;
}

/// <summary>The broker reads a fresh, compact card snapshot. A job never supplies raw driver structures.</summary>
public sealed record TuningCard(string Id, string? Vbios, string? Driver, VfMode Mode, VfLayoutId Layout, byte[] Mask,
    IReadOnlyList<VfPoint> Points, VfLimits Limits, uint MinUv, uint MaxUv, int? MemoryKhz,
    TuneDomain? Xbar, TuneDomain? Sys)
{
    // Protocol 4 requires settings-based fault binding and repeated game controls. Protocol 3
    // could accept a single A/B pair, so never start a new job with an older worker.
    // Check the wire value before deserialization so an older broker cannot inherit a local default.
    public const int Protocol = 4;
    public int TuningProtocol => Protocol;
    public static bool Compatible(JsonElement? data) => data is { ValueKind: JsonValueKind.Object } r &&
        r.TryGetProperty(nameof(TuningProtocol), out var v) && v.ValueKind == JsonValueKind.Number &&
        v.TryGetInt32(out int value) && value == Protocol;

    [JsonIgnore] public VfCurveSnapshot Curve => new(Mode, Layout, Mask, Points,
        checked((int)((long)Points[0].VoltageUv - Points[0].ReferenceVoltageUv)), [], [], []);
    [JsonIgnore] public string Encoded => VfOffsets.Encode(Curve.Offsets());

    public static TuningCard Read(NvClient hw, GpuSession gpu, string id, string? vbios, string? driver)
    {
        var vf = VfReader.Read(hw, gpu);
        var p0 = Pstates20Reader.Read(hw, gpu);
        var limits = VfLimits.From(p0);
        var rail = RailsReader.Read(hw, gpu).Get(Rail.Nvvdd)?.Limits
            ?? throw new InvalidDataException("NVVDD operating limits are unavailable");
        if (ClientLimitsLayout.Read(hw, gpu).Count != 0)
            throw new InvalidOperationException("release the active clock limits before automatic tuning");
        IReadOnlyList<ClockTopologyEntry>? topology = null;
        try { topology = ClockDomainOffsets.ReadTopology(hw, gpu); }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or NvApiException) { }
        TuneDomain? Domain(ClockDomainId d)
        {
            if (topology == null) return null;
            try
            {
                var t = ClockDomainsParser.Find(topology, (uint)d);
                var c = ClockDomainOffsets.ReadControl(hw, gpu, t);
                if (c.Reserved0 != 0 || c.Reserved1 != 0) return null;
                return new(c.OffsetKhz, t.MinOffsetMhz, t.MaxOffsetMhz, t.Identity, c.VdemandNvvddUv, c.VdemandMsvddUv);
            }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException or NvApiException) { return null; }
        }
        return new(id, vbios, driver, vf.Mode, vf.Layout, vf.Mask, vf.Points, limits, rail.VminUv, rail.MaxUv,
            p0.P0(ClockDomain.Memory)?.DeltaKhz, Domain(ClockDomainId.Xbar), Domain(ClockDomainId.Sys));
    }

    public void Validate()
    {
        if (Points.Count is 0 or > VfRules.WritablePoints || MinUv == 0 || MaxUv < MinUv ||
            !Points.Any(p => p.VoltageUv >= MinUv && p.VoltageUv <= MaxUv) ||
            Points.Where((p, i) => p.Index != i || p.BaseKhz == 0 || (i > 0 && p.VoltageUv <= Points[i - 1].VoltageUv)).Any())
            throw new InvalidDataException("no supported, ordered, writable V/F range");
        if (Limits.LowestKhz >= Limits.HighestKhz) throw new InvalidDataException("the core offset is not adjustable");
    }

    /// <summary>Check the voltage axis, firmware, untouched controls and exact offsets. Compare landed clocks at
    /// the new temperature, so thermal changes in the base clocks do not masquerade as trial changes.</summary>
    public void Verify(TuningCard now, string curve, int? xbarKhz, int? sysKhz)
    {
        now.Validate();
        VfEffectiveCurve.RequireSameCurve(Curve, now.Curve);
        if (Id != now.Id || Vbios != now.Vbios || Driver != now.Driver || Limits != now.Limits ||
            MemoryKhz != now.MemoryKhz || MinUv != now.MinUv || MaxUv != now.MaxUv ||
            Expected(Xbar, xbarKhz) != now.Xbar || Expected(Sys, sysKhz) != now.Sys || now.Encoded != curve)
            throw new InvalidDataException("the GPU, driver, limits or measured settings changed during tuning");
        static TuneDomain? Expected(TuneDomain? d, int? offset) =>
            offset == null ? d : d == null ? throw new InvalidDataException("domain unavailable") : d with { OffsetKhz = offset.Value };

        var predicted = VfEffectiveCurve.Predict(now.Points.Select(p => checked((int)p.BaseKhz)).ToArray(), now.Curve.Offsets());
        foreach (var p in now.Points.Where(p => p.VoltageUv >= MinUv && p.VoltageUv <= MaxUv))
            if (Math.Abs((long)p.EffectiveKhz - predicted[p.Index] - Limits.GlobalKhz) >= 1000)
                throw new InvalidDataException($"effective frequency did not verify at point {p.Index}");
    }
}

public sealed record CurveStep(string Curve, int DeltaKhz, int FirstPoint);

/// <summary>Move the working curve as a unit. Preserve the ramp below it and translate the entire tail, including
/// a flat top. A half bin is useful only when the driver can realize the same step at every active voltage.</summary>
public static class VfTuning
{
    public const int Half = VfShapes.StepKhz, Whole = 2 * Half;

    public static int First(TuningCard card, int? observedPoint = null)
    {
        card.Validate();
        long referenceCap = (long)card.MaxUv - card.Curve.DemandShiftUv;
        int knee = VfShapes.Knee(card.Curve, (uint)Math.Clamp(referenceCap, 0, uint.MaxValue));
        int first = card.Points.First(p => p.VoltageUv >= card.MinUv).Index;
        int last = card.Points.Last(p => p.VoltageUv <= card.MaxUv).Index;
        return Math.Clamp(Math.Min(knee, observedPoint ?? knee), first, last);
    }

    public static CurveStep? Lower(TuningCard card, int first, int stepKhz = Half) =>
        stepKhz is Half or Whole ? Translate(card, first, -stepKhz) ?? (stepKhz == Half ? Translate(card, first, -Whole) : null)
            : throw new ArgumentException("choose 7.5 or 15 MHz");

    public static CurveStep? Translate(TuningCard card, int first, int deltaKhz, int? lastPoint = null)
    {
        card.Validate();
        int last = lastPoint ?? card.Points.Count - 1;
        if (first < 0 || first >= card.Points.Count || card.Points[first].VoltageUv < card.MinUv ||
            card.Points[first].VoltageUv > card.MaxUv || deltaKhz == 0 || deltaKhz % Half != 0 ||
            last < first || last >= card.Points.Count || lastPoint != null && deltaKhz < 0)
            throw new ArgumentException("invalid working band or clock step");
        var old = card.Curve.Offsets();
        var next = (int[])old.Clone();
        int[] bases = [.. card.Points.Select(p => checked((int)p.BaseKhz))];
        var before = VfEffectiveCurve.Predict(bases, old);
        long left = first == 0 ? 0 : before[first - 1];
        for (int i = first; i <= last; i++)
        {
            long target = before[i] + deltaKhz;
            long proposed = (long)old[i] + deltaKhz;
            if (proposed is < int.MinValue or > int.MaxValue) return null;
            next[i] = (int)proposed;
            long Effective(int offset) => Math.Max(left, VfShapes.Landing((uint)bases[i], offset));
            // At the transition from a positive half-step offset to a cut, uniform control values can distort
            // the effective curve. Correct by one bin only if the same effective translation really lands.
            if (Math.Abs(Effective(next[i]) - target) >= 1000)
            {
                long correction = proposed + (Effective(next[i]) > target ? -Half : Half);
                if (correction is < int.MinValue or > int.MaxValue || Math.Abs(Effective((int)correction) - target) >= 1000 ||
                    (deltaKhz < 0 ? correction > old[i] : correction < old[i])) return null;
                next[i] = (int)correction;
            }
            left = Effective(next[i]);
        }
        // A discovery probe of the heavy-load band may not push the unchanged light-load band up.
        if (last + 1 < next.Length && left > before[last + 1]) return null;
        return VfRules.Check(card.Curve, card.Limits, old, next, enforceRange: true) == null
            ? new(VfOffsets.Encode(next), deltaKhz, first) : null;
    }
}

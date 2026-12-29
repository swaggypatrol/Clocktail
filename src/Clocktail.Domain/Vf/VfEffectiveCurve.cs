namespace Clocktail.Domain.Vf;

/// <summary>Effective-frequency proofs for coupled P0/V/F writes, independent of any additive control model.</summary>
public static class VfEffectiveCurve
{
    /// <summary>The driver holds the highest landed clock to the left, including the point itself.</summary>
    public static long[] Predict(IReadOnlyList<int> bases, IReadOnlyList<int> offsets)
    {
        if (bases.Count != offsets.Count) throw new ArgumentException("one base clock is required per offset");
        var clocks = new long[offsets.Count];
        for (int i = 0; i < clocks.Length; i++)
            clocks[i] = Math.Max(i == 0 ? 0 : clocks[i - 1], VfShapes.Landing((uint)Math.Max(1, bases[i]), offsets[i]));
        return clocks;
    }

    /// <summary>Returns the effective clock shift in kHz relative to the base at this point.</summary>
    public static long Displacement(VfPoint p) => (long)p.EffectiveKhz - p.BaseKhz;

    /// <summary>Compare a uniform Core target with the same rounding tolerance for restore and reporting.</summary>
    public static IEnumerable<VfPoint> OffTarget(VfCurveSnapshot curve, int targetKhz) =>
        curve.Points.Where(p => Math.Abs(Displacement(p) - targetKhz) >= 1_000);

    /// <summary>Checks that both snapshots refer to the same point mask and voltage axis before comparing clocks.</summary>
    public static void RequireSameCurve(VfCurveSnapshot before, VfCurveSnapshot after)
    {
        if (before.Layout != after.Layout || before.EditableCount != after.EditableCount || !before.Mask.AsSpan().SequenceEqual(after.Mask)
            || before.Points.Where((p, i) => p.VoltageUv != after.Points[i].VoltageUv || p.ReferenceVoltageUv != after.Points[i].ReferenceVoltageUv).Any())
            throw new InvalidDataException("the V/F layout or voltage axis changed during the P0 write");
    }

    /// <summary>
    /// Regional curves expose an independent base: preserve effective minus base, so thermal changes are not saved
    /// as tuning. A legacy base is derived from effective minus control: use direct frequency comparison instead.
    /// </summary>
    public static string? Mismatch(VfCurveSnapshot before, VfCurveSnapshot after, long deltaKhz = 0)
    {
        RequireSameCurve(before, after);
        foreach (var p in before.Points)
        {
            var actual = after.Points[p.Index];
            long expected = (before.Mode == VfMode.Regional ? Displacement(p) : p.EffectiveKhz) + deltaKhz;
            long observed = before.Mode == VfMode.Regional ? Displacement(actual) : actual.EffectiveKhz;
            // The driver floors half clock steps to whole MHz. Never absorb a full clock step.
            if (Math.Abs(expected - observed) >= 1_000)
                return $"point {p.Index}: effective Core change did not verify (expected {expected} kHz, read {observed} kHz)";
        }
        return null;
    }
}

using System.Text.Json;
using Clocktail.Core.Gpu;
using Clocktail.Domain.Lab;
using Clocktail.Domain.Profiles;
using Clocktail.Domain.Vf;
using Clocktail.Lab;
using Clocktail.Mcp;

namespace Clocktail.Tests.Lab;

public sealed class VfEvidenceTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly VfPoint Target = new(95, 1_045_000, 2_835_000, 3_030_000, 195_000, 1_045_000);
    private static readonly VfWindow All = new(Start, Start.AddSeconds(10));
    private static VfPoll Sample(int i) => new(Start.AddSeconds(1 + i * 0.25), 4, Target.VoltageUv, 3030, 330, 73, 98, 3_030_000);
    private static VfPoll[] Run(int n = 9) => [.. Enumerable.Range(0, n).Select(Sample)];
    private static Card.Sample Poll(VfPoll v) => new(v.At,
        new TelemetrySnapshot(v.TempC, v.Watts, null, null, null, null, null, v.Mhz, null, null, null, v.Util, null,
            null, null, [], []), v.Uv, null, null, null, ReadMs: v.ReadMs, EffectiveKhz: v.EffectiveKhz);

    private static TuningTools.PhaseObservation Phase(VfPoll[] reads, LabPhase kind = LabPhase.Solo,
        bool held = true, bool complete = true, bool windows = true)
    {
        var p = new PhaseResult
        {
            Kind = kind, StartedUtc = Start.UtcDateTime, FinishedUtc = All.To.UtcDateTime, Launches = 17,
            Completed = complete, Held = held, VfWindows = windows ? [All] : null,
        };
        var json = JsonSerializer.SerializeToElement(new { phases = new[] { p } }, LabJson.Options);
        return Assert.Single(TuningTools.PhaseObservations(json, reads.Select(Poll).ToArray(), Target));
    }

    [Fact]
    public void Exactly_two_seconds_at_one_pair_meets_the_target_only_on_a_clean_run()
    {
        var p = Phase(Run());
        Assert.Equal(9, p.target_samples);
        Assert.Equal(2, p.target_longest_seconds);
        Assert.True(TuningTools.TargetQualified(Target, [p], true));
        Assert.False(TuningTools.TargetQualified(Target, [p], false));
        Assert.Null(TuningTools.TargetQualified(null, [p], true));
        Assert.False(TuningTools.TargetQualified(Target, [], true));
        Assert.False(TuningTools.TargetQualified(Target, [Phase(Run(8))], true));
    }

    [Fact]
    public void A_heated_card_can_verify_the_live_point_without_meeting_a_cold_frequency_request()
    {
        var p = Phase([.. Run().Select(x => x with { Mhz = 2955, EffectiveKhz = 2_955_000 })]);
        Assert.Equal(0, p.target_samples);
        Assert.Equal(0, p.target_longest_seconds);
        Assert.Equal(2, p.target_loaded_longest_seconds);
        Assert.False(TuningTools.TargetQualified(Target, [p], true));
        Assert.True(TuningTools.TargetQualified(Target, [p], true, loadedClock: true));
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("blocked")]
    [InlineData("gap")]
    [InlineData("wrong voltage")]
    [InlineData("wrong clock")]
    [InlineData("missing power")]
    [InlineData("missing temp")]
    [InlineData("missing clock status")]
    [InlineData("frequency under load changed")]
    [InlineData("conflicting duplicate")]
    public void Bad_data_breaks_the_interval_even_when_the_raw_visit_count_is_high(string issue)
    {
        var a = Run(13);
        var v = a[6];
        a[6] = issue switch
        {
            "idle" => v with { Util = 2 },
            "blocked" => v with { ReadMs = 126 },
            "gap" => a[5],
            "wrong voltage" => v with { Uv = v.Uv - 5000 },
            "wrong clock" => v with { Mhz = 3022 },
            "missing power" => v with { Watts = null },
            "missing temp" => v with { TempC = null },
            "missing clock status" => v with { EffectiveKhz = null },
            "frequency under load changed" => v with { EffectiveKhz = 3_022_500 },
            _ => v,
        };
        if (issue == "conflicting duplicate") a = [.. a, v with { Mhz = 3050 }];
        var p = Phase(a);
        Assert.True(p.target_samples >= 12);
        Assert.False(TuningTools.TargetQualified(Target, [p], true));
        Assert.False(TuningTools.TargetQualified(Target, [p], true, true));
    }

    [Fact]
    public void Window_boundaries_and_missing_work_are_never_joined()
    {
        var a = Run(14);
        var cut = a[7].At.AddMilliseconds(-100);
        var d = Assert.Single(VfEvidence.Measure(a, [new(Start, cut), new(cut, All.To)]));
        Assert.Equal(3, d.Seconds);
        Assert.Equal(1.5, d.LongestSeconds);
        Assert.Empty(VfEvidence.Measure(a, [All, All]));
        Assert.Equal(2, Assert.Single(VfEvidence.Measure(Run().Concat(Run()).Reverse(), [All])).Seconds);
        Assert.Empty(VfEvidence.Measure([Sample(0) with { At = Start.AddMilliseconds(1) }, Sample(1) with { At = All.To }], [All]));
        Assert.Empty(Phase(a, windows: false).Dwell);
        Assert.Empty(Phase(a, complete: false).Dwell);
        Assert.Empty(Phase(a, held: false).Dwell);
        Assert.Empty(Phase(a, LabPhase.Pulse).Dwell);
        Assert.Empty(Phase(a, LabPhase.Memory).Dwell);
        Assert.False(TuningTools.TargetQualified(Target, [Phase(Run(6)), Phase(Run(6))], true));
    }

    [Fact]
    public void Broker_and_MCP_streams_use_the_same_pair_and_time_policy()
    {
        var phase = new PhaseResult
        {
            Kind = LabPhase.Solo, StartedUtc = Start.UtcDateTime, FinishedUtc = All.To.UtcDateTime,
            VfWindows = [new(Start.AddSeconds(0.9), Start.AddSeconds(3.1))],
        };
        var a = Run();
        var samples = a.Select(s => new FlightSample(s.At.AddMilliseconds(-s.ReadMs), s.ReadMs,
            s.Mhz, s.Uv / 1000, s.Watts, s.TempC, s.Util, 0, 2_820_000, 2_460_000, s.EffectiveKhz, s.Uv));
        var x = LoadClocks.During(phase, [.. samples, TuneFixture.Sample(Start.AddSeconds(0.5))])!;
        Assert.Equal(9, x.Samples);
        Assert.Equal(Phase(a).Dwell, x.Dwell);
        Assert.Equal(2820, x.XbarMhz);
        Assert.Equal(2460, x.SysMhz);
    }

    [Fact]
    public void Observed_intermediate_rails_never_get_assigned_to_the_nearest_editable_bin()
    {
        var points = new[] { Target with { Index = 80, VoltageUv = 950_000 }, Target with { Index = 81, VoltageUv = 960_000 }, Target };
        VfStreak[] reads = [new(955_000, 2880, 55, 13.6, 7.1), new(960_000, 2887, 14, 3.4, 3.4), new(1_045_000, 3000, 46, 12.2, 6.2, 8, 4)];
        var band = VfBand.Assess(points, [("sweep", reads)], 2);
        Assert.Equal(new[] { 81, 95 }, band.Sustained);
        Assert.Equal(new[] { 95 }, band.Effective);
        Assert.Equal(new[] { 80, 81 }, band.Uncovered);
        Assert.Equal(new[] { 955_000u }, band.UnmappedUv);
        Assert.Null(band.Missing);
        Assert.NotNull(VfBand.Assess(points, [("sweep", [reads[2]])], 2).Missing);
        Assert.NotNull(VfBand.Assess(points, [("sweep", reads), ("solo", [])], 2).Missing);
        Assert.Empty(VfBand.Assess([Target, Target with { Index = 96 }], [("burn", reads)], 2).Effective);
    }

    [Fact]
    public void Verification_only_at_the_low_power_limited_end_does_not_pass_a_sweep()
    {
        var low = Target with { Index = 81, VoltageUv = 960_000 };
        var heavy = new VfStreak(960_000, 2887, 16, 3.75, 3.75, 3.5, 3.5);
        var high = new VfStreak(1_045_000, 2955, 16, 3.75, 3.75);
        VfBand Check(VfStreak light) => VfBand.Assess([low, Target],
            [("burn", [heavy]), ("solo", [light]), ("sweep", [heavy, light])], 2);
        Assert.NotNull(Check(high).Missing);
        Assert.Null(Check(high with { LongestEffectiveSeconds = 2, EffectiveSeconds = 2 }).Missing);
    }

    [Fact]
    public void A_passing_child_must_have_executed_all_expected_work_in_sequence()
    {
        var plan = LabTestPlan.Create("vf");
        PhaseResult[] phases = [.. plan.Stages.Select(s => new PhaseResult
        {
            Kind = Enum.Parse<LabPhase>(s.Phase, true), Completed = true, Seconds = s.Seconds,
            Launches = 100, ComparedLaunches = 65, Held = true,
        })];
        bool Good() => TuningTools.CompletedSchedule(plan, JsonSerializer.SerializeToElement(new { phases }, LabJson.Options));
        Assert.True(Good());
        phases[0].ComparedLaunches = 0;
        Assert.False(Good());
        phases[0].ComparedLaunches = 30;
        phases[2].Seconds = 30;
        Assert.False(Good());
        phases[2].Seconds = 60;
        Array.Reverse(phases);
        Assert.False(Good());
    }

    [Fact]
    public void No_work_has_no_pass_even_after_ten_seconds()
    {
        PhaseResult empty = new() { Kind = LabPhase.Burn, Seconds = 30, Completed = true };
        Assert.Equal(LabResult.Inconclusive, LabRunner.Judge([empty], 1).Verdict);
        empty.Launches = 7;
        Assert.Equal(LabResult.Inconclusive, LabRunner.Judge([empty], 1).Verdict);
        empty.ComparedLaunches = 1;
        Assert.Equal(LabResult.Pass, LabRunner.Judge([empty], 1).Verdict);
    }

    [Fact]
    public void A_protocol_without_loaded_readback_is_rejected_before_a_trial()
    {
        Assert.False(TuningCard.Compatible(null));
        Assert.False(TuningCard.Compatible(JsonSerializer.SerializeToElement(new { })));
        Assert.False(TuningCard.Compatible(JsonSerializer.SerializeToElement(new { TuningProtocol = 1 })));
        Assert.False(TuningCard.Compatible(JsonSerializer.SerializeToElement(new { TuningProtocol = 2 })));
        Assert.False(TuningCard.Compatible(JsonSerializer.SerializeToElement(new { TuningProtocol = 3 })));
        Assert.True(TuningCard.Compatible(JsonSerializer.SerializeToElement(TuneFixture.Card())));
    }

    [Fact]
    public void Only_own_diagnostic_files_rotate_and_an_unwritable_destination_is_nonfatal()
    {
        string tmp = Directory.CreateTempSubdirectory("clocktail-vf-").FullName;
        try
        {
            var first = VfEvidenceLog.Save(tmp, new { readings = Run() });
            Assert.Null(first.Error);
            Assert.True(File.Exists(first.Path));
            var dir = Path.GetDirectoryName(first.Path)!;
            var other = Path.Combine(dir, "vf-run-mine.json");
            File.WriteAllText(other, "untouched");
            for (int i = 0; i < VfEvidenceLog.Keep + 2; i++)
                Assert.Null(VfEvidenceLog.Save(tmp, new { n = i }).Error);
            Assert.Equal(VfEvidenceLog.Keep + 1, Directory.GetFiles(dir).Length);
            Assert.Equal("untouched", File.ReadAllText(other));
            var failed = VfEvidenceLog.Save(other, new { x = 0 });
            Assert.NotNull(failed.Error);
            Assert.Null(failed.Path);
        }
        finally { Directory.Delete(tmp, true); }
    }
}

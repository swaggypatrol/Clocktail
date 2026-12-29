using System.Text.Json;
using Clocktail.Domain.Lab;
using Clocktail.Domain.Profiles;
using Clocktail.Domain.Vf;
using Clocktail.Lab;

namespace Clocktail.Tests.Lab;

internal static class TuneFixture
{
    public static readonly DateTimeOffset Now = new(2026, 7, 6, 5, 4, 3, TimeSpan.Zero);
    public const string Pci = "0000:01:00.0";
    public static TuningCard Card(bool odd = false, bool flat = false)
    {
        var ps = Enumerable.Range(0, 12).Select(i =>
        {
            uint uv = (uint)(925_000 + i * 5000);
            uint freq = (uint)(2_100_000 + i * 15_000 + (odd && i == 5 ? 7000 : 0));
            return new VfPoint(i, uv, freq, freq + 30_000, 30_000, uv);
        }).ToArray();
        var c = new TuningCard("gpu", "bios", "test-driver", VfMode.Regional, VfLayoutId.Regional132, [1, 2], ps,
            new(-500_000, 500_000, 0), 935_000, 970_000, 0, new(150_000, -500, 500, "x", 0, 0), new(0, -500, 500, "s", 0, 0));
        return Land(c, flat ? "30000*8,15000,0,-15000,-30000" : c.Encoded);
    }

    public static TuningCard Land(TuningCard c, string curve)
    {
        var n = CurveSearch.WithOffsets(c, curve);
        var f = VfEffectiveCurve.Predict(n.Points.Select(p => (int)p.BaseKhz).ToArray(), n.Curve.Offsets());
        return n with { Points = [.. n.Points.Select(p => p with { EffectiveKhz = (uint)(f[p.Index] + n.Limits.GlobalKhz) })] };
    }

    public static FlightSample Sample(DateTimeOffset t, uint mv = 950) =>
        new(t, 1, 2205, mv, 381, 68, 92, 0, 2_260_000, 1_800_000, 2_205_000);
}

public class AutoTuneRulesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("clocktail-tuning-").FullName;
    private string Data => Path.Combine(_dir, Experiment.DataFileName);
    private static readonly DateTimeOffset Now = TuneFixture.Now;
    public void Dispose() => Directory.Delete(_dir, true);

    [Theory]
    [InlineData(false, false, 7500, -7500)]
    [InlineData(false, true, 7500, -7500)]
    [InlineData(true, false, 7500, -15000)]
    [InlineData(false, true, 15000, -15000)]
    public void Lower_preserves_the_working_shape_including_a_flat_tail(bool odd, bool flat, int step, int expected)
    {
        var card = TuneFixture.Card(odd, flat);
        int first = VfTuning.First(card);
        Assert.Equal(2, first);
        var moved = VfTuning.Lower(card, first, step)!;
        Assert.Equal(expected, moved.DeltaKhz);
        var after = TuneFixture.Land(card, moved.Curve);
        card.Verify(after, moved.Curve, null, null);
        Assert.Equal(card.Points.Take(first), after.Points.Take(first));
        foreach (var p in card.Points.Skip(first))
            Assert.InRange((long)after.Points[p.Index].EffectiveKhz - p.EffectiveKhz, expected - 999L, expected + 999L);
        if (flat) Assert.Single(after.Points.Skip(7).Select(p => p.EffectiveKhz).Distinct());
    }

    [Fact]
    public void A_firmware_bound_or_a_left_plateau_refuses_the_entire_move()
    {
        var c = TuneFixture.Card();
        Assert.Null(VfTuning.Lower(c with { Limits = new(27_000, 50_000, 0) }, 2));
        Assert.Null(VfTuning.Lower(c with { Limits = new(-50_000, 50_000, -80_000) }, 2));
        Assert.Null(VfTuning.Lower(TuneFixture.Land(c, "30000,45000,30000*10"), 2));
        Assert.Throws<ArgumentException>(() => VfTuning.Lower(c, 0));
        Assert.Throws<ArgumentException>(() => VfTuning.Lower(c, 2, 10000));
        Assert.Equal("30000*12", c.Encoded);
    }

    [Fact]
    public void Thermal_base_changes_are_ok_but_effective_misses_and_other_control_changes_are_not()
    {
        var c = TuneFixture.Card();
        var hot = TuneFixture.Land(c with { Points = [.. c.Points.Select(p => p with { BaseKhz = p.BaseKhz - 15_000 })] }, c.Encoded);
        c.Verify(hot, c.Encoded, null, null);
        void Reject(TuningCard card) => Assert.Throws<InvalidDataException>(() => c.Verify(card, c.Encoded, null, null));
        Reject(hot with { MemoryKhz = 1000 });
        Reject(hot with { Driver = "622.00" });
        Reject(hot with { Xbar = hot.Xbar! with { NvvddUv = 10_000 } });
        Reject(hot with { Points = [.. hot.Points.Select(p => p.Index == 5 ? p with { EffectiveKhz = p.EffectiveKhz - 1000 } : p)] });
        Reject(hot with { Points = [.. hot.Points.Select(p => p.Index == 4 ? p with { VoltageUv = p.VoltageUv - 1000 } : p)] });
    }

    [Fact]
    public void A_record_is_a_ceiling_and_duplicates_do_not_undo_another_step()
    {
        var c = TuneFixture.Card();
        TuningFault f = new(Now, 5, 950_000, 2205, 30_000, "game", true, c.Encoded);
        var s = new CurveSearch(c, [f, f with { At = Now.AddDays(-1) }, f with { Applies = false, OffsetKhz = -30_000 }], new());
        var repaired = s.Initial()!;
        Assert.Equal(-7500, repaired.DeltaKhz);
        var lower = TuneFixture.Land(c, repaired.Curve);
        Assert.Null(s.Raise(lower));
        var restart = new CurveSearch(lower, [f], new());
        Assert.Null(restart.Initial());
        Assert.Null(restart.Raise(lower));
        var edge = new CurveSearch(c, [f with { OffsetKhz = 60_000 }], new());
        Assert.Equal(15000, edge.Raise(c)!.DeltaKhz);
        Assert.Null(new CurveSearch(c, [], new(MaxGainMhz: 0)).Raise(c));
    }

    [Fact]
    public void A_lower_requested_offset_can_still_land_on_the_failed_plateau()
    {
        var c = TuneFixture.Card();
        var plateau = TuneFixture.Land(c, "30000*4,45000,15000,30000*6");
        Assert.Equal(c.Points[5].EffectiveKhz, plateau.Points[5].EffectiveKhz);
        TuningFault f = new(Now, 5, 950_000, 2205, 30_000, "game", true, c.Encoded);
        var search = new CurveSearch(plateau, [f], new());
        Assert.Equal(f, search.Blocked(plateau));
        var step = search.Initial()!;
        Assert.Equal(-7500, step.DeltaKhz);
        var fixedCard = TuneFixture.Land(plateau, step.Curve);
        Assert.True(fixedCard.Points[5].EffectiveKhz < plateau.Points[5].EffectiveKhz);
        Assert.Null(search.Blocked(fixedCard));
    }

    [Fact]
    public void A_safe_clock_under_a_failed_plateau_needs_no_extra_cut_and_cannot_raise_into_it()
    {
        var c = TuneFixture.Card();
        var lower = TuneFixture.Land(c, "30000*5,22500,30000*6");
        TuningFault plateau = new(Now, 5, 950_000, 2205, 15_000, "game", true, "30000*4,45000,15000,30000*6");
        var search = new CurveSearch(lower, [plateau], new());
        Assert.Null(search.Initial());
        Assert.Null(search.Raise(lower));

        // Keep the lower effective ceiling even though its requested offset was higher.
        var stricter = plateau with { OffsetKhz = 22_500, Curve = lower.Encoded, Mhz = 2197 };
        var both = new CurveSearch(c, [plateau, stricter, stricter], new());
        Assert.Equal(stricter, Assert.Single(both.FailedEdges));
        Assert.Equal(-15_000, both.Initial()!.DeltaKhz);
    }

    [Fact]
    public void An_ineffective_half_step_does_not_clear_a_known_failure()
    {
        var c = TuneFixture.Card(odd: true);
        TuningFault f = new(Now, 5, 950_000, 2212, 37_500, "game", true);
        var s = new CurveSearch(c, [f], new());
        Assert.Equal(-15_000, s.Initial()!.DeltaKhz);
    }

    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    public void Only_a_correlated_current_daily_reset_affects_the_search(bool recent, bool sameDriver, bool noted, bool applies)
    {
        var c = TuneFixture.Card();
        var s = TuneFixture.Sample(Now.AddSeconds(-3));
        var cp = new CrashPoint(s, 3, "loaded");
        FlightRecorder.Save(Data, Now, "reset", (sameDriver ? c.Driver : "other") + " branch", cp, [s]);
        var daily = new DailyProfile([new(VfWrites.Kind, VfWrites.CoreKey, c.Encoded)], Now.AddHours(recent ? -1 : 1), Vbios: c.Vbios);
        if (noted) daily = daily.Noted(Now, $"reset, {cp.Describe()}: put back unchanged");
        var fault = Assert.Single(TuningHistory.Read(c, Data, daily));
        Assert.Equal(applies, fault.Applies);
        Assert.Equal(5, fault.Point);
        Assert.Equal(applies ? 30_000 : (int?)null, fault.OffsetKhz);
        Assert.False(Assert.Single(TuningHistory.Read(c, Data, daily with { Suspended = true })).Applies);
    }

    [Fact]
    public void The_lab_requires_a_matching_job_file_before_enabling_default_frame_comparison()
    {
        var card = TuneFixture.Card();
        var spec = new AutoTuneSpec(card, TuneFixture.Pci, new("demo"), Now, TuningHistory.Binding(card, null), []);
        var opts = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        var json = JsonSerializer.SerializeToNode(spec, opts)!.AsObject();
        var received = json.Deserialize<AutoTuneSpec>(LabJson.Options)!;
        received.Validate();
        Assert.True(received.Options.CompareFrames);
        Assert.Throws<ArgumentException>((received with { Protocol = 2 }).Validate);
        Assert.Throws<ArgumentException>((received with { Protocol = 3 }).Validate);
        Assert.Throws<ArgumentException>((received with { Protocol = 4 }).Validate);
        Assert.True(json.Remove("protocol"));
        Assert.Throws<JsonException>(() => json.Deserialize<AutoTuneSpec>(LabJson.Options));
    }

    [Fact]
    public void Game_history_retains_measured_clocks_and_separates_mixed_failures_from_core_limits()
    {
        var c = TuneFixture.Card();
        var stamp = TuningHistory.Binding(c, null);
        var sample = TuneFixture.Sample(Now.AddSeconds(-1));
        var d = new DataPoint(Now, "demo", Experiment.Crash, 1, $"auto_tune game domains confirm {stamp}",
            960_000, 3000, c.Encoded, CrashUv: 950_000, TrialAt: Now.AddMinutes(-1), GameFaultSample: sample);
        Experiment.Append(Data, d);
        Experiment.Append(Data, d with { CrashUv = 955_000 });
        Experiment.Append(Data, d with { GameFaultSample = sample with { At = Now.AddSeconds(1) } });
        Assert.False(Experiment.CurveChange(d.Change));
        Assert.DoesNotContain("GameFaultSample", JsonSerializer.Serialize(d with { GameFaultSample = null }));
        var fault = Assert.Single(TuningHistory.Read(c, Data, null));
        Assert.True(fault.BlocksDomains);
        Assert.False(fault.Applies);
        Assert.Equal(5, fault.Point);
        Assert.Equal(sample.ClockMhz, fault.Mhz);
        Assert.Equal(sample.XbarKhz, fault.XbarKhz);
        Assert.Equal(sample.SysKhz, fault.SysKhz);
        Assert.Equal(sample.TempC, fault.TempC);
        Assert.Equal(sample.At, fault.SampleAt);
        Assert.False(Assert.Single(TuningHistory.Read(c with { Driver = "different" }, Data, null)).BlocksDomains);
    }

    [Fact]
    public void Trial_history_separates_this_family_from_another_driver_or_domain_and_ignores_set_time_voltage()
    {
        var c = TuneFixture.Card();
        var binding = TuningHistory.Binding(c, null);
        var trial = new DataPoint(Now, "g", Experiment.Crash, 1, $"auto_tune game playing {binding}", 965_000, 3000,
            c.Encoded, CrashUv: 950_000, TrialAt: Now.AddMinutes(-1));
        Experiment.Append(Data, trial);
        Experiment.Append(Data, trial with { At = Now.AddMinutes(1), Change = $"auto_tune uncore sys {binding}" });
        Experiment.Append(Data, trial with { At = Now.AddMinutes(2), Change = "whole curve written", MemoryKhz = 10_000 });
        Experiment.Append(Data, trial with { At = Now.AddMinutes(3), Curve = "malformed" });
        Experiment.Append(Data, trial with { At = Now.AddMinutes(4), CrashUv = null });
        Experiment.Append(Data, trial with { At = Now.AddMinutes(5), Outcome = Experiment.Survived });
        var found = TuningHistory.Read(c, Data, null);
        Assert.Equal(2, found.Count);
        Assert.Equal(5, Assert.Single(found, f => f.Applies).Point);
        Assert.DoesNotContain(TuningHistory.Read(c with { Driver = "old" }, Data, null), f => f.Applies);
        Assert.DoesNotContain(TuningHistory.Read(c with { MemoryKhz = 100_000 }, Data, null), f => f.Applies);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reloading_the_same_preset_never_reopens_a_failed_step_or_domain(bool mixed)
    {
        var c = TuneFixture.Card();
        var daily = new DailyProfile([new("power", "limit", "200000"), new(VfWrites.Kind, VfWrites.CoreKey, c.Encoded)],
            Now.AddHours(-1), History: ["original"], Vbios: c.Vbios, Driver: c.Driver);
        var candidate = VfTuning.Translate(c, VfTuning.First(c), 30_000)!;
        string kind = mixed ? "game domains" : "game";
        var p = new DataPoint(Now, "demo", Experiment.Crash, 1, $"auto_tune {kind} playing {TuningHistory.Binding(c, daily)}",
            null, null, candidate.Curve, CrashUv: 950_000, TrialAt: Now.AddMinutes(-1));
        Experiment.Append(Data, p);
        var loaded = daily with { KeptAt = Now.AddHours(10), Writes = [.. daily.Writes.Reverse()], History = ["reloaded"] };
        var warm = TuneFixture.Land(c with { Points = [.. c.Points.Select(x => x with { BaseKhz = x.BaseKhz - 15_000 })] }, c.Encoded);
        Assert.Equal(TuningHistory.Binding(c, daily), TuningHistory.Binding(warm, loaded));
        var faults = TuningHistory.Read(warm, Data, loaded);
        var fault = Assert.Single(faults);
        Assert.Equal(mixed, fault.BlocksDomains);
        Assert.Equal(!mixed, fault.Applies);
        var search = new CurveSearch(warm, faults, new());
        Assert.Null(search.Initial());
        var next = search.Raise(warm)!;
        Assert.Equal(mixed ? 30_000 : 15_000, next.DeltaKhz);
        if (!mixed)
        {
            Assert.NotEqual(candidate.Curve, next.Curve);
            search.Accepted(next);
            Assert.NotEqual(candidate.Curve, search.Raise(TuneFixture.Land(warm, next.Curve))?.Curve);
        }
        void Isolated(TuningCard card, DailyProfile profile)
        {
            var other = Assert.Single(TuningHistory.Read(card, Data, profile));
            Assert.False(other.Applies || other.BlocksDomains);
            Assert.Null(other.Curve);
        }
        Isolated(c, loaded with { Suspended = true });
        Isolated(c, loaded with { Writes = [.. loaded.Writes, new("fan", "policy", "test")] });
        Isolated(c with { Id = "another" }, loaded);
        Isolated(c with { Driver = "other" }, loaded);
        Isolated(c with { Vbios = "other" }, loaded);
        Isolated(c with { Xbar = c.Xbar! with { OffsetKhz = 0 } }, loaded);
        Isolated(c with { Sys = c.Sys! with { OffsetKhz = 10_000 } }, loaded);
        Isolated(c with { MemoryKhz = 40_000 }, loaded);
        Isolated(TuneFixture.Land(c, "15000*12"), loaded);
    }

    [Fact]
    public void Confirmed_fault_survives_a_long_run_of_unrelated_trials_but_respects_explicit_history_deletion()
    {
        var c = TuneFixture.Card();
        var fault = new DataPoint(Now, "demo", Experiment.Crash, 1,
            $"auto_tune core confirm {TuningHistory.Binding(c, null)}", null, null, c.Encoded, CrashUv: 950_000);
        Experiment.Append(Data, fault);
        File.AppendAllLines(Data, Enumerable.Repeat(JsonSerializer.Serialize(fault with { Outcome = Experiment.Survived }), 1001));
        Assert.True(Assert.Single(TuningHistory.Read(c, Data, null)).Applies);
        Experiment.DeletePoint(Data, fault);
        Assert.Empty(TuningHistory.Read(c, Data, null));
    }

    [Fact]
    public void Preview_generation_stamps_require_an_exact_match_and_a_whole_token()
    {
        var c = TuneFixture.Card();
        var daily = new DailyProfile([new(VfWrites.Kind, VfWrites.CoreKey, c.Encoded)], Now.AddHours(-1));
        string old = ProfileSnapshot.Fingerprint(JsonSerializer.Serialize(new
        {
            c.Id, c.Vbios, c.Driver, c.Limits, c.MinUv, c.MaxUv, c.MemoryKhz, c.Xbar, c.Sys,
            c.Encoded, c.Layout, c.Mode, c.Mask, axis = c.Points.Select(p => new { p.VoltageUv, p.ReferenceVoltageUv }),
            daily.KeptAt, daily.Suspended,
        }), daily.Writes);
        var fault = new DataPoint(Now, "demo", Experiment.Crash, 1, $"auto_tune core confirm {old}",
            null, null, c.Encoded, CrashUv: 950_000);
        Experiment.Append(Data, fault);
        Experiment.Append(Data, fault with { At = Now.AddSeconds(1), Change = $"auto_tune game bad-{old}" });
        Assert.Single(TuningHistory.Read(c, Data, daily), f => f.Applies);
        var reload = daily with { KeptAt = Now.AddMinutes(1) };
        Assert.DoesNotContain(TuningHistory.Read(c, Data, reload), f => f.Applies);
        daily.Save(DailyProfile.PathBeside(Data));
        reload.Save(DailyProfile.PathBeside(Data));
        Assert.Single(TuningHistory.Read(c, Data, reload), f => f.Applies);
        Assert.DoesNotContain(TuningHistory.Read(c with { Driver = "other" }, Data, reload), f => f.Applies);
        Assert.DoesNotContain(TuningHistory.Read(c, Data, reload with { Writes = [] }), f => f.Applies);
    }

    [Theory]
    [InlineData(80, 80, true)]
    [InlineData(80, 40, false)]
    [InlineData(20, 20, false)]
    public void No_voltage_requires_a_dominant_recent_trial_window(int count, int timeAtPoint, bool usable)
    {
        var c = TuneFixture.Card();
        var d = new DataPoint(Now, "g", Experiment.Crash, 1, "whole curve written", 960_000, 2100, c.Encoded, TrialAt: Now.AddMinutes(-1));
        var data = Enumerable.Range(0, count).Select(i => new VfObservation(Now.AddMilliseconds(250 * (i - count)),
            i < timeAtPoint ? 950_000u : 965_000u, 2205, VfSource.Lightweight)).ToArray();
        VfHistoryStore.Append(VfHistoryFile.DirBeside(Data), data);
        var located = TuningHistory.Locate(d, c, Data);
        Assert.Equal(usable, located != null);
        if (usable) Assert.Equal(5, located!.Value.Point.Index);
        Assert.Null(TuningHistory.Locate(d with { At = Now.AddMinutes(2) }, c, Data));
    }

    [Fact]
    public void History_keeps_the_rail_even_when_two_voltages_share_a_nearest_curve_index()
    {
        var card = TuneFixture.Card();
        var d = new DataPoint(Now, "g", Experiment.Crash, 1, "whole curve written", 960_000, 2100,
            card.Encoded, TrialAt: Now.AddMinutes(-1));
        var data = Enumerable.Range(0, 80).Select(i => new VfObservation(Now.AddMilliseconds(250 * (i - 80)),
            i < 40 ? 950_000u : 951_000u, 2205, VfSource.Lightweight)).ToArray();
        VfHistoryStore.Append(VfHistoryFile.DirBeside(Data), data);
        Assert.Null(TuningHistory.Locate(d, card, Data));
        var second = d with { TrialAt = Now, At = Now.AddSeconds(20) };
        VfHistoryStore.Append(VfHistoryFile.DirBeside(Data), data.Select(o => o with
            { At = o.At.AddSeconds(20), Uv = 951_000u }).ToArray());
        Experiment.Append(Data, second);
        var found = Assert.Single(TuningHistory.Read(card, Data, null));
        Assert.Equal(5, found.Point);
        Assert.Equal(951_000u, found.Uv);
        Assert.Equal(951_250u, (TuneFixture.Sample(Now, 951) with { CoreUv = 951_250 }).MeasuredUv);
    }

    [Fact]
    public void Mcp_job_file_round_trips_to_the_lab()
    {
        var c = TuneFixture.Card();
        var spec = new AutoTuneSpec(c, TuneFixture.Pci, new("render", 4, 2), Now, TuningHistory.Binding(c, null), []);
        var encoded = JsonSerializer.Serialize(spec, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
        var decoded = JsonSerializer.Deserialize<AutoTuneSpec>(encoded, LabJson.Options)!;
        decoded.Validate();
        c.Verify(decoded.Card, c.Encoded, null, null);
        Assert.Equal(spec.Options, decoded.Options);
        Assert.Equal(spec.Session, decoded.Session);
    }

    [Fact]
    public void Invalid_request_cannot_change_step_or_omit_limits()
    {
        var o = new AutoTuneOptions();
        foreach (var bad in new[] { o with { MaxCrashes = 0 }, o with { MaxGainMhz = -1 }, o with { DomainGainMhz = -1 },
            o with { MaxTempC = 0 }, o with { GameMinutes = 0 }, o with { GameProcess = @"C:\play.exe" }, o with { StepKhz = 8000 } })
            Assert.Throws<ArgumentException>(bad.Validate);
    }
}

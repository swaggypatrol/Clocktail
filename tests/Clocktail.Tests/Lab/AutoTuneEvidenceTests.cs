using Clocktail.Domain.Profiles;
using Clocktail.Lab;

namespace Clocktail.Tests.Lab;

public class AutoTuneEvidenceTests
{
    private static readonly DateTimeOffset T = TuneFixture.Now;

    [Theory]
    [InlineData("0x7b", "Game.exe", 123, 0, true)]
    [InlineData("123", "game.exe", 123, 0, true)]
    [InlineData("0x7b", "game.exe", 124, 0, false)]
    [InlineData("0x7b", "game.exe", 123, 1, false)]
    [InlineData("0x7b", "launcher.exe", 123, 0, false)]
    public void Fault_needs_the_same_executable_pid_and_time_window(string pid, string name, int actual, int delay, bool match)
    {
        string xml = $"""
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
            <System><Provider Name="Application Error"/><EventID>1000</EventID><TimeCreated SystemTime="{T:O}"/></System>
            <EventData><Data Name="AppName">{name}</Data><Data Name="ProcessId">{pid}</Data></EventData></Event>
            """;
        bool Matches(string e) => ObservedGame.MatchesFault(e, "game", actual, T.AddSeconds(delay));
        Assert.Equal(match, Matches(xml));
        Assert.False(Matches(xml.Replace("1000", "1001")));
        Assert.False(Matches(xml.Replace("Application Error", "Display")));
        Assert.False(Matches("not an event"));
    }

    [Fact]
    public void A_nearby_voltage_or_dropped_clock_cannot_clear_a_failed_point_or_an_intermediate_rail()
    {
        var e = new GameExposure(TuneFixture.Card(), [5], T, 3, [951_000]);
        void Add(int n, uint mv, uint? readback, uint mhz = 2205)
        {
            var samples = Enumerable.Range(1, 4).Select(i => TuneFixture.Sample(T.AddSeconds(n - 1 + i / 4.0), mv)
                with { EffectiveKhz = readback, ClockMhz = mhz });
            e.Observe(samples, true, T.AddSeconds(n));
        }
        Add(1, 950, 2_205_000, 1800);
        Add(2, 950, null);
        Add(3, 951, null, 1300);
        Assert.Equal(0, e.RevisitedByPoint[5]);
        Assert.Equal(0, e.RevisitedByRailUv[951_000]);
        Add(4, 951, null);
        Assert.Equal(0.75, e.RevisitedByRailUv[951_000]);
        Assert.False(e.Passed(3, T.AddSeconds(4)));
        Add(5, 950, 2_205_000);
        Assert.Equal(0.75, e.RevisitedByPoint[5]);
        Assert.True(e.Passed(3, T.AddSeconds(5)));
    }

    [Fact]
    public void Game_coverage_counts_only_adjacent_loaded_foreground_samples_and_requires_the_failed_voltage()
    {
        var e = new GameExposure(TuneFixture.Card(), [5], T, 3);
        FlightSample[] Second(int n, uint mv) =>
            [.. Enumerable.Range(1, 4).Select(i => TuneFixture.Sample(T.AddSeconds(n - 1 + i / 4.0), mv))];
        void Add(int n, uint mv, bool front = true) => e.Observe(Second(n, mv), front, T.AddSeconds(n));
        Add(1, 935); // below the working band
        Add(2, 950, false);
        Assert.Equal(0, e.Loaded);
        Add(3, 960);
        Add(3, 960); // same ring again
        Add(4, 960);
        Assert.Equal(1.75, e.Loaded);
        Assert.False(e.Passed(1, T.AddSeconds(4)));
        Add(9, 950); // gap
        Assert.Equal(0.75, e.Revisited);
        Assert.Equal(2.5, e.Loaded);
        Assert.True(e.Passed(2, T.AddSeconds(9)));
        Assert.False(e.Passed(2, T.AddSeconds(11)));
        e.Observe(Second(10, 950), true, T.AddSeconds(15)); // stale ring
        Assert.Equal(2.5, e.Loaded);
        Add(16, 950, false);
        Assert.False(e.Passed(2, T.AddSeconds(16)));
    }

    [Fact]
    public void The_manual_crash_sample_belongs_to_this_trial_before_the_hang_and_the_power_drop()
    {
        var good = TuneFixture.Sample(T.AddSeconds(2));
        var lettingGo = good with { At = T.AddSeconds(3), CoreMv = 980, ClockMhz = 2300, Watts = 250 };
        var tail = Enumerable.Range(4, 8).Select(i => good with { At = T.AddSeconds(i), CoreMv = 990, ClockMhz = 2355, Watts = 115 });
        FlightSample[] samples = [good, lettingGo, .. tail];
        Assert.Equal(good, FlightRecorder.LastLoaded(samples, T, T.AddSeconds(11)));
        Assert.Null(FlightRecorder.LastLoaded([good], T.AddSeconds(3), T.AddSeconds(4)));
        Assert.Null(FlightRecorder.LastLoaded([good], T, T.AddSeconds(20)));
        Assert.Null(FlightRecorder.LastLoaded([good with { UtilPercent = 5 }], T, T.AddSeconds(3)));
    }

    [Fact]
    public void Phase_medians_clip_idle_unresponsive_duplicate_and_out_of_phase_samples()
    {
        var phase = new PhaseResult { Kind = LabPhase.L2, StartedUtc = T.UtcDateTime, FinishedUtc = T.AddSeconds(4).UtcDateTime };
        var live = Enumerable.Range(0, 6).Select(i => TuneFixture.Sample(T.AddSeconds(i / 2.0)) with
        {
            XbarKhz = (uint)(2_100_000 + i * 2_000), SysKhz = i > 2 ? null : 1_800_000u,
        }).ToList();
        FlightSample[] samples = [.. live, .. live, TuneFixture.Sample(T.AddSeconds(-1)), TuneFixture.Sample(T.AddSeconds(4)),
            TuneFixture.Sample(T.AddSeconds(3)) with { UtilPercent = 1 }, TuneFixture.Sample(T.AddSeconds(3.25)) with { ReadMs = 1000 }];
        var m = LoadClocks.During(phase, samples)!;
        Assert.Equal(6, m.Samples);
        Assert.InRange(m.XbarMhz!.Value, 2104, 2106);
        Assert.Null(m.SysMhz);
        Assert.Equal(6, m.VoltagesMv[950]);
        Assert.Null(LoadClocks.During(phase, live.Take(3)));
    }

    [Fact]
    public void A_domain_must_move_in_both_pairs_and_a_sys_gain_may_appear_in_dram_only()
    {
        UncoreSetting a = new(0, 0, 0, 0, 0), s = a with { SysMhz = 30 }, x = a with { XbarMhz = 30 };
        UncoreRun baseRun = new(LabResult.Pass, 4000, 1500, 2900, 70, false, null, 0, 2200, 1800, 24);
        var b = baseRun with { DramGbps = 1520, SysMhz = 1830 };
        Judgement Judge(UncoreSetting candidate, UncoreRun first, UncoreRun second) =>
            UncoreSearch.Judge(baseRun, first, second, baseRun, a, candidate);
        Assert.Equal(Comparison.Better, Judge(s, b, b).Outcome);
        Assert.Equal(Comparison.NoClock, Judge(s, b, b with { SysMhz = 1800 }).Veto);
        Assert.Equal(Comparison.Unjudged, Judge(s, b, b with { SysMhz = null }).Outcome);
        var both = b with { L2Gbps = 4080 };
        Assert.Equal(Comparison.NoClock, Judge(x, both, both).Veto);
        Assert.Equal(Comparison.NoClock, Judge(x with { SysMhz = 30 }, both, both).Veto);
        both = both with { XbarMhz = 2230 };
        Assert.Equal(Comparison.Better, Judge(x with { SysMhz = 30 }, both, both).Outcome);
        var noise = both with { XbarMhz = 2200.2 };
        Assert.Equal(Comparison.NoClock, Judge(x, noise, noise).Veto);
        var bad = b with { L2Gbps = 3900 };
        Assert.Equal(Comparison.NotBetter, Judge(s, bad, bad).Outcome);
    }

    [Fact]
    public void Repeated_candidates_are_skipped_except_for_the_independent_confirmation()
    {
        UncoreSetting a = new(0, 0, 58976, 0), b = a with { XbarMhz = 30 };
        int calls = 0;
        var search = new UncoreSearch(new("id", "pci", "curve", a), (stage, before, after) =>
        {
            calls++;
            Assert.Equal(a, before);
            Assert.Equal(b, after);
            return new(stage, before, after, Comparison.Better, "gain", 2, 0, 0, []);
        }, () => false);
        search.RunList([a, b, b, a, b]);
        Assert.Equal(1, calls);
        Assert.Equal("confirm", search.Confirm()?.Stage);
        Assert.Equal(2, calls);
    }
}

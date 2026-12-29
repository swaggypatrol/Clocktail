using Clocktail.Domain.Fps;
using Clocktail.Domain.Lab;
using Clocktail.Lab;

namespace Clocktail.Tests.Lab;

internal static class GameFrames
{
    public const string Header = "Application,ProcessID,SwapChainAddress,PresentRuntime,SyncInterval,AllowsTearing,PresentMode,FrameType,TimeInQPC,MsBetweenPresents,MsBetweenDisplayChange,MsGPUBusy";

    public static IEnumerable<string> Csv(int pid, long start, long hz, Func<int, double> interval,
        double busy = 0.92, int seconds = GameBenchmark.PlaySeconds)
    {
        yield return Header;
        double at = 0;
        for (int i = 1; at < seconds * 1000; i++)
        {
            double ms = interval(i);
            at += ms;
            long tick = start + (long)Math.Round(at * hz / 1000);
            yield return FormattableString.Invariant($"demo.exe,{pid},0x12,DXGI,0,1,Flip,Application,{tick},{ms:F4},{ms:F4},{ms * busy:F4}");
        }
    }

    public static RenderLoad[] Loads(double clock = 2205) => [.. Enumerable.Repeat(new RenderLoad(clock, 2100, 1800, 65, 360, 48), GameBenchmark.BlockCount)];
}

public class GameBenchmarkTests
{
    private const int Pid = 445, Hz = 10_000_000;
    private const long Start = 1_352_786_330_240;
    private static GameTrace Read(IEnumerable<string> rows, string trial = "a", double core = 2205) =>
        GameBenchmark.Read(rows, trial, "Demo.EXE", Pid, Start, Hz, GameFrames.Loads(core));
    private static GameTrace Run(double ms = 10, bool other = false, double busy = 0.92, double? clock = null) =>
        Read(GameFrames.Csv(Pid, Start, Hz, _ => ms, busy), other ? "b" : "a", clock ?? (other ? 2250 : 2205));

    private static GameTrace Pass(int index, double ms, double clock) =>
        Run(ms, clock: clock) with { StartQpc = Start + index * 100L * Hz, TrialId = $"pass-{index}" };

    [Fact]
    public void A_persistent_warmup_gain_collapses_against_the_restored_reference()
    {
        var a = Pass(0, 10, 3000);
        var b = Pass(1, 9.85, 3030);
        var control = Pass(2, 9.85, 3000);
        GameChanges changes = new(true, false, false);
        Assert.Equal(GameDecision.Win, GameBenchmark.Compare(a, b, changes).Verdict);
        Assert.Equal(GameDecision.Pending, GameBenchmark.CrossCheck(a, b, changes).Verdict);
        var result = GameBenchmark.CrossCheck(a, b, changes, control);
        Assert.Equal(GameDecision.Tie, result.Verdict);
        Assert.Equal(0, result.AvgGainPct);
        Assert.NotEqual(GameDecision.Win, GameBenchmark.CrossCheck(a, b, changes, control, Pass(3, 9.7, 3030)).Verdict);
    }

    [Fact]
    public void A_crossover_requires_four_fresh_nonoverlapping_runs_and_reports_worst_pair_gains()
    {
        var a = Pass(0, 10, 3000);
        var b = Pass(1, 9.75, 3060);
        var control = Pass(2, 9.97, 3000);
        var repeat = Pass(3, 9.83, 3060);
        GameChanges changes = new(true, false, false);
        Assert.Equal(GameDecision.Pending, GameBenchmark.CrossCheck(a, b, changes, control).Verdict);
        var result = GameBenchmark.CrossCheck(a, b, changes, control, repeat);
        Assert.Equal(GameDecision.Win, result.Verdict);
        Assert.True(result.Speed);
        Assert.Equal(GameBenchmark.Compare(control, repeat, changes).AvgGainPct, result.AvgGainPct);
        // With 9.75 ms in B1, 9.85 ms in B2 crosses the 1% repeatability limit.
        var outside = GameBenchmark.CrossCheck(a, b, changes, control, Pass(3, 9.85, 3060));
        Assert.Equal(GameDecision.Unknown, outside.Verdict);
        Assert.Contains("candidate drifted", outside.Reason);
        foreach (var invalid in new[] { b, repeat with { TrialId = a.TrialId }, repeat with { Frequency = Hz + 1 },
            repeat with { StartQpc = control.StartQpc + 71L * Hz }, repeat with { Mode = "different" } })
            Assert.Equal(GameDecision.Unknown, GameBenchmark.CrossCheck(a, b, changes, control, invalid).Verdict);
        Assert.Equal(GameDecision.Unknown, GameBenchmark.CrossCheck(a, b, changes, null, repeat).Verdict);
        Assert.Equal(GameDecision.Unknown, GameBenchmark.CrossCheck(a, b, changes, Pass(2, 10.12, 3000), repeat).Verdict);
        Assert.NotEqual(GameDecision.Win, GameBenchmark.CrossCheck(a, b, changes, control, Pass(3, 10, 3060)).Verdict);
    }

    [Fact]
    public void Comparable_pairs_must_also_clear_candidate_drift_and_scene_variation()
    {
        var a = Pass(0, 10, 3000);
        var b = Pass(1, 9.72, 3075);
        var control = Pass(2, 10, 3000);
        var repeat = Pass(3, 9.88, 3075);
        GameChanges changes = new(true, false, false);
        Assert.Equal(GameDecision.Win, GameBenchmark.Compare(a, repeat, changes).Verdict);
        var drift = GameBenchmark.CrossCheck(a, b, changes, control, repeat);
        Assert.Equal(GameDecision.Unknown, drift.Verdict);
        Assert.Contains("candidate drifted", drift.Reason);

        // Two faster segments in each half are insufficient when the third is flat.
        var burst = Read(GameFrames.Csv(Pid, Start, Hz, i => i % 3640 < 2440 ? 9.82 : 10), "burst", 3075)
            with { StartQpc = b.StartQpc };
        Assert.Equal(GameDecision.Win, GameBenchmark.Compare(a, burst, changes).Verdict);
        var result = GameBenchmark.CrossCheck(a, burst, changes, control,
            burst with { TrialId = "repeat", StartQpc = repeat.StartQpc });
        Assert.Equal(GameDecision.Tie, result.Verdict);
        Assert.Contains("scene variation", result.Reason);
    }

    [Fact]
    public void Speed_and_pacing_must_not_trade_places_between_candidate_runs()
    {
        var a = Read(GameFrames.Csv(Pid, Start, Hz, i => i % 40 == 0 ? 13.9 : 9.9));
        var b = Read(GameFrames.Csv(Pid, Start, Hz, i => i % 40 == 0 ? 13.9 : 9.7), "b", 2250)
            with { StartQpc = Start + 100L * Hz };
        var control = a with { TrialId = "a2", StartQpc = Start + 200L * Hz };
        var repeat = Pass(3, 10, 2250);
        Assert.True(GameBenchmark.Compare(a, b).Speed);
        Assert.False(GameBenchmark.Compare(a, b).Pacing);
        Assert.True(GameBenchmark.Compare(a, repeat).Pacing);
        Assert.Equal(GameDecision.Tie, GameBenchmark.CrossCheck(a, b, new(true, false, false), control, repeat).Verdict);
    }

    [Fact]
    public void Game_search_defaults_to_comparison_but_checks_and_repairs_can_run_without_it()
    {
        Assert.True(new AutoTuneOptions("demo").CompareFrames);
        Assert.False(new AutoTuneOptions().CompareFrames);
        Assert.False(new AutoTuneOptions("demo", CompareGame: false).CompareFrames);
        Assert.False(new AutoTuneOptions("demo", MaxGainMhz: 0, DomainGainMhz: 0).CompareFrames);
        Assert.Throws<ArgumentException>(new AutoTuneOptions(CompareGame: true).Validate);
        Assert.Throws<ArgumentException>(new AutoTuneOptions("demo", MaxGainMhz: 0, DomainGainMhz: 0, CompareGame: true).Validate);
    }

    [Fact]
    public void Time_and_identity_select_the_first_two_complete_intervals()
    {
        var data = GameFrames.Csv(Pid, Start - 4L * Hz, Hz, _ => 10, seconds: 90);
        var trace = Read(data.Take(1).Concat(GameFrames.Csv(991, Start, Hz, _ => 3).Skip(1)).Concat(data.Skip(1)));
        Assert.Equal(7200, trace.Total.Frames.Frames);
        Assert.Equal(100, trace.Total.Frames.DisplayedFps);
        Assert.Equal(92, trace.Total.BusyPct, 5);
        Assert.Equal(6, trace.Blocks.Length);
        Assert.All(trace.Blocks, b => Assert.Equal(1200, b.Frames.Frames));
        var gain = GameBenchmark.Compare(trace, Run(9.8, true));
        Assert.Equal(GameDecision.Win, gain.Verdict);
        Assert.Equal(2, gain.AvgGainPct);
        Assert.All(gain.BlockGainsPct, pct => Assert.Equal(2, pct));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("missing")]
    [InlineData("other pid")]
    [InlineData("two chains")]
    [InlineData("bad time")]
    [InlineData("mode")]
    [InlineData("generated")]
    [InlineData("repeated")]
    [InlineData("no clock")]
    [InlineData("display")]
    [InlineData("busy")]
    [InlineData("duplicate column")]
    [InlineData("old csv")]
    public void Ambiguous_or_incomplete_measurements_are_not_usable(string issue)
    {
        var rows = GameFrames.Csv(Pid, Start, Hz, _ => 10).ToArray();
        var fixture = issue switch
        {
            "short" => rows.Take(3500),
            "missing" => rows.Where((_, i) => i != 2045),
            "other pid" => rows.Select(r => r.Replace(",445,", ",245,")),
            "two chains" => rows.Select((r, i) => i % 2 == 0 ? r : r.Replace(",0x12,", ",0x13,")),
            "bad time" => rows.Select((r, i) => i == 25 ? rows[24] : r),
            "mode" => rows.Select((r, i) => i < 50 ? r : r.Replace(",Flip,", ",Copy,")),
            "generated" => rows.Select(r => r.Replace(",Application,", ",Intel_XeSS_FG,")),
            "repeated" => rows.Select(r => r.Replace(",Application,", ",Repeated,")),
            "no clock" => rows.Select(r => r.Replace("TimeInQPC", "TimeInSeconds")),
            "old csv" => rows.Select(r => r.Replace("TimeInQPC", "TimeInMs")),
            "display" => rows.Select(r => r.Replace(",10.0000,9.2000", ",NA,9.2000")),
            "busy" => rows.Select(r => r.Replace(",9.2000", ",NA")),
            "duplicate column" => rows.Select(r => r.Replace("Application,ProcessID", "ProcessID,ProcessID")),
            _ => throw new ArgumentException(issue),
        };
        Assert.Throws<InvalidDataException>(() => Read(fixture));
    }

    [Fact]
    public void Stalls_remain_in_the_tail_when_average_frame_rate_looks_faster()
    {
        var b = Read(GameFrames.Csv(Pid, Start, Hz, i => i % 600 == 0 ? 90 : 9.6), "b", 2250);
        var decision = GameBenchmark.Compare(Run(), b);
        Assert.True(decision.AvgGainPct > 1);
        Assert.True(b.Total.Hitches > 0 && b.Total.WorstMs == 90);
        Assert.Equal(GameDecision.Loss, decision.Verdict);
    }

    [Fact]
    public void Alternating_short_and_long_frames_cannot_win_even_if_frame_type_is_reported_as_application()
    {
        var a = Read(GameFrames.Csv(Pid, Start, Hz, i => i % 2 == 0 ? 19.5 : 0.5));
        var b = Read(GameFrames.Csv(Pid, Start, Hz, i => i % 2 == 0 ? 19 : 0.5), "b", 2250);
        Assert.Equal(100, a.Total.AlternatingPct);
        Assert.Contains("short/long", GameBenchmark.BaselineIssue(a));
        Assert.Equal(GameDecision.Unknown, GameBenchmark.Compare(a, b).Verdict);
        Assert.Equal(GameDecision.Unknown, GameBenchmark.Compare(Run(), b).Verdict);
    }

    [Fact]
    public void A_display_only_hitch_cannot_hide_behind_fast_application_frames()
    {
        var rows = GameFrames.Csv(Pid, Start, Hz, _ => 9.8).Select((row, i) =>
            i == 350 ? row.Replace(",9.8000,9.8000,", ",9.8000,39.8000,") : row);
        var b = Read(rows, "b", 2250);
        Assert.Equal(9.8, b.Total.WorstMs);
        Assert.Equal(39.8, b.Total.WorstDisplayMs);
        Assert.True(b.Total.DisplayLow1 > 97);
        Assert.True(b.Total.DisplayLow01 < 90);
        Assert.Equal(GameDecision.Loss, GameBenchmark.Compare(Run(), b).Verdict);
    }

    [Fact]
    public void Stronger_lows_can_win_without_a_faster_average()
    {
        var a = Read(GameFrames.Csv(Pid, Start, Hz, i => i % 40 == 0 ? 13.9 : 9.9));
        var d = GameBenchmark.Compare(a, Run(10, true));
        Assert.Equal(GameDecision.Win, d.Verdict);
        Assert.Equal(0, d.AvgGainPct);
        Assert.True(d.Low1GainPct > 30);
    }

    [Fact]
    public void Reject_cpu_limits_different_work_reused_trial_and_unrealized_gains()
    {
        var a = Run();
        var b = Run(9.8, true);
        Assert.NotNull(GameBenchmark.BaselineIssue(Run(busy: 0.45)));
        Assert.Equal(GameDecision.Unknown, GameBenchmark.Compare(a, Run(9.8, true, 0.80)).Verdict);
        Assert.Equal(GameDecision.Unknown, GameBenchmark.Compare(a, b with { Mode = "another presentation path" }).Verdict);
        Assert.Equal(GameDecision.Unknown, GameBenchmark.Compare(a, a).Verdict);
        Assert.Equal(GameDecision.Unknown, GameBenchmark.Compare(a, Run(9.8, true, clock: 2205)).Verdict);
        Assert.Equal(GameDecision.Unknown, GameBenchmark.Compare(a, Run(9.6, true, clock: 2220)).Verdict);
        Assert.Equal(GameDecision.Tie, GameBenchmark.Compare(a, b, new(true, true, false)).Verdict);
        Assert.Equal(GameDecision.Tie, GameBenchmark.Compare(a, b, new(false, false, true)).Verdict);
        Assert.Equal(GameDecision.Tie, GameBenchmark.Compare(a, Run(9.96, true)).Verdict);
    }

    [Fact]
    public void A_gain_in_only_the_first_half_cannot_win_on_the_full_average()
    {
        var b = Read(GameFrames.Csv(Pid, Start, Hz, i => i <= 3700 ? 9.75 : 10), "b", 2265);
        var d = GameBenchmark.Compare(Run(), b);
        Assert.True(d.AvgGainPct >= 1);
        Assert.NotEqual(GameDecision.Win, d.Verdict);
        var clocks = Run(9.8, true);
        for (int i = 3; i < clocks.Blocks.Length; i++)
            clocks.Blocks[i] = clocks.Blocks[i] with { Load = clocks.Blocks[i].Load with { CoreMhz = 2205 } };
        Assert.Equal(GameDecision.Unknown, GameBenchmark.Compare(Run(), clocks).Verdict);
    }

    [Fact]
    public void Game_capture_restarts_warmup_on_a_gap_and_rejects_wall_clock_drift()
    {
        var at = TuneFixture.Now;
        var window = new GameFrameWindow(at, Start, Hz);
        void Feed(int start, int end)
        {
            for (int i = start * 4; i < end * 4; i++)
                window.Add(TuneFixture.Sample(at.AddMilliseconds(250 * i)), TuneFixture.Sample(at.AddMilliseconds(250 * (i + 1))));
        }
        Feed(0, 30);
        Feed(32, 55);
        Assert.False(window.Complete);
        Assert.Equal(18, window.PlayedSeconds);
        Feed(55, 110);
        Assert.True(window.Complete);
        Assert.Equal(Start + 37L * Hz, window.StartQpc);
        Assert.False(window.Ready(at.AddSeconds(110), Start + 110L * Hz));
        Assert.True(window.Ready(at.AddSeconds(111), Start + 111L * Hz));
        Assert.All(window.Loads(), l => Assert.Equal(48, l.Samples));
        Assert.Throws<InvalidDataException>(() => window.Ready(at.AddSeconds(112), Start + 111L * Hz));
        Assert.Throws<InvalidDataException>(() => window.Ready(at.AddSeconds(180), Start + 180L * Hz));
    }
}

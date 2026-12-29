using System.Diagnostics;
using System.Text.Json;
using Clocktail.Domain.Broker;
using Clocktail.Domain.Clocks;
using Clocktail.Domain.Fps;
using Clocktail.Domain.Game;
using Clocktail.Domain.Lab;
using Clocktail.Domain.Profiles;
using Clocktail.Domain.Vf;
using Clocktail.Lab;
using Clocktail.Lab.Game;

namespace Clocktail.Tests.Lab;

/// <summary>Run the actual job logic with a virtual clock, measured load, game and recoverable service.</summary>
public class AutoTuneWorkflowTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("clocktail-auto-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class Token(Action? drop = null) : IDisposable
    {
        private bool _done;
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            drop?.Invoke();
        }
    }

    private sealed class Rig(AutoTuneSpec input, string dir) : AutoTuneJob(input, dir, "unused")
    {
        private readonly AutoTuneSpec spec = input;
        public readonly List<ExperimentTrial> Writes = [];
        public readonly List<DataPoint> Points = [];
        public Experiment Session = new("test", null, input.Session, CrashBudget: input.Options.MaxCrashes);
        public TuningCard Card = input.Card;
        public int GameFailures, GameTrials, Closed, Marked, Restores, Measurements;
        public int Captures, FrameStops, WarmMeasurement;
        public int QuakeRuns;
        public string? QuakeProblem;

        protected override QuakeCheck RunQuake(ExperimentTrial trial, Action<QuakeCheck> progress)
        {
            Assert.False(_lease);
            Assert.Equal(Session.Trial, trial);
            Assert.Equal(LabResult.Pass, Status.Runs.Last().OracleVerdict);
            ++QuakeRuns;
            progress(new("running", "demo", 15));
            Assert.Equal(15, Status.QuakeRtx!.Last().Seconds);
            if (QuakeRuns == 1)
            {
                switch (QuakeProblem)
                {
                    case "crash": Crash(); return new("failed", Recorded: true);
                    case "missing": return new("failed", Recorded: true);
                    case "unrecorded": return new("failed");
                    case "short": return new("passed", Seconds: 119);
                    case "setup": return new("inconclusive");
                    case "recovery": return new("inconclusive", RecoveryError: "still running");
                    case "changed": Card = Card with { MemoryKhz = -5000 }; break;
                    case "stop": File.WriteAllText(StopPath, ""); break;
                }
            }
            return new("passed", Seconds: QuakeLocator.AutoSeconds);
        }
        public int JumpMhz, JumpRuns;
        public bool SingleJump, NoRepeatedJumps, MissingSteps;
        public string? Preflight;
        private int _idleChecks;
        public string? Frames;
        private string? _capture;
        private bool _normalExit;
        public int FailMeasurement, ResetMeasurement;
        public bool MissingRecord, WrongPci, Drift, Clamped, MissingLoad, LostAck, MissingClocks, FlatCore, BadRestore;
        public string? GameProblem;
        public bool? BandGains;
        public bool OneVoltage, WrongFrequency, Fleeting, NoOracleWork, PartialOracle, ShortSweep, NoComparison;
        private DateTimeOffset _now = input.Session;
        private DateTimeOffset? _poll;
        private int _inPlay;
        private bool _lease, _reset, _exited;
        private uint GameMv => GameProblem is "multi" or "miss" && (GameTrials == 2 ||
            GameTrials > 2 && (GameProblem == "miss" || _inPlay > 20)) ? 965u : 950u;

        public TuneStatus Status => JsonSerializer.Deserialize<TuneStatus>(File.ReadAllText(StatusPath), LabJson.Options)!;
        protected override IDisposable? ClaimCard() => new Token();
        protected override IDisposable? Hold(Action<string>? log)
        {
            Assert.False(_lease);
            _lease = true;
            return new Token(() =>
            {
                _lease = false;
                if (_reset && !MissingRecord) Crash();
                _reset = false;
            });
        }
        protected override Timer Heartbeat() => new(_ => { }, null, Timeout.Infinite, Timeout.Infinite);
        protected override void Settle() { }
        protected override int? CountResets(DateTime since) => _reset ? 1 : 0;
        protected override DateTimeOffset GameNow => _now;
        protected override long GameCounter => (long)((_now - spec.Session).TotalSeconds + 100) * Stopwatch.Frequency;
        protected override void WaitOneSecond() => _now = _now.AddSeconds(1);
        protected override ObservedGame? FindGame(string name)
        {
            if (GameProblem == "already open") return new(456, spec.Session.AddDays(-1), true);
            if (_exited || Session.Trial == null || !Session.Trial.Change.StartsWith("auto_tune game ")) return null;
            if (Frames == "restart" && GameTrials > 1 && _inPlay >= 55) return new(123 + GameTrials, _now, true);
            return new(123 + GameTrials, Session.Trial.At, true);
        }
        protected override bool FaultEvent(string name, ObservedGame game, DateTimeOffset since) =>
            GameProblem != "exit" && !_normalExit && _exited && game.Pid == 123 + GameTrials;

        private void Crash()
        {
            Points.Add(Session.Point(Experiment.Crash, _now, crashUv: GameProblem == "foreign voltage" ? 965_000u : GameMv * 1000)!);
            Closed++;
            Session = Session with { Trial = null };
            Card = BadRestore ? spec.Card with { MemoryKhz = -100_000 } : spec.Card;
        }

        private static BrokerResponse Ok(object value) => new(true, Result: JsonSerializer.SerializeToElement(value));
        protected override BrokerResponse? Send(BrokerRequest req)
        {
            switch (req.Kind)
            {
                case "show": return Ok(new { experiment = Session, points = Points });
                case "tuning-state": return Ok(Card);
                case "try":
                    Assert.True(_lease);
                    Assert.True(Closed < spec.Options.MaxCrashes);
                    var a = JsonSerializer.Deserialize<JsonElement>(req.Value!);
                    Assert.Equal(spec.Session, a.GetProperty("expected_session").GetDateTimeOffset());
                    Assert.Equal(Session.Trial?.Id ?? "", a.GetProperty("expected_trial").GetString());
                    Assert.All(a.EnumerateObject(), p => Assert.Contains(p.Name, new[] { "curve", "change", "keep_curve",
                        "expected_session", "expected_trial", "xbar_khz", "writes" }));
                    var curve = a.GetProperty("curve").GetString()!;
                    Assert.Equal(Card.Encoded == curve, a.GetProperty("keep_curve").GetBoolean());
                    Card = TuneFixture.Land(Card, curve);
                    if (a.TryGetProperty("xbar_khz", out var x))
                        Card = Card with { Xbar = Card.Xbar! with { OffsetKhz = x.GetInt32() } };
                    if (a.TryGetProperty("writes", out var writes))
                    {
                        var w = Assert.Single(writes.EnumerateArray());
                        Assert.Equal(ClockDomainOffsets.Kind, w.GetProperty("kind").GetString());
                        Assert.Equal(ClockDomainOffsets.Key(ClockDomainId.Sys), w.GetProperty("key").GetString());
                        Card = Card with { Sys = Card.Sys! with { OffsetKhz = int.Parse(w.GetProperty("value").GetString()!) } };
                    }
                    _now = _now.AddSeconds(1);
                    var trial = new ExperimentTrial(_now, curve, a.GetProperty("change").GetString()!, null, null,
                        Id: $"trial-{Writes.Count}", JobId: req.Lease);
                    if (trial.Change.StartsWith("auto_tune game "))
                    {
                        _inPlay = 0;
                        _exited = false;
                        _normalExit = false;
                        GameTrials++;
                    }
                    Session = Session with { Trial = trial };
                    Writes.Add(trial);
                    return Ok(new { trial });
                case "crash":
                    Assert.Equal(Session.Trial?.Id, req.Key);
                    if (Session.Trial!.Change.StartsWith("auto_tune game ")) Assert.Equal(_now.AddSeconds(-1), req.GameLoadedAt);
                    Crash();
                    return LostAck ? null : Ok(new { success = true });
                case "stable":
                    Assert.Equal(Session.Trial?.Id, req.Key);
                    Assert.False(_lease);
                    Marked++;
                    Session = Session with { Trial = Session.Trial! with { Marked = true } };
                    return Ok(new { success = true });
                case "trial-start":
                    Assert.Equal(BrokerRequest.OpFps, req.Op);
                    Assert.Equal(Session.Trial!.Id, req.Key);
                    Assert.Equal(Session.Trial.JobId, req.Lease);
                    Assert.Null(_capture);
                    int pid = JsonSerializer.Deserialize<JsonElement>(req.Value!).GetProperty("pid").GetInt32();
                    Assert.Equal(123 + GameTrials, pid);
                    if (Frames == "busy") return new(false, "another capture is active");
                    Captures++;
                    _capture = Path.Combine(JobDir, $"capture-{Captures}.csv");
                    bool reference = Session.Trial.Change.StartsWith("auto_tune game A", StringComparison.Ordinal);
                    double ms = Frames == "warm cache" && GameTrials >= 2 ? 9.85 :
                        Frames == "moving reference" && GameTrials == 3 ? 10.13 :
                        Frames == "second tie" && GameTrials == 4 ? 10 :
                        reference || Frames is "tie" or "bad replay" ? 10 :
                        Frames == "loss" || Frames == "domain loss" && GameTrials == 2 ? 10.25 : 9.8;
                    var data = GameFrames.Csv(pid, GameCounter, Stopwatch.Frequency, _ => ms, Frames == "cpu" ? 0.35 : 0.92, 88);
                    File.WriteAllLines(_capture, Frames == "empty" ? [] : data);
                    return Ok(new { path = _capture });
                case "stop":
                    Assert.Equal(BrokerRequest.OpFps, req.Op);
                    Assert.NotNull(_capture);
                    Assert.Equal(_capture, JsonSerializer.Deserialize<JsonElement>(req.Value!).GetProperty("path").GetString());
                    _capture = null;
                    FrameStops++;
                    return Ok(new { stopped = Frames != "replaced" });
                case "flight":
                    if (_lease || spec.RunQuake && Session.Trial?.Change.Contains(" confirm ") == true)
                    {
                        _idleChecks++;
                        if (Preflight == "stop" && _idleChecks > 1) File.WriteAllText(StopPath, "");
                        double temperature = Preflight switch
                        {
                            "hot" => 85, "cooling" when _idleChecks <= 3 => 79, "stays warm" or "stop" => 80,
                            "before B2" when Measurements == 4 => 85, _ => 60
                        };
                        FlightSample[] idle = Preflight == "missing" ? [] : [TuneFixture.Sample(_now) with
                        {
                            UtilPercent = Preflight == "busy" ? 75u : 3u, TempC = temperature,
                            TempMarginC = Preflight == "margin" ? 2 : Preflight == "no margin" ? null : 16,
                        }];
                        return Ok(new { experiment = Session, samples = idle });
                    }
                    Assert.False(_lease);
                    Assert.Equal("domains", req.Key);
                    bool finalPoll = _poll == _now;
                    _poll = _now;
                    if (++_inPlay == 6)
                    {
                        if (GameProblem == "stop") File.WriteAllText(StopPath, "");
                        else if (GameProblem == "replaced") Session = Session with { Trial = Session.Trial! with { Id = "other" } };
                        else if (GameProblem == "reset" && GameTrials <= GameFailures) Crash();
                        else if (GameProblem == "exit" || GameTrials <= GameFailures || Frames == "candidate crash" && GameTrials == 2
                            || Frames == "control crash" && GameTrials == 3) _exited = true;
                        else if (GameTrials == 3 && Frames == "control stop") File.WriteAllText(StopPath, "");
                        else if (GameTrials == 3 && Frames == "control drift") Card = Card with { MemoryKhz = 5000 };
                    }
                    if (_inPlay == 95 && GameTrials == 4 && Frames == "late crash") _exited = true;
                    if (_inPlay == 95 && GameTrials == 4 && Frames == "late stop") File.WriteAllText(StopPath, "");
                    if (_inPlay == 88 && spec.Options.CompareFrames && Captures > 0 &&
                        Status.Next?.StartsWith("Close demo.exe normally", StringComparison.Ordinal) == true)
                        _normalExit = _exited = true;
                    if (GameProblem == "miss" && _inPlay >= 72) File.WriteAllText(StopPath, "");
                    uint effective = Card.Points.Single(p => p.VoltageUv == GameMv * 1000).EffectiveKhz;
                    var samples = Enumerable.Range(-3, 4).Select(i => TuneFixture.Sample(_now.AddMilliseconds(i * 250), GameMv) with
                    {
                        ClockMhz = Frames == "flat" ? 2205 : effective / 1000, EffectiveKhz = effective,
                        XbarKhz = (uint)(2_110_000 + (Frames == "domain flat" ? 150_000 : Card.Xbar!.OffsetKhz)),
                        SysKhz = (uint)(1_800_000 + Card.Sys!.OffsetKhz),
                        TempC = GameProblem == "hot" || GameProblem == "brief heat" && i == -1 ? 88 : 65,
                        TempMarginC = GameProblem == "margin" && i == -2 ? 2 : Frames == "warm" && _inPlay == 10 ? 4 : 18,
                        Watts = 350 + i * 4 + _inPlay % 4,
                    }).ToList();
                    if (GameProblem == "lost" || finalPoll && Frames == "final lost") samples.Clear();
                    if (finalPoll && Frames == "final hot") samples[1] = samples[1] with { TempMarginC = 3 };
                    if (finalPoll && Frames == "final idle") samples[^1] = samples[^1] with { UtilPercent = 1 };
                    return Ok(new { experiment = Session, samples });
                case "finish-job":
                    Assert.False(_lease);
                    Restores++;
                    if (Session.Trial?.Id == "other") return Ok(new { skipped = "another trial is in force" });
                    if (BadRestore) return new(false, "restore error");
                    Session = Session with { Trial = null };
                    Card = Frames == "bad replay" ? spec.Card with { MemoryKhz = -15000 } : spec.Card;
                    return Ok(new { success = true });
                case "note": return new(true);
                default: throw new InvalidOperationException($"unexpected broker operation {req.Kind}");
            }
        }

        protected override LabResult Measure(int seconds, string phases, ulong? capMib)
        {
            Assert.True(_lease);
            Measurements++;
            _reset = Measurements == ResetMeasurement;
            bool fault = Measurements == FailMeasurement;
            double core = FlatCore ? 2205 : Card.Points[5].EffectiveKhz / 1000.0;
            double Actual(LabPhase phase)
            {
                if (BandGains is not { } heavy) return core;
                int loadPoint = phase == LabPhase.Burn ? 4 : 8;
                // Raising both ends hits a wall. Only one independent band has headroom.
                return Card.Points[heavy ? 8 : 4].OffsetKhz > 30_000
                    ? spec.Card.Points[loadPoint].EffectiveKhz / 1000.0 : Card.Points[loadPoint].EffectiveKhz / 1000.0;
            }
            double x = (Card.Xbar?.OffsetKhz ?? 0) / 1000.0, sys = (Card.Sys?.OffsetKhz ?? 0) / 1000.0;
            List<SweepLevel> Levels()
            {
                var levels = new List<SweepLevel>();
                while (levels.Count < VfSweep.Steps)
                {
                    var breadth = VfSweep.Next(levels);
                    double freq = core + (breadth == SoloRules.MinBreadth && (!SingleJump || levels.Count == 1) ? JumpMhz : 0);
                    levels.Add(new(breadth, 3, 30, 1, freq, freq + 15, freq, freq, 500 * breadth, true));
                }
                return levels;
            }
            VfStreak[] Samples(LabPhase phase)
            {
                int index = OneVoltage || BandGains == null ? 5 : phase == LabPhase.Burn ? 4 : 8;
                VfStreak Streak(int i, double mhz) => new(Card.Points[i].VoltageUv, (uint)mhz + (WrongFrequency ? 100u : 0),
                    16, 3.75, Fleeting ? 0.5 : 3.75, WrongFrequency ? 0 : 3.75, WrongFrequency || Fleeting ? 0 : 3.75);
                var main = Streak(index, Actual(phase));
                return phase == LabPhase.Sweep && !OneVoltage ? [main, Streak(6, Card.Points[6].EffectiveKhz / 1000.0)] : [main];
            }
            IReadOnlyList<(LabPhase, double)> schedule = phases == "c01" ? [(LabPhase.C01, seconds)] : LabConfig.Parse(phases, seconds);
            if (phases == "leap") JumpRuns++;
            var stages = schedule.Select(p => new PhaseResult
            {
                Kind = p.Item1, Seconds = ShortSweep && p.Item1 == LabPhase.Sweep ? 11 : p.Item2, Completed = true, Held = true, TempMax = 65,
                MinMarginC = WarmMeasurement == Measurements ? 4 : 18,
                Levels = p.Item1 == LabPhase.Sweep && !MissingSteps ? Levels() : null,
                Leaps = 10, Leapt = NoRepeatedJumps ? 1 : 9, ValidCycles = 10,
                HeavyMhz = core, RepeatedMhz = core + JumpMhz,
                Launches = p.Item1 == LabPhase.C01 && NoOracleWork ? 0 : 64,
                ComparedLaunches = NoComparison ? 0 : 50,
                OracleVerified = p.Item1 == LabPhase.C01 && !PartialOracle,
                Gflops = Actual(p.Item1) * 4, PeakMhz = Actual(p.Item1) + 30, SmMhzP50 = Actual(p.Item1),
                Gbps = p.Item1 == LabPhase.L2 ? 4000 + x * 2 + sys * 2 : 1400 + sys,
                Loaded = MissingLoad ? null : new(20, Actual(p.Item1),
                    MissingClocks ? null : 2100 + (Clamped ? 0 : x), MissingClocks ? null : 1800 + (Clamped ? 0 : sys),
                    new Dictionary<uint, int> { [BandGains == null ? 950u : p.Item1 == LabPhase.Burn ? 945u : 965u] = 20 })
                    { Dwell = Samples(p.Item1) },
            }).ToList();
            var start = _now;
            _now = _now.AddSeconds(seconds);
            if (Drift) Card = Card with { MemoryKhz = 100_000 };
            return new("fake", WrongPci ? "0000:04:00.0" : spec.Pci, 1024, 100, start.UtcDateTime, _now.UtcDateTime,
                stages, fault ? LabResult.Fail : LabResult.Pass, fault ? ["simulated mismatch"] : [], 0, 64, 0);
        }
    }

    private Rig Make(int gain = 30, int domains = 0, bool game = false, int budget = 3, bool odd = false, bool repair = false,
        bool? compare = false, bool domainFault = false, int minutes = 1, bool quake = false)
    {
        var card = TuneFixture.Card(odd);
        var o = new AutoTuneOptions(game ? "demo" : null, minutes, budget, gain, domains, CompareGame: compare);
        TuningFault edge = new(TuneFixture.Now.AddDays(-1), 5, 950_000, 2205, 30_000, "game", true, card.Encoded);
        TuningFault[] faults = domainFault ? [edge with { Applies = false, BlocksDomains = true }] : repair ? [edge] : [];
        return new(new(card, TuneFixture.Pci, o, TuneFixture.Now, TuningHistory.Binding(card, null), faults) { RunQuake = quake }, _dir);
    }

    [Theory]
    [InlineData(32768, 6144, 15, false)]
    [InlineData(32768, 6144, 16, true)]
    [InlineData(32768, 8193, 5, true)]
    [InlineData(65536, 8193, 5, true)]
    [InlineData(16384, 4097, 5, true)]
    [InlineData(0, 4097, 0, true)]
    public void Large_idle_desktops_can_keep_cached_memory_but_busy_cards_remain_excluded(int total, int used, int busy, bool shared)
    {
        var r = new LabResult("", "", 0, 0, default, default, [], LabResult.Pass, [], busy, (ulong)used, 2, TotalVramMib: (ulong)total);
        Assert.Equal(shared, r.Shared);
        Assert.True((r with { BusyAfterPct = 11 }).Shared);
        Assert.True((r with { BusyBeforePct = null }).Shared);
    }

    private sealed class OneHotPoll(uint temp, int margin) : ISampler
    {
        private int _count;
        public LabSample Read(double t, int phase) => ++_count == 1
            ? new(t, phase, 200, temp, 2000, 1000, 90, MarginC: margin)
            : new(t, phase, 200, 65, 2000, 1000, 90, MarginC: 15);
        public void Dispose() { }
    }

    [Theory]
    [InlineData(85, 8)]
    [InlineData(80, 2)]
    public void A_single_hot_poll_stays_visible_to_the_demo_runner(int temp, int margin)
    {
        using var sampler = new GameSampler(() => new OneHotPoll((uint)temp, margin), Path.Combine(_dir, "samples"), 85);
        Assert.True(SpinWait.SpinUntil(() => sampler.All().Count >= 2, TimeSpan.FromSeconds(5)));
        Assert.Contains("thermal stop", sampler.Failure);
    }

    [Fact]
    public void Quake_detection_distinguishes_missing_content_from_a_missing_game()
    {
        Assert.Equal("disabled", QuakeLocator.AutoPlan(false, () => throw new Exception()));
        Assert.Equal("not_installed", QuakeLocator.AutoPlan(true, () => null));
        Assert.Equal("needs_setup", QuakeLocator.AutoPlan(true, () => "q2rtx.exe", _ => false));
        Assert.Equal("planned", QuakeLocator.AutoPlan(true, () => "q2rtx.exe", _ => true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Automatic_demo_only_tests_a_confirmed_candidate_and_does_not_claim_performance(bool installed)
    {
        var rig = Make(quake: installed);
        Assert.True(rig.Run() == 0, rig.Status.Why);
        Assert.Equal(installed ? 1 : 0, rig.QuakeRuns);
        Assert.Equal(installed, rig.Status.Result!.QuakeValidated);
        Assert.False(rig.Status.Result.GameValidated);
        Assert.False(rig.Status.Result.PerformanceValidated);
        Assert.Equal(0, rig.Marked);
        if (installed) Assert.Equal(rig.Session.Trial!.Id, Assert.Single(rig.Status.QuakeRtx!).TrialId);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("short")]
    [InlineData("changed")]
    [InlineData("unrecorded")]
    [InlineData("missing")]
    [InlineData("setup")]
    [InlineData("recovery")]
    public void Missing_Quake_evidence_never_recommends_or_lowers_a_curve(string problem)
    {
        var rig = Make(quake: true);
        rig.QuakeProblem = problem;
        rig.Run();
        Assert.Null(rig.Status.Result);
        Assert.Equal(1, rig.QuakeRuns);
        Assert.Empty(rig.Status.Faults);
        if (problem == "recovery")
        {
            Assert.Equal(0, rig.Restores);
            Assert.NotNull(rig.Status.RecoveryError);
        }
        else Assert.Equal(1, rig.Restores);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public void A_bound_Quake_crash_retests_a_reduced_candidate(int domains)
    {
        var rig = Make(quake: true, domains: domains);
        rig.QuakeProblem = "crash";
        Assert.True(rig.Run() == 0, rig.Status.Why);
        Assert.Equal(2, rig.QuakeRuns);
        Assert.Equal(1, rig.Closed);
        Assert.Equal(["failed", "passed"], rig.Status.QuakeRtx!.Select(q => q.State));
        Assert.Equal(domains == 0 ? 22500 : 30000, rig.Status.Result!.DeltaKhz);
        Assert.Equal(150000, rig.Status.Result.XbarOffsetKhz);
        Assert.Equal(0, rig.Status.Result.SysOffsetKhz);
        Assert.Equal(domains > 0, Assert.Single(rig.Status.Faults).BlocksDomains);
    }

    [Fact]
    public void The_automatic_demo_does_not_replace_a_requested_four_pass_comparison()
    {
        var rig = Make(game: true, compare: true, quake: true);
        Assert.True(rig.Run() == 0, rig.Status.Why);
        Assert.Equal(1, rig.QuakeRuns);
        Assert.Equal(4, rig.Captures);
        Assert.True(rig.Status.Result!.QuakeValidated);
        Assert.True(rig.Status.Result.PerformanceValidated);
    }

    [Fact]
    public void An_inconclusive_core_does_not_start_a_game()
    {
        var rig = Make(quake: true);
        rig.PartialOracle = true;
        rig.Run();
        Assert.Null(rig.Status.Result);
        Assert.Equal(0, rig.QuakeRuns);
    }

    [Fact]
    public void Missing_individual_sweep_steps_are_inconclusive_even_with_a_held_flag()
    {
        var rig = Make();
        rig.MissingSteps = true;
        Assert.Equal(1, rig.Run());
        Assert.Null(rig.Status.Result);
        Assert.Equal(LabResult.Inconclusive, Assert.Single(rig.Status.Runs).Verdict);
        Assert.Empty(rig.Status.Faults);
    }

    [Theory]
    [InlineData(128, false, true)]
    [InlineData(90, false, true)]
    [InlineData(89, false, false)]
    [InlineData(128, true, false)]
    public void Only_two_reproducible_transitions_request_a_fast_switching_confirmation(int mhz, bool single, bool needed)
    {
        var rig = Make();
        rig.JumpMhz = mhz;
        rig.SingleJump = single;
        Assert.True(rig.Run() == 0, rig.Status.Why);
        Assert.Equal(needed ? 1 : 0, rig.JumpRuns);
        var final = rig.Status.Runs[^1];
        Assert.Equal(needed ? LabResult.Pass : null, final.Jump?.Verdict);
        Assert.Equal(LabResult.Pass, final.OracleVerdict);
        if (needed) Assert.Equal(9, final.Jump!.Leapt);
    }

    [Fact]
    public void Failed_jump_coverage_is_not_a_crash_or_a_stable_curve()
    {
        var rig = Make();
        rig.JumpMhz = 120;
        rig.NoRepeatedJumps = true;
        Assert.Equal(1, rig.Run());
        Assert.Null(rig.Status.Result);
        Assert.Empty(rig.Status.Faults);
        Assert.Equal(LabResult.Inconclusive, rig.Status.Runs[^1].Jump?.Verdict);
        Assert.Null(rig.Status.Runs[^1].OracleVerdict);
        Assert.Equal(1, rig.Restores);
    }

    [Fact]
    public void A_compute_failure_during_rapid_transitions_lowers_once_and_reconfirms_both_tests()
    {
        var rig = Make();
        rig.JumpMhz = 128;
        rig.FailMeasurement = 4;
        Assert.True(rig.Run() == 0, rig.Status.Why);
        Assert.Equal(2, rig.JumpRuns);
        Assert.Equal(1, rig.Closed);
        Assert.Equal(LabResult.Fail, rig.Status.Runs[^2].Jump?.Verdict);
        Assert.Equal(LabResult.Pass, rig.Status.Runs[^1].Jump?.Verdict);
        Assert.Equal(LabResult.Pass, rig.Status.Runs[^1].OracleVerdict);
        Assert.Equal(22_500, rig.Status.Result!.DeltaKhz);
    }

    [Fact]
    public void A_warm_start_waits_for_actual_cooling_before_writing()
    {
        var rig = Make();
        rig.Preflight = "cooling";
        Assert.True(rig.Run() == 0, rig.Status.Why);
        Assert.Equal(3, rig.Status.CooldownSeconds);
        Assert.Equal(TuneFixture.Now.AddSeconds(4), rig.Writes[0].At);
    }

    [Theory]
    [InlineData("hot")]
    [InlineData("missing")]
    [InlineData("stays warm")]
    [InlineData("margin")]
    [InlineData("busy")]
    [InlineData("stop")]
    public void Waiting_for_safe_temperature_is_bounded_and_cancellable_before_any_write(string reason)
    {
        var rig = Make();
        rig.Preflight = reason;
        rig.Run();
        Assert.Equal(reason == "stop" ? SweepStatus.Stopped : SweepStatus.Failed, rig.Status.State);
        Assert.Empty(rig.Writes);
        Assert.Empty(rig.Status.Faults);
        Assert.Equal(0, rig.Measurements);
        Assert.Equal(0, rig.Restores);
        Assert.InRange(rig.Status.CooldownSeconds, 0, 90);
    }

    [Fact]
    public void Temperatures_are_checked_between_repeated_measurements_even_without_another_write()
    {
        var rig = Make(domains: 30);
        rig.Preflight = "before B2";
        Assert.Equal(1, rig.Run());
        Assert.Equal(4, rig.Measurements);
        Assert.Equal(4, rig.Writes.Count);
        Assert.Equal(1, rig.Restores);
        Assert.Empty(rig.Status.Faults);
    }

    [Fact]
    public void A_card_without_margin_readout_still_needs_a_fresh_temperature()
    {
        var rig = Make();
        rig.Preflight = "no margin";
        Assert.True(rig.Run() == 0, rig.Status.Why);
        Assert.True(rig.Status.CooldownSeconds >= rig.Measurements);
    }

    [Fact]
    public void A_realized_gain_needs_a_reference_fresh_candidate_and_loaded_stability_window()
    {
        var rig = Make(domains: 30, game: true, compare: null);
        Assert.True(rig.Run() == 0, rig.Status.Why);
        var status = rig.Status;
        Assert.True(status.Result!.GameValidated);
        Assert.True(status.Result.PerformanceValidated);
        Assert.True(status.LoadedGameSeconds >= 60);
        Assert.Equal(1, rig.Marked);
        Assert.Equal(4, rig.GameTrials);
        Assert.Equal(4, rig.Captures);
        Assert.Equal(4, rig.FrameStops);
        Assert.Equal(0, rig.Restores);
        var comparison = status.Performance!;
        Assert.True(comparison.Requested);
        Assert.Equal(72, comparison.FrameSeconds);
        Assert.Equal(GameDecision.Win, comparison.Decision!.Verdict);
        Assert.Equal(2, comparison.Decision.AvgGainPct);
        Assert.Equal("B2", comparison.Pass);
        Assert.Equal(4, new[] { comparison.Reference, comparison.FirstCandidate, comparison.RepeatReference, comparison.Candidate }
            .Select(t => t!.TrialId).Distinct().Count());
        Assert.Equal(comparison.Reference!.Total.Load, comparison.RepeatReference!.Total.Load);
        Assert.Equal(comparison.FirstCandidate!.Total.Load, comparison.Candidate!.Total.Load);
        var writes = rig.Writes.Where(t => t.Change.StartsWith("auto_tune game ")).ToArray();
        Assert.Equal(writes[0].Curve, writes[2].Curve);
        Assert.Equal(writes[1].Curve, writes[3].Curve);
        Assert.NotEqual(writes[0].Curve, writes[1].Curve);
        Assert.NotEqual(comparison.Reference!.TrialId, comparison.Candidate!.TrialId);
        Assert.Equal(status.Result.TrialId, comparison.Candidate.TrialId);
        Assert.Equal(30, comparison.Candidate.Total.Load.XbarMhz - comparison.Reference.Total.Load.XbarMhz);
        Assert.Equal(30, comparison.Candidate.Total.Load.SysMhz - comparison.Reference.Total.Load.SysMhz);
        Assert.Single(comparison.Attempts);
    }

    [Theory]
    [InlineData("warm cache", 3)]
    [InlineData("moving reference", 3)]
    [InlineData("second tie", 4)]
    [InlineData("control stop", 3)]
    [InlineData("control drift", 3)]
    public void A_single_fast_pass_never_qualifies_when_the_crossover_fails(string issue, int captures)
    {
        var rig = Make(game: true, compare: true);
        rig.Frames = issue;
        rig.Run();
        var status = rig.Status;
        Assert.Equal(captures, rig.Captures);
        Assert.Equal(rig.Captures, rig.FrameStops);
        Assert.NotEqual(GameDecision.Win, status.Performance!.Decision?.Verdict);
        Assert.NotEqual("validated", Assert.Single(status.Performance.Attempts).Status);
        Assert.Null(status.Result);
        Assert.Equal(0, rig.Marked);
        Assert.Equal(1, rig.Restores);
        Assert.Null(rig.Session.Trial);
        Assert.Equal(TuneFixture.Card().Encoded, rig.Card.Encoded);
        Assert.Empty(status.Faults);
        if (issue == "control stop")
        {
            Assert.Equal(SweepStatus.Stopped, status.State);
            Assert.Equal("incomplete", status.Performance.Attempts[0].Status);
            Assert.Null(status.RecoveryError);
        }
        if (issue == "warm cache")
        {
            Assert.Equal(GameDecision.Tie, status.Performance.Decision!.Verdict);
            Assert.Equal(0, status.Performance.Decision.AvgGainPct);
            Assert.Equal("A2", status.Performance.Pass);
        }
    }

    [Fact]
    public void A_repeat_reference_fault_repairs_the_original_core_and_discards_all_performance_claims()
    {
        var rig = Make(game: true, domains: 30, compare: true);
        rig.Frames = "control crash";
        Assert.True(rig.Run() == 0, rig.Status.Why);
        var s = rig.Status;
        Assert.Equal(1, rig.Closed);
        Assert.Equal(1, rig.Marked);
        Assert.Equal("crashed", Assert.Single(s.Performance!.Attempts).Status);
        Assert.Null(s.Performance.Reference);
        Assert.Null(s.Performance.Decision);
        Assert.Equal(TuneFixture.Card().Encoded, Assert.Single(s.Faults).Curve);
        Assert.True(s.Result!.GameValidated);
        Assert.False(s.Result.PerformanceValidated);
        Assert.Equal(-7500, s.Result.DeltaKhz);
        Assert.Equal(150_000, s.Result.XbarOffsetKhz);
        Assert.Equal(0, s.Result.SysOffsetKhz);
        Assert.Equal(22500, VfOffsets.Decode(s.Result.Curve)[5]);
    }

    [Theory]
    [InlineData("loss", GameDecision.Loss)]
    [InlineData("tie", GameDecision.Tie)]
    [InlineData("flat", GameDecision.Unknown)]
    public void No_performance_win_restores_verified_daily_without_a_crash_or_a_stable_mark(string outcome, string verdict)
    {
        var rig = Make(game: true, compare: true);
        rig.Frames = outcome;
        Assert.True(rig.Run() == 0, rig.Status.Why);
        Assert.Equal(SweepStatus.Done, rig.Status.State);
        Assert.Equal(verdict, rig.Status.Performance!.Decision!.Verdict);
        Assert.Null(rig.Status.Result);
        Assert.Equal(0, rig.Marked);
        Assert.Empty(rig.Status.Faults);
        Assert.Equal(1, rig.Restores);
        Assert.Null(rig.Session.Trial);
        Assert.Equal(TuneFixture.Card().Encoded, rig.Card.Encoded);
    }

    [Theory]
    [InlineData("domain loss")]
    [InlineData("domain flat")]
    public void A_bad_domain_choice_gets_one_independent_core_only_fallback(string problem)
    {
        var rig = Make(domains: 30, game: true, compare: true);
        rig.Frames = problem;
        Assert.True(rig.Run() == 0, rig.Status.Why);
        var s = rig.Status;
        Assert.Equal(5, rig.FrameStops);
        Assert.Equal(1, rig.Marked);
        Assert.Equal(2, s.Performance!.Attempts.Count);
        Assert.NotEqual(GameDecision.Win, s.Performance.Attempts[0].Decision.Verdict);
        Assert.Equal(GameDecision.Win, s.Performance.Attempts[1].Decision.Verdict);
        Assert.True(s.Result!.PerformanceValidated);
        Assert.Equal(150_000, s.Result.XbarOffsetKhz);
        Assert.Equal(0, s.Result.SysOffsetKhz);
        Assert.Empty(s.Faults);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_known_or_new_reference_fault_goes_to_repair_instead_of_using_an_unsafe_benchmark(bool history)
    {
        var rig = Make(domains: 30, game: true, compare: true, repair: history);
        if (!history) rig.GameFailures = 1;
        Assert.True(rig.Run() == 0, rig.Status.Why);
        Assert.Null(rig.Status.Performance!.Reference);
        Assert.Null(rig.Status.Performance.Decision);
        Assert.False(rig.Status.Result!.PerformanceValidated);
        Assert.True(rig.Status.Result.GameValidated);
        Assert.True(rig.Status.RevisitedSeconds >= 6);
        Assert.Equal(-7500, rig.Status.Result.DeltaKhz);
        Assert.Empty(rig.Status.Comparisons);
        Assert.Equal(history ? 0 : 1, rig.Captures);
        Assert.Equal(rig.Captures, rig.FrameStops);
    }

    [Fact]
    public void A_late_crash_invalidates_a_fast_capture_and_requires_the_entire_retest()
    {
        var rig = Make(game: true, compare: true, minutes: 2);
        rig.Frames = "late crash";
        Assert.True(rig.Run() == 0, rig.Status.Why);
        Assert.Equal(1, rig.Marked);
        Assert.Equal(1, rig.Closed);
        Assert.Equal(7, rig.GameTrials);
        Assert.True(rig.Status.LoadedGameSeconds >= 120);
        Assert.True(rig.Status.Result!.PerformanceValidated);
        var results = rig.Status.Performance!.Attempts;
        Assert.Equal(["crashed", "validated"], results.Select(r => r.Status));
        Assert.All(results, r => Assert.Equal(GameDecision.Win, r.Decision.Verdict));
        Assert.Equal(rig.Session.Trial!.Id, results[1].Candidate.TrialId);
    }

    [Theory]
    [InlineData("late stop")]
    [InlineData("final lost")]
    [InlineData("final idle")]
    [InlineData("final hot")]
    public void A_fast_capture_with_no_final_proof_is_incomplete_and_restored(string fault)
    {
        var rig = Make(game: true, compare: true, minutes: 2);
        rig.Frames = fault;
        rig.Run();
        Assert.Equal("incomplete", Assert.Single(rig.Status.Performance!.Attempts).Status);
        Assert.Null(rig.Status.Result);
        Assert.Equal(0, rig.Marked);
        Assert.Null(rig.Session.Trial);
        Assert.Equal(1, rig.Restores);
        Assert.Empty(rig.Status.Faults);
    }

    [Fact]
    public void A_failed_domain_only_trial_does_not_lower_the_known_good_core()
    {
        var rig = Make(gain: 0, domains: 30, game: true, compare: true);
        rig.Frames = "candidate crash";
        Assert.True(rig.Run() == 0, rig.Status.Why);
        Assert.Null(rig.Status.Result);
        Assert.Equal(1, rig.Closed);
        Assert.Equal(0, rig.Marked);
        Assert.True(Assert.Single(rig.Status.Faults).BlocksDomains);
        Assert.All(rig.Writes, w => Assert.Equal(TuneFixture.Card().Encoded, w.Curve));
        Assert.Equal(1, rig.Restores);
    }

    [Fact]
    public void A_failed_candidate_must_beat_the_original_reference_on_a_fresh_game_capture_after_backoff()
    {
        var rig = Make(game: true, compare: null);
        rig.Frames = "candidate crash";
        Assert.True(rig.Run() == 0, rig.Status.Why);
        var s = rig.Status;
        Assert.Equal(5, rig.FrameStops);
        Assert.Single(s.Faults);
        Assert.Single(s.Performance!.Attempts);
        Assert.Equal(124, s.Performance.Reference!.Pid);
        Assert.Equal(126, s.Performance.FirstCandidate!.Pid);
        Assert.Equal(128, s.Performance.Candidate!.Pid);
        Assert.True(s.Result!.PerformanceValidated);
        Assert.Equal(22_500, s.Result.DeltaKhz);
        Assert.Equal(1, rig.Marked);
    }

    [Theory]
    [InlineData("cpu")]
    [InlineData("busy")]
    [InlineData("empty")]
    [InlineData("replaced")]
    [InlineData("warm")]
    [InlineData("restart")]
    [InlineData("bad replay")]
    [InlineData("stop")]
    public void Missing_or_invalid_capture_evidence_leaves_no_trial(string problem)
    {
        var rig = Make(game: true, compare: true);
        rig.Frames = problem;
        if (problem == "stop") rig.GameProblem = "stop";
        rig.Run();
        Assert.Null(rig.Status.Result);
        Assert.Empty(rig.Status.Faults);
        Assert.Equal(0, rig.Marked);
        Assert.Equal(1, rig.Restores);
        Assert.Equal(rig.Captures, rig.FrameStops);
        Assert.Null(rig.Session.Trial);
        if (problem is not ("restart" or "bad replay")) Assert.All(rig.Writes, w => Assert.Equal(TuneFixture.Card().Encoded, w.Curve));
        if (problem == "bad replay")
        {
            Assert.Equal(GameDecision.Tie, rig.Status.Performance!.Decision!.Verdict);
            Assert.Contains("could not be verified", rig.Status.RecoveryError);
            Assert.Equal(SweepStatus.Failed, rig.Status.State);
        }
        if (problem == "stop") Assert.Equal(SweepStatus.Stopped, rig.Status.State);
        if (problem == "cpu") Assert.Equal(SweepStatus.Done, rig.Status.State);
    }

    [Fact]
    public void An_open_game_prevents_even_the_first_trial()
    {
        var rig = Make(game: true, compare: true);
        rig.GameProblem = "already open";
        Assert.Equal(1, rig.Run());
        Assert.Empty(rig.Writes);
        Assert.Equal(0, rig.Measurements);
        Assert.Equal(0, rig.Restores);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void A_small_margin_stops_raising_and_prevents_an_overheated_recommendation(int stage)
    {
        var rig = Make();
        rig.WarmMeasurement = stage;
        Assert.True(rig.Run() == 0, rig.Status.Why);
        Assert.Empty(rig.Status.Faults);
        if (stage == 2) Assert.Equal(0, rig.Status.Result!.DeltaKhz);
        else Assert.Null(rig.Status.Result);
        Assert.Equal(4, rig.Status.Runs.Single(r => r.MinMarginC == 4).MinMarginC);
    }

    [Fact]
    public void A_previous_mixed_failure_only_blocks_domain_search()
    {
        var rig = Make(domains: 30, domainFault: true);
        Assert.True(rig.Run() == 0, rig.Status.Why);
        Assert.Empty(rig.Status.Comparisons);
        Assert.Equal(30_000, rig.Status.Result!.DeltaKhz);
        Assert.Equal(150_000, rig.Status.Result!.XbarOffsetKhz);
    }

    [Fact]
    public void A_working_curve_and_both_real_domain_gains_are_reconfirmed_before_leaving_a_temporary_trial()
    {
        var rig = Make(domains: 30);
        Assert.True(rig.Run() == 0, rig.Status.Why);
        var s = rig.Status;
        Assert.Equal(SweepStatus.Done, s.State);
        Assert.Equal(30_000, s.Result!.DeltaKhz);
        Assert.Equal(180_000, s.Result.XbarOffsetKhz);
        Assert.Equal(30_000, s.Result.SysOffsetKhz);
        Assert.Equal("confirm", s.Comparisons.Last().Stage);
        Assert.All(s.Comparisons, c => Assert.Equal(4, c.Runs.Count));
        Assert.Equal(s.Result.Curve, rig.Card.Encoded);
        Assert.Equal(8, s.Result.WorkingCurve.Count);
        Assert.Equal(LabResult.Pass, s.Runs[^1].OracleVerdict);
        Assert.Contains(5, s.Runs[^1].Coverage!.Effective);
        Assert.Contains(3, s.Runs[^1].Coverage!.Uncovered);
        Assert.All(s.Result.WorkingCurve, p => Assert.Equal(30, p.GainMhz));
        Assert.Equal(s.Result.TrialId, rig.Session.Trial?.Id);
        Assert.False(s.Result.GameValidated);
        Assert.Equal(0, rig.Marked);
        Assert.Equal(0, rig.Restores);
    }

    [Theory]
    [InlineData("one voltage")]
    [InlineData("wrong clock")]
    [InlineData("fleeting")]
    [InlineData("empty oracle")]
    [InlineData("partial oracle")]
    [InlineData("short sweep")]
    [InlineData("no comparison")]
    public void Insufficient_VF_evidence_never_attributes_a_crash_or_leaves_a_trial(string issue)
    {
        var rig = Make(gain: 0);
        rig.OneVoltage = issue == "one voltage";
        rig.WrongFrequency = issue == "wrong clock";
        rig.Fleeting = issue == "fleeting";
        rig.NoOracleWork = issue == "empty oracle";
        rig.PartialOracle = issue == "partial oracle";
        rig.ShortSweep = issue == "short sweep";
        rig.NoComparison = issue == "no comparison";
        Assert.Equal(1, rig.Run());
        Assert.Equal(LabResult.Inconclusive, rig.Status.Runs[^1].Verdict);
        Assert.Equal(0, rig.Closed);
        Assert.Equal(1, rig.Restores);
        Assert.Null(rig.Status.Result);
        Assert.Null(rig.Session.Trial);
    }

    [Theory]
    [InlineData(null, false, 7500)]
    [InlineData("reset", false, 7500)]
    [InlineData(null, true, 15000)]
    public void Two_real_game_faults_each_lower_once_then_require_a_fresh_pass(string? mode, bool odd, int bin)
    {
        var rig = Make(game: true, odd: odd);
        rig.GameProblem = mode;
        rig.GameFailures = 2;
        Assert.True(rig.Run() == 0, rig.Status.Why);
        var s = rig.Status;
        Assert.Equal(3, rig.GameTrials);
        Assert.Equal(2, rig.Closed);
        Assert.Equal(1, rig.Marked);
        Assert.True(s.Result!.GameValidated);
        Assert.Equal(30_000 - 2 * bin, s.Result.DeltaKhz);
        Assert.Equal(2, s.Faults.Count);
        Assert.All(s.Faults, f => Assert.Equal(5, f.Point));
        Assert.True(s.LoadedGameSeconds >= 60 && s.RevisitedSeconds >= 6);
        Assert.Equal(3, s.Runs.Count(r => r.Stage == "confirm"));
        Assert.Equal(2260, s.GameClocks!.XbarMhz);
        Assert.Equal(1800, s.GameClocks.SysMhz);
        Assert.Equal(1, s.RemainingCrashes);
        Assert.Equal(0, rig.Restores);
    }

    [Fact]
    public void An_unrelated_crash_voltage_does_not_trigger_another_write()
    {
        var rig = Make(game: true);
        rig.GameFailures = 1;
        rig.GameProblem = "foreign voltage";
        Assert.Equal(1, rig.Run());
        Assert.Contains("not seen", rig.Status.Why);
        Assert.Equal(1, rig.GameTrials);
        Assert.Empty(rig.Status.Faults);
        Assert.Null(rig.Status.Result);
        Assert.Equal(0, rig.Marked);
        Assert.Equal(1, rig.Restores);
    }

    [Fact]
    public void A_game_fault_discards_mixed_domains_and_retests_only_the_repaired_curve()
    {
        var rig = Make(domains: 30, game: true);
        rig.GameFailures = 1;
        Assert.True(rig.Run() == 0, rig.Status.Why);
        var s = rig.Status;
        Assert.Equal(2, rig.GameTrials);
        var fault = Assert.Single(s.Faults);
        Assert.False(fault.Applies);
        Assert.True(fault.BlocksDomains);
        Assert.Equal(150_000, s.Result!.XbarOffsetKhz);
        Assert.Equal(0, s.Result.SysOffsetKhz);
        Assert.Equal(22_500, s.Result.DeltaKhz);
        Assert.Contains(s.SkippedDomains, d => d.Contains("game fault"));
    }

    [Theory]
    [InlineData("multi", true)]
    [InlineData("miss", false)]
    public void A_second_fault_does_not_erase_the_first_voltage_from_the_next_pass(string mode, bool complete)
    {
        var rig = Make(game: true);
        rig.GameProblem = mode;
        rig.GameFailures = 2;
        Assert.True(rig.Run() == 0, rig.Status.Why);
        Assert.Equal(3, rig.GameTrials);
        Assert.Equal(complete ? 1 : 0, rig.Marked);
        Assert.Equal(complete ? SweepStatus.Done : SweepStatus.Stopped, rig.Status.State);
        Assert.True(rig.Status.LoadedGameSeconds >= 60);
        Assert.Equal(complete, rig.Status.RevisitedByPoint[5] >= 6);
        Assert.True(rig.Status.RevisitedByPoint[8] >= 6);
    }

    [Fact]
    public void No_known_failed_curve_is_sent_to_the_card()
    {
        var rig = Make(repair: true, game: true);
        Assert.True(rig.Run() == 0, rig.Status.Why);
        Assert.All(rig.Writes, t => Assert.Equal(22_500, VfOffsets.Decode(t.Curve)[5]));
        Assert.Equal(-7500, rig.Status.Result!.DeltaKhz);
        Assert.True(rig.Status.RevisitedSeconds >= 6);
    }

    [Theory]
    [InlineData("exit")]
    [InlineData("replaced")]
    [InlineData("stop")]
    [InlineData("lost")]
    [InlineData("hot")]
    [InlineData("brief heat")]
    [InlineData("margin")]
    public void Exit_telemetry_loss_stop_or_trial_replacement_never_become_a_crash_or_stability_proof(string reason)
    {
        var rig = Make(game: true);
        rig.GameProblem = reason;
        rig.Run();
        Assert.Equal(reason == "stop" ? SweepStatus.Stopped : SweepStatus.Failed, rig.Status.State);
        Assert.Null(rig.Status.Result);
        Assert.Equal(0, rig.Marked);
        Assert.Equal(0, rig.Closed);
        Assert.Equal(1, rig.Restores);
        if (reason == "replaced") Assert.Equal("other", rig.Session.Trial?.Id);
    }

    [Fact]
    public void An_independent_oracle_mismatch_requires_one_step_and_both_confirmations_again()
    {
        var rig = Make();
        rig.FailMeasurement = 4;
        Assert.True(rig.Run() == 0, rig.Status.Why);
        var result = rig.Status;
        Assert.Equal(1, rig.Closed);
        Assert.Equal(6, rig.Measurements);
        Assert.Equal(22_500, result.Result!.DeltaKhz);
        Assert.Equal(LabResult.Fail, result.Runs[^2].OracleVerdict);
        Assert.Equal(LabResult.Pass, result.Runs[^1].OracleVerdict);
        Assert.Equal("confirm C01", Assert.Single(result.Faults).Source);
    }

    [Fact]
    public void Budget_is_checked_before_any_more_writes()
    {
        var rig = Make(game: true, budget: 1);
        rig.GameFailures = 1;
        Assert.Equal(1, rig.Run());
        Assert.Equal(0, rig.Status.RemainingCrashes);
        Assert.Equal(1, rig.GameTrials);
        Assert.Equal(1, rig.Closed);
        Assert.Equal(4, rig.Measurements);
        Assert.Null(rig.Status.Result);
        Assert.Null(rig.Session.Trial);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_confirmed_core_failure_ends_upward_search_and_rechecks_the_repaired_curve(bool reset)
    {
        var rig = Make(gain: 120);
        if (reset) rig.ResetMeasurement = 2; else rig.FailMeasurement = 2;
        Assert.True(rig.Run() == 0, rig.Status.Why);
        Assert.Equal(1, rig.Closed);
        Assert.Equal(22_500, rig.Status.Result!.DeltaKhz);
        Assert.Equal(5, rig.Measurements);
        Assert.Equal(RecordingResult.Confirmed, rig.Status.FailureRecording?.State);
    }

    [Theory]
    [InlineData("missing reset")]
    [InlineData("lost crash reply")]
    [InlineData("failed restore")]
    [InlineData("wrong device")]
    [InlineData("hardware drift")]
    [InlineData("no load")]
    public void Uncertain_state_blocks_recommendations_and_further_writes(string problem)
    {
        var rig = Make();
        switch (problem)
        {
            case "missing reset": rig.ResetMeasurement = 1; rig.MissingRecord = true; break;
            case "lost crash reply": rig.FailMeasurement = 1; rig.LostAck = true; break;
            case "failed restore": rig.FailMeasurement = 1; rig.BadRestore = true; break;
            case "wrong device": rig.WrongPci = true; break;
            case "hardware drift": rig.Drift = true; break;
            case "no load": rig.MissingLoad = true; break;
        }
        Assert.Equal(1, rig.Run());
        Assert.Single(rig.Writes);
        Assert.Equal(1, rig.Restores);
        Assert.Null(rig.Status.Result);
        Assert.Equal(0, rig.Marked);
        if (problem == "failed restore") Assert.Contains("restore error", rig.Status.RecoveryError);
    }

    [Fact]
    public void A_power_limited_core_or_a_clamped_domain_does_not_keep_an_unrealized_gain()
    {
        var rig = Make(domains: 30);
        rig.Clamped = rig.FlatCore = true;
        Assert.True(rig.Run() == 0, rig.Status.Why);
        var result = rig.Status.Result!;
        Assert.Equal(0, result.DeltaKhz);
        Assert.Equal(150_000, result.XbarOffsetKhz);
        Assert.Equal(0, result.SysOffsetKhz);
        Assert.All(rig.Status.Comparisons, c => Assert.Equal(Comparison.NoClock, c.Veto));
    }

    [Fact]
    public void Missing_both_domain_sensors_skips_only_the_domain_search()
    {
        var rig = Make(domains: 60);
        rig.MissingClocks = true;
        Assert.True(rig.Run() == 0, rig.Status.Why);
        Assert.Empty(rig.Status.Comparisons);
        Assert.Equal(2, rig.Status.SkippedDomains.Count);
        Assert.Equal(30_000, rig.Status.Result!.DeltaKhz);
        Assert.Equal(150_000, rig.Status.Result.XbarOffsetKhz);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Measured_heavy_and_light_anchors_can_find_a_shape_where_a_uniform_raise_does_not_help(bool heavy)
    {
        var rig = Make(game: true);
        rig.BandGains = heavy;
        rig.GameFailures = 1;
        Assert.True(rig.Run() == 0, rig.Status.Why);
        var s = rig.Status;
        var probe = Assert.Single(s.Runs, r => r.Stage == (heavy ? "heavy band" : "light band"));
        Assert.Equal(4, probe.BurnPoint);
        Assert.Equal(8, probe.SoloPoint);
        var before = VfOffsets.Decode(probe.Curve);
        var after = VfOffsets.Decode(s.Result!.Curve);
        Assert.Equal(heavy ? 45_000 : 30_000, before[4]);
        Assert.Equal(heavy ? 30_000 : 45_000, before[8]);
        Assert.Equal(before.Take(2), after.Take(2));
        Assert.All(Enumerable.Range(2, 10), i => Assert.Equal(-7500, after[i] - before[i]));
    }
}

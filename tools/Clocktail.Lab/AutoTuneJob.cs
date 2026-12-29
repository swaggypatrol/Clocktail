using System.Text.Json;
using Clocktail.Domain.Broker;
using Clocktail.Domain.Fps;
using Clocktail.Domain.Lab;
using Clocktail.Domain.Profiles;
using Clocktail.Domain.Vf;
using Clocktail.Hw;

namespace Clocktail.Lab;

public sealed record CoreRun(string Stage, string TrialId, string Curve, int DeltaKhz, string Verdict, string? Detail,
    double? BurnMhz, double? SoloMhz, double? SweepMhz, double? Gflops, double? TempC, IReadOnlyList<int> Visited,
    double? XbarMhz, double? SysMhz, int? BurnPoint = null, int? SoloPoint = null,
    VfBand? Coverage = null, IReadOnlyDictionary<string, VfStreak[]>? Pairs = null, string? OracleVerdict = null,
    int? MinMarginC = null, JumpResult? Jump = null);
public sealed record JumpResult(string Verdict, int? Cycles, int? Valid, int? Leapt, double? HeavyMhz, double? RepeatedMhz);
public sealed record GameComparison(GameTrace Candidate, GameDecision Decision, string Status,
    GameTrace? FirstCandidate = null, GameTrace? RepeatReference = null);
public sealed record GamePerformance(bool Requested, double FrameSeconds, string? Note, GameTrace? Reference,
    GameTrace? Candidate, GameDecision? Decision, IReadOnlyList<GameComparison> Attempts,
    GameTrace? FirstCandidate = null, GameTrace? RepeatReference = null, string? Pass = null);
public sealed record TunePoint(int Point, double Mv, double OffsetMhz, double EffectiveMhz, double GainMhz);
public sealed record TuneResult(string Curve, int FirstPoint, int DeltaKhz, int? XbarOffsetKhz, int? SysOffsetKhz,
    string TrialId, bool GameValidated, IReadOnlyList<TunePoint> WorkingCurve, bool PerformanceValidated = false, bool QuakeValidated = false);
public sealed record TuneStatus(string Job, string State, DateTime StartedUtc, DateTime UpdatedUtc, string Stage,
    string? Why, string? Next, IReadOnlyList<CoreRun> Runs, IReadOnlyList<Comparison> Comparisons,
    IReadOnlyList<TuningFault> Faults, TuneResult? Result, RecordingResult? FailureRecording,
    double LoadedGameSeconds, double RevisitedSeconds, string? RecoveryError, int RemainingCrashes,
    IReadOnlyList<string> SkippedDomains, LoadClocks? GameClocks, IReadOnlyDictionary<int, double> RevisitedByPoint,
    IReadOnlyDictionary<uint, double> RevisitedByRailUv, GamePerformance? Performance = null, int CooldownSeconds = 0, IReadOnlyList<QuakeCheck>? QuakeRtx = null);

/// <summary>One card mutex from baseline through game play. Only a successful, verified trial may remain
/// active. A daily profile change always goes through the separate preview and approval flow.</summary>
public partial class AutoTuneJob : UncoreTune
{
    private readonly AutoTuneSpec _spec;
    private readonly UncoreSpec _domains;
    private readonly Action<string>? _log;
    private readonly DateTime _started = DateTime.UtcNow;
    private readonly List<CoreRun> _runs = [];
    private readonly List<string> _skipped = [];
    private readonly List<TuningFault> _faults;
    private readonly CurveSearch _search;
    private TuningCard _live;
    private ExperimentTrial? _trial;
    private string _curve;
    private int _failures;
    private string _stage = "preflight";
    private TuneResult? _result;
    private string? _recovery;
    private double _loaded, _revisited;
    private LoadClocks? _gameClocks;
    private GameTrace? _reference, _candidate, _firstCandidate, _repeatReference;
    private string? _pass;
    private GameDecision? _decision;
    private ObservedGame? _measuredGame;
    private double _frameSeconds;
    private string? _performanceNote, _noGain;
    private readonly List<GameComparison> _gameComparisons = [];
    private bool _thermalCeiling;
    private readonly SortedSet<int> _retest = [];
    private readonly SortedSet<uint> _retestRails = [];
    private IReadOnlyDictionary<int, double> _revisitedByPoint = new Dictionary<int, double>();
    private IReadOnlyDictionary<uint, double> _revisitedByRail = new Dictionary<uint, double>();

    private void RequireRevisit(int point, uint uv)
    {
        if (_live.Points[point].VoltageUv == uv) _retest.Add(point);
        else _retestRails.Add(uv);
    }
    private int? _lastFaultPoint;

    public AutoTuneJob(AutoTuneSpec spec, string jobDir, string labExe, Action<string>? log = null)
        : base(Domains(spec), jobDir, labExe, log)
    {
        _spec = spec;
        _domains = Domains(spec);
        _log = log;
        _live = spec.Card;
        _curve = spec.Card.Encoded;
        _search = new(spec.Card, spec.Faults, spec.Options);
        _faults = [.. spec.Faults.OrderBy(f => f.At)];
    }

    protected override int? TemperatureLimit => _spec.Options.MaxTempC;

    private static UncoreSpec Domains(AutoTuneSpec s)
    {
        var x = s.Card.Xbar is { CanSearch: true } xd ? xd : null;
        var y = s.Card.Sys is { CanSearch: true } yd ? yd : null;
        int gain = s.Options.DomainGainMhz;
        int start = x?.OffsetKhz / 1000 ?? 0;
        var setting = new UncoreSetting(start, 0, 0, 0, y?.OffsetKhz / 1000);
        return new(s.Card.Id, s.Pci, s.Card.Encoded, setting, XbarMaxMhz: x == null ? start : Math.Min(start + gain, x.MaxMhz),
            XbarStepMhz: 30, SysMaxMhz: y == null ? null : Math.Min(y.OffsetKhz / 1000 + gain, y.MaxMhz), OffsetsOnly: true);
    }

    public override int Run()
    {
        using var card = ClaimCard();
        if (card == null) return End(SweepStatus.Failed, "another lab job holds this card");
        using var heartbeat = Heartbeat();
        try
        {
            _spec.Validate();
            CheckSession();
            _live = Verify(_spec.Card.Encoded, _domains.Start);
            foreach (var fault in _search.FailedEdges) RequireRevisit(fault.Point, fault.Uv);
            var initial = _search.Initial();
            if (initial != null) _curve = initial.Curve;
            var core = Discover();
            if (_noGain != null) return End(SweepStatus.Done, _noGain);
            var best = TuneDomains(core);
            while (true)
            {
                if (_reference != null && best == _domains.Start && _curve == _spec.Card.Encoded && !NeedsRevisit)
                    return End(SweepStatus.Done, "no measured improvement over the starting settings");
                var confirmed = MeasureCore("confirm", best, LabTestPlan.Create("vf"));
                if (confirmed.Verdict == LabResult.Fail)
                {
                    if (best != _domains.Start)
                    {
                        _skipped.Add("combined test failed. Discarded domain gains");
                        best = _domains.Start;
                    }
                    else Lower(_lastFaultPoint);
                    continue;
                }
                if (Warm(confirmed)) return End(SweepStatus.Done, "insufficient thermal headroom at confirmation");
                if (confirmed.Verdict != LabResult.Pass) throw new InvalidOperationException(confirmed.Detail);
                if (!QuakePassed(best))
                {
                    if (best != _domains.Start)
                    {
                        _skipped.Add("Quake II RTX failed with changed domains. Reverted XBAR and SYS");
                        best = _domains.Start;
                    }
                    else Lower(_lastFaultPoint);
                    continue;
                }
                if (_spec.Options.GameProcess != null)
                {
                    var failedAt = PlayCandidate(ref best);
                    if (failedAt is { } point)
                    {
                        if (best != _domains.Start)
                        {
                            // Never put the failed combination straight back on the card.
                            _skipped.Add("game fault with changed domains. Reverted XBAR and SYS");
                            if (_curve == _spec.Card.Encoded)
                                return End(SweepStatus.Done, "a domain-only game trial failed. The starting core curve was left unchanged");
                            best = _domains.Start;
                        }
                        Lower(point);
                        continue;
                    }
                    if (_reference != null && (_decision == null || _decision.Verdict == GameDecision.Pending))
                        throw new InvalidOperationException("the game comparison did not finish");
                    if (_decision is { Verdict: not GameDecision.Win } rejected)
                    {
                        if (best != _domains.Start && _curve != _spec.Card.Encoded &&
                            rejected.Verdict is GameDecision.Loss or GameDecision.Tie)
                        {
                            _skipped.Add("combined game result rejected. Testing the core curve alone once");
                            best = _domains.Start;
                            continue;
                        }
                        return End(SweepStatus.Done, rejected.Reason);
                    }
                }
                CheckSession();
                _live = Verify(_curve, best);
                CheckStop();
                if (_spec.Options.GameProcess is { } game) MarkGame(game, _trial!);
                _result = new(_curve, _search.FirstPoint, _search.DeltaKhz, _live.Xbar?.OffsetKhz,
                    _live.Sys?.OffsetKhz, _trial!.Id!, _spec.Options.GameProcess != null, ResultPoints(), _decision?.Verdict == GameDecision.Win, _spec.RunQuake);
                return End(SweepStatus.Done, _result.PerformanceValidated ? "both game trials beat both references and the final loaded stability window passed"
                    : _result.GameValidated ? "the requested loaded game window passed. No performance gain claimed"
                    : _result.QuakeValidated ? "V/F, C01 and Quake II RTX passed. Other games and performance gains remain unverified."
                    : "V/F sample and independent C01 checks passed on the measured loads. Uncovered points and games are untested.");
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _result = null;
            return End(StopAsked ? SweepStatus.Stopped : SweepStatus.Failed, e.Message);
        }
    }

    private bool NeedsRevisit => _retest.Count + _retestRails.Count > 0;
    private bool Warm(CoreRun run) => Warm(run.TempC, run.MinMarginC);

    private IReadOnlyList<TunePoint> ResultPoints()
    {
        // Compare both settings on the final temperature's base curve. Using the cold start exaggerates thermal drift.
        var baseline = VfEffectiveCurve.Predict([.. _live.Points.Select(p => (int)p.BaseKhz)], _spec.Card.Curve.Offsets());
        return [.. _live.Points.Where(p => p.Index >= _search.FirstPoint && p.VoltageUv <= _live.MaxUv)
            .Select(p => new TunePoint(p.Index, p.VoltageUv / 1000.0, p.OffsetKhz / 1000.0, p.EffectiveKhz / 1000.0,
                (p.EffectiveKhz - baseline[p.Index] - _live.Limits.GlobalKhz) / 1000.0))];
    }

    private CoreRun Discover()
    {
        var screen = LabTestPlan.Create(phases: "burn:12,solo:20,sweep:24");
        CoreRun Screen(string stage)
        {
            var run = MeasureCore(stage, _domains.Start, screen);
            while (run.Verdict == LabResult.Fail)
            {
                Lower(_lastFaultPoint);
                run = MeasureCore("repair", _domains.Start, screen);
            }
            return run;
        }
        CoreRun? best = null;
        CoreRun ThermalLimit(CoreRun hot)
        {
            _thermalCeiling = true;
            if (best == null || _search.Repairing)
            {
                _noGain = "the starting or repaired curve is too close to the thermal limit";
                return hot;
            }
            _search.ReturnTo(best.DeltaKhz);
            _curve = best.Curve;
            return best;
        }
        while (true)
        {
            var run = Screen(best == null ? "baseline" : "screen");
            if (Warm(run)) return ThermalLimit(run);
            if (best == null)
            {
                _search.IncludeLoadedPoint(run.Visited.Min());
                if (_spec.Options.CompareFrames)
                {
                    if (_search.Repairing)
                        _performanceNote = "unsafe starting curve excluded. Repair and verify stability only";
                    else if (Play(_domains.Start, GamePass.Reference) is { } point)
                    {
                        Lower(point);
                        var repair = Screen("repair");
                        return Warm(repair) ? ThermalLimit(repair) : repair;
                    }
                    else if (_performanceNote != null)
                    {
                        _noGain = _performanceNote;
                        return run;
                    }
                }
            }
            // A power limit can turn a larger request into the same or a slower measured clock.
            if (best != null && !_search.Repairing && !Improved(best, run))
            {
                _curve = best.Curve;
                _search.ReturnTo(best.DeltaKhz);
                break;
            }
            best = run;
            if (_search.Raise(_live) is not { } candidate) break;
            _search.Accepted(candidate);
            _curve = candidate.Curve;
        }
        if (best.BurnPoint is not { } burn || best.SoloPoint is not { } solo) return best;
        // Only probe areas that the measurements separate. A failed probe cannot start a new climb.
        foreach (bool heavy in new[] { true, false })
        {
            var source = CurveSearch.WithOffsets(_live, best.Curve);
            if (_search.Probe(source, burn, solo, heavy) is not { } probe) continue;
            _search.Accepted(probe);
            _curve = probe.Curve;
            var run = Screen(heavy ? "heavy band" : "light band");
            if (Warm(run)) return ThermalLimit(run);
            if (_search.Repairing || Improved(best, run) &&
                (heavy ? run.BurnMhz - best.BurnMhz >= 7 : run.SoloMhz - best.SoloMhz >= 7)) return run;
            _curve = best.Curve;
            _search.ReturnTo(best.DeltaKhz);
        }
        return best;
    }

    public static bool Improved(CoreRun a, CoreRun b) =>
        b.BurnMhz >= a.BurnMhz * (1 - UncoreSearch.CoreLoss) && b.SoloMhz >= a.SoloMhz * (1 - UncoreSearch.CoreLoss)
        && b.Gflops >= a.Gflops * (1 - UncoreSearch.CoreLoss)
        && (b.SoloMhz - a.SoloMhz >= 7 || b.BurnMhz - a.BurnMhz >= 7);

    private void Lower(int? point)
    {
        CheckBudget();
        if (_curve == _spec.Card.Encoded && _spec.Options.CompareFrames)
        {
            _reference = null;
            _performanceNote = "starting settings failed. Repair and verify stability only";
        }
        var step = _search.BackOff(CurveSearch.WithOffsets(_live, _curve), point);
        _curve = step.Curve;
        _log?.Invoke(Inv($"V/F backoff {step.DeltaKhz / 1000.0} MHz from point {step.FirstPoint}; failed point {point}"));
    }

    private UncoreSetting TuneDomains(CoreRun core)
    {
        if (_spec.Options.DomainGainMhz == 0) return _domains.Start;
        if (_spec.Faults.Any(f => f.BlocksDomains))
        {
            _skipped.Add("a previous game trial with changed domains failed on this configuration");
            return _domains.Start;
        }
        if (_search.Repairing || _thermalCeiling)
        {
            _skipped.Add(_thermalCeiling ? "thermal headroom exhausted" : "no domain increases while repairing a fault");
            return _domains.Start;
        }
        var bounds = _domains;
        if (_spec.Card.Xbar is not { CanSearch: true } || core.XbarMhz is not > 0)
        {
            _skipped.Add("XBAR control or loaded clock unavailable");
            bounds = bounds with { XbarMaxMhz = bounds.Start.XbarMhz };
        }
        if (_spec.Card.Sys is not { CanSearch: true } || core.SysMhz is not > 0)
        {
            _skipped.Add("SYS control or loaded clock unavailable");
            bounds = bounds with { SysMaxMhz = null };
        }
        var search = new UncoreSearch(bounds, Compare, () => StopAsked);
        search.Run();
        var confirmed = search.Confirm();
        if (search.Ended != null) throw new InvalidOperationException(search.Ended);
        return confirmed?.Outcome == Comparison.Better ? search.Best : _domains.Start;
    }

    private CoreRun MeasureCore(string stage, UncoreSetting setting, LabTestPlan plan)
    {
        CheckStop();
        using var held = Hold(_log) ?? throw new InvalidOperationException("measurement lease unavailable");
        Save(SweepStatus.Running, null, stage);
        Put(setting, setting == _domains.Start ? "core" :
            stage == "confirm" && _spec.RunQuake ? "game domains" : "combined");
        var trial = _trial!;
        var before = _live;
        bool confirm = stage == "confirm";
        var started = DateTime.UtcNow;
        bool reset = false, failed = false;
        string? detail = null;
        var phases = new List<PhaseResult>();
        LabResult MeasureChecked(int seconds, string args, IReadOnlyList<LabStage> expected)
        {
            var run = MeasureAlone(seconds, args, null, _log);
            phases.AddRange(run.Phases);
            int? resets = CountResets(started);
            reset = resets > 0 || TrialAt() is { } at && at.EndsWith(" (crash)", StringComparison.Ordinal);
            if (!reset && run.Verdict == LabResult.Fail && !SameCard(run.Pci))
                throw new InvalidOperationException("failure came from an unverified GPU");
            failed = reset || run.Verdict == LabResult.Fail;
            detail = reset ? "driver reset" : run.Reasons.Count > 0 ? string.Join("; ", run.Reasons) : null;
            if (!reset)
            {
                CheckSession();
                _live = Verify(_curve, setting);
            }
            if (!failed && (run.Verdict != LabResult.Pass || run.Shared || resets == null || run.Interrupted != null ||
                    !SameCard(run.Pci) || expected.Count != run.Phases.Count ||
                    run.Phases.Where((p, i) => !expected[i].CoveredBy(p.Kind.ToString().ToLowerInvariant(), p.Seconds,
                        p.Completed, p.Launches, p.ComparedLaunches, p.OracleVerified == true) ||
                        p.Kind != LabPhase.Pulse && p.Loaded?.CoreMhz is not > 0).Any()))
                detail ??= "incomplete, shared, unverified or missing loaded working-band coverage";
            return run;
        }
        MeasureChecked(plan.Seconds, plan.PhaseArgument, plan.Stages);
        var burn = phases.FirstOrDefault(p => p.Kind == LabPhase.Burn);
        var solo = phases.FirstOrDefault(p => p.Kind == LabPhase.Solo);
        var sweep = phases.FirstOrDefault(p => p.Kind == LabPhase.Sweep);
        double minimum = confirm ? VfEvidence.TargetSeconds : VfEvidence.ScreenSeconds;
        var band = VfBand.Assess(before.Points.Where(p => p.VoltageUv >= before.MinUv && p.VoltageUv <= before.MaxUv &&
                (stage == "baseline" || p.Index >= _search.FirstPoint)).ToArray(),
            phases.Select(p => (p.Kind.ToString().ToLowerInvariant(), p.Loaded?.Dwell ?? [])), minimum);
        if (!failed && detail == null)
        {
            if (burn?.Gflops is not > 0 || solo?.Held != true || sweep?.Held != true ||
                sweep.Levels == null || VfSweep.Judge(sweep.Levels).Held != true ||
                confirm && phases.FirstOrDefault(p => p.Kind == LabPhase.Pulse)?.Gflops is not > 0)
                detail = "missing compute, held Solo or load sweep evidence";
            else detail = band.Missing;
        }
        string? oracleVerdict = null;
        bool RailSeen(uint uv) => band.UnmappedUv.Contains(uv) &&
            phases.Where(p => p.Kind is LabPhase.Burn or LabPhase.Solo or LabPhase.Sweep)
                .SelectMany(p => p.Loaded?.Dwell ?? []).Any(d => d.Uv == uv && d.Sustained(minimum) &&
                    GameExposure.RevisitedRail(before, uv, d.Mhz));
        bool Cool() => !phases.Any(p => Warm(p.TempMax, p.MinMarginC));
        JumpResult? jump = null;
        if (confirm && !failed && detail == null && Cool() && VfSweep.NeedsLeap(sweep!.Levels!))
        {
            CheckStop();
            Save(SweepStatus.Running, null, "confirm rapid transitions");
            var transition = MeasureChecked(30, "leap", [new("leap", 30)]);
            var l = transition.Phases.FirstOrDefault(p => p.Kind == LabPhase.Leap);
            if (!failed && detail == null && (l?.Held != true || l.ValidCycles is not >= LeapRules.MinCycles ||
                l.Leaps is not { } cycles || l.Leapt is not { } leapt || l.ValidCycles > cycles || leapt > l.ValidCycles ||
                l.HeavyMhz is not > 0 || l.RepeatedMhz is not > 0 ||
                LeapRules.Held(cycles, leapt, l.HeavyMhz, l.RepeatedMhz).Held != true))
                detail = "the game-like clock transitions were not reproduced";
            jump = new(failed ? LabResult.Fail : detail == null ? LabResult.Pass : LabResult.Inconclusive,
                l?.Leaps, l?.ValidCycles, l?.Leapt, l?.HeavyMhz, l?.RepeatedMhz);
        }
        if (confirm && !failed && detail == null && Cool())
        {
            CheckStop();
            Save(SweepStatus.Running, null, "confirm C01");
            var oracle = MeasureChecked(45, "c01", [new("c01", 45)]);
            if (!failed && oracle.Phases is [{ Kind: LabPhase.C01, OracleVerified: not true }])
                detail = "C01 did not independently verify every result";
            oracleVerdict = failed ? LabResult.Fail : detail == null ? LabResult.Pass : LabResult.Inconclusive;
            if (!failed && detail == null && _spec.Options.GameProcess == null &&
                (_retest.Except(band.Effective).Any() || _retestRails.Any(uv => !RailSeen(uv))))
                detail = "the V/F test did not revisit a previously failed effective point. A loaded game retest is required.";
        }
        bool hot = confirm && !failed && detail == null && !Cool();
        if (hot) detail = "insufficient thermal headroom at confirmation";
        var pairs = phases.GroupBy(p => p.Kind.ToString().ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.SelectMany(p => p.Loaded?.Dwell ?? []).Where(d => d.Sustained(minimum)).ToArray());
        int? Anchor(PhaseResult? phase) => phase?.Loaded?.Dwell.Where(d => d.Sustained(minimum))
            .OrderByDescending(d => d.Seconds).Select(d => before.Points.FirstOrDefault(p => p.VoltageUv == d.Uv)?.Index)
            .FirstOrDefault(i => i != null && band.Sustained.Contains(i.Value));
        var result = new CoreRun(stage, trial.Id!, trial.Curve, _search.DeltaKhz,
            failed ? LabResult.Fail : detail == null ? LabResult.Pass : LabResult.Inconclusive, detail,
            burn?.Loaded?.CoreMhz, solo?.Loaded?.CoreMhz, sweep?.Loaded?.CoreMhz, burn?.Gflops, phases.Select(p => p.TempMax).Max(),
            band.Sustained, burn?.Loaded?.XbarMhz, burn?.Loaded?.SysMhz, Anchor(burn), Anchor(solo), band, pairs, oracleVerdict,
            phases.Select(p => p.MinMarginC).Min(), jump);
        _runs.Add(result);
        if (failed)
        {
            if (reset)
            {
                held.Dispose();
                if (!RecordResetRecovery(trial.At.ToString("O"), trial.Id))
                    throw new InvalidOperationException(FailureRecordingProblem);
            }
            else if (RecordFailure(trial.Id, $"auto_tune {stage}: {detail}").State != RecordingResult.Confirmed)
                throw new InvalidOperationException(FailureRecordingProblem);
            RecoverFault(trial, game: false);
        }
        else if (detail != null && !hot) throw new InvalidOperationException(detail);
        CheckStop();
        return result;
    }

    private bool SameCard(string pci) => PciAddress.Parse(_spec.Pci) is { } expected && PciAddress.Parse(pci) == expected;

    private void CheckStop()
    {
        if (StopAsked) throw new OperationCanceledException("stopped (lab_stop)");
    }

    private void CheckBudget()
    {
        CheckStop();
        if (_failures >= _spec.Options.MaxCrashes) throw new InvalidOperationException("crash budget reached; no further trials");
    }

    private (Experiment Session, IReadOnlyList<DataPoint> Points) Session()
    {
        var reply = Broker("show");
        if (reply is not { Ok: true, Result: { } data } || data.GetProperty("experiment").Deserialize<Experiment>() is not { } session ||
            session.StartedAt != _spec.Session || session.CrashBudget != _spec.Options.MaxCrashes)
            throw new InvalidOperationException("the approved tuning session is no longer available");
        return (session, data.GetProperty("points").Deserialize<DataPoint[]>() ?? []);
    }

    private void CheckSession()
    {
        var (session, _) = Session();
        if (session.Trial != null && (session.Trial.JobId != RunId || session.Trial.Ending != null)
            || session.Trial?.Id != _trial?.Id || session.Trial?.At != _trial?.At)
            throw new InvalidOperationException("the measured trial was changed or ended");
    }

    private TuningCard Verify(string curve, UncoreSetting setting)
    {
        var read = Broker("tuning-state");
        if (read is not { Ok: true, Result: { } data } || !TuningCard.Compatible(data) || data.Deserialize<TuningCard>() is not { } now)
            throw new InvalidOperationException(read?.Error ?? "missing driver readback");
        _spec.Card.Verify(now, curve, _spec.Card.Xbar is { CanSearch: true } ? setting.XbarMhz * 1000 : null, setting.SysMhz * 1000);
        return now;
    }

    protected override string? Write(UncoreSetting s)
    {
        Put(s, "uncore");
        return null;
    }

    protected override void VerifyMeasurement(UncoreSetting s, LabResult run)
    {
        if (run.Verdict == LabResult.Inconclusive) return;
        if (!SameCard(run.Pci)) throw new InvalidOperationException("uncore run came from an unverified GPU");
        CheckSession();
        _live = Verify(_curve, s);
        if (run.Verdict == LabResult.Pass && run.Phases.Any(p => Warm(p.TempMax, p.MinMarginC)))
            throw new InvalidOperationException("insufficient thermal headroom for domain tuning");
    }

    private void RequireGameClosed()
    {
        if (_spec.Options.GameProcess is { } name && FindGame(name) != null)
            throw new InvalidOperationException($"close {name}.exe before the next trial or lab test");
    }

    protected override void BeforeMeasurement() => WaitForHeadroom();

    private void Put(UncoreSetting s, string kind)
    {
        CheckBudget();
        WaitForHeadroom();
        CheckSession();
        // A trial stamp alone cannot detect changes made by another driver client between phases.
        _live = Verify(_live.Encoded, _domains.Start with
        {
            XbarMhz = _live.Xbar?.OffsetKhz / 1000 ?? 0,
            SysMhz = _live.Sys is { CanSearch: true } sys ? sys.OffsetKhz / 1000 : null,
        });
        int? x = _spec.Card.Xbar is { CanSearch: true } ? checked(s.XbarMhz * 1000) : null;
        var args = new Dictionary<string, object?>
        {
            ["curve"] = _curve, ["keep_curve"] = _live.Encoded == _curve,
            ["change"] = $"auto_tune {kind} {_stage} {_spec.Binding}",
            ["expected_session"] = _spec.Session, ["expected_trial"] = _trial?.Id ?? "",
        };
        if (x != null && x != _live.Xbar?.OffsetKhz) args["xbar_khz"] = x;
        if (s.SysMhz is { } y && y * 1000 != _live.Sys?.OffsetKhz) args["writes"] = new[] { SysWrite(y) };
        CheckStop();
        RequireGameClosed();
        Wrote = true;
        var reply = Broker("try", JsonSerializer.Serialize(args));
        if (reply is not { Ok: true, Result: { } data } || data.GetProperty("trial").Deserialize<ExperimentTrial>() is not { } trial ||
            trial.JobId != RunId || string.IsNullOrEmpty(trial.Id) || trial.Curve != _curve)
            throw new InvalidOperationException(reply?.Error ?? "trial write could not be verified");
        _trial = trial;
        Settle();
        CheckStop();
        CheckSession();
        _live = Verify(_curve, s);
    }

    private static DataPoint? CrashOf(ExperimentTrial trial, IReadOnlyList<DataPoint> points) =>
        points.LastOrDefault(p => p.Outcome == Experiment.Crash && p.TrialAt == trial.At &&
            p.Curve == trial.Curve && p.Change == trial.Change);

    protected override bool CrashRecorded(string? stamp)
    {
        if (_trial == null) return false;
        for (int i = 0; i <= CrashRecordWait.TotalSeconds; i++)
        {
            try
            {
                var (session, points) = Session();
                if (session.Trial == null && CrashOf(_trial, points) != null) return true;
                if (session.Trial != null && session.Trial.Id != _trial.Id) return false;
            }
            catch (InvalidOperationException) { }
            if (i < CrashRecordWait.TotalSeconds) WaitOneSecond();
        }
        return false;
    }

    protected virtual void WaitOneSecond() => Thread.Sleep(1000);

    protected override void AfterUncoreFault() => RecoverFault(_trial!, game: false);

    private int? RecoverFault(ExperimentTrial trial, bool game, GameExposure? exposure = null)
    {
        var (session, points) = Session();
        var crash = CrashOf(trial, points);
        if (session.Trial != null || crash == null) throw new InvalidOperationException("no matching closed crash record");
        _trial = null;
        _failures++;
        var last = exposure?.Last;
        if (game && (last == null || last.At < trial.At || crash.At < last.At ||
            crash.At - last.At > FlightRecorder.DefaultKeep ||
            crash.At - last.At > FlightRecorder.HangEndsWithin &&
                (crash.CrashUv == null || crash.CrashUv != last.MeasuredUv)))
            throw new InvalidOperationException("the crash could not be tied to recent foreground game load");
        uint? uv = crash.CrashUv ?? last?.MeasuredUv;
        var observed = uv is { } measured ? exposure?.RecentAt(measured) : null;
        if (game && observed == null)
            throw new InvalidOperationException("the recorded crash voltage was not seen under recent foreground game load");
        int? index = _lastFaultPoint = uv is { } v ? TuningHistory.Point(_live, v)?.Index : null;
        if (index is { } i)
        {
            bool mixed = Experiment.GameWithDomains(trial.Change);
            _faults.Add(new(crash.At, i, uv!.Value, observed?.ClockMhz, _live.Points[i].OffsetKhz,
                mixed ? "game with changed domains" : game ? "game" : _stage, Experiment.CurveChange(trial.Change), trial.Curve, mixed,
                observed?.At, observed?.XbarKhz, observed?.SysKhz, observed?.TempC));
            if (game || trial.Change.StartsWith("auto_tune core ", StringComparison.Ordinal)) RequireRevisit(i, uv.Value);
        }
        // The broker closes the trial before it replays daily. A missing trial by itself is insufficient.
        for (int attempt = 0; ; attempt++)
        {
            CheckStop();
            try { _live = Verify(_spec.Card.Encoded, _domains.Start); break; }
            catch (Exception e) when (attempt < 30 && e is InvalidOperationException or InvalidDataException) { WaitOneSecond(); }
        }
        CheckSession();
        return index;
    }

    protected override void Save(string state, string? why, string? doing, string? next = null)
    {
        if (doing != null) _stage = doing;
        SaveStatus(new TuneStatus(RunId, state, _started, DateTime.UtcNow, _stage, why, next, _runs, Comparisons,
            _faults, _result, FailureRecording, _loaded, _revisited, _recovery, _spec.Options.MaxCrashes - _failures, _skipped,
            _gameClocks, _revisitedByPoint, _revisitedByRail,
            new(_spec.Options.CompareFrames, _frameSeconds, _performanceNote, _reference, _candidate, _decision, _gameComparisons,
                _firstCandidate, _repeatReference, _pass),
            _cooldownSeconds, _quake));
    }

    private int End(string state, string why)
    {
        if (_recovery != null) state = SweepStatus.Failed;
        if (_gameComparisons.LastOrDefault() is { Status: "pending" } last)
            _gameComparisons[^1] = last with { Status = _result?.PerformanceValidated == true ? "validated" : "incomplete" };
        if ((state != SweepStatus.Done || _result == null) && Wrote && _recovery == null)
        {
            try
            {
                _recovery = DailyBack("auto_tune ended without a verified trial");
                if (_recovery == null)
                {
                    if (Session().Session.Trial != null) throw new InvalidOperationException("a trial is still active");
                    _live = Verify(_spec.Card.Encoded, _domains.Start);
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                _recovery = $"daily restoration could not be verified: {e.Message}";
            }
            if (_recovery != null) state = SweepStatus.Failed;
        }
        string next = state == SweepStatus.Done
            ? _result == null ? "Starting settings verified. No new trial recommended."
                : "Trial active. Use preview_daily and separate approval to keep, or back_to_daily to restore."
            : _recovery ?? "No recommendation. Review the last trial and its evidence before restarting.";
        Save(state, why, null, next);
        _log?.Invoke($"{state}: {why}");
        return state == SweepStatus.Failed ? 1 : 0;
    }
}

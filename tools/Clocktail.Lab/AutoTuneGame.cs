using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;
using Clocktail.Domain.Platform;
using Clocktail.Domain.Fps;
using Clocktail.Domain.Lab;
using Clocktail.Domain.Profiles;
using Clocktail.Domain.Vf;
using Clocktail.Lab.Game;

namespace Clocktail.Lab;

public sealed record ObservedGame(int Pid, DateTimeOffset Start, bool Foreground)
{
    public static bool MatchesFault(string xml, string process, int pid, DateTimeOffset since)
    {
        try
        {
            var root = XElement.Parse(xml);
            var ns = root.Name.Namespace;
            var system = root.Element(ns + "System");
            if ((string?)system?.Element(ns + "Provider")?.Attribute("Name") != "Application Error" ||
                (string?)system?.Element(ns + "EventID") != "1000" ||
                !DateTimeOffset.TryParse((string?)system?.Element(ns + "TimeCreated")?.Attribute("SystemTime"),
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) || at < since) return false;
            string? Field(string key) => root.Element(ns + "EventData")?.Elements(ns + "Data")
                .FirstOrDefault(e => (string?)e.Attribute("Name") == key)?.Value;
            if (!string.Equals(Field("AppName"), process + ".exe", StringComparison.OrdinalIgnoreCase)
                || Field("ProcessId") is not { } value) return false;
            bool hex = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            return int.TryParse(hex ? value[2..] : value, hex ? NumberStyles.HexNumber : NumberStyles.None,
                CultureInfo.InvariantCulture, out int observed) && observed == pid;
        }
        catch (System.Xml.XmlException) { return false; }
    }
}

/// <summary>Only elapsed time between adjacent foreground, loaded looks counts. Never bridge a sampling
/// gap, an alt-tab or a process restart. Overlapping broker windows are replay-safe.</summary>
public sealed class GameExposure(TuningCard card, IEnumerable<int> failedPoints, DateTimeOffset start, int firstPoint = 0,
    IEnumerable<uint>? intermediateUv = null)
{
    private DateTimeOffset _through = start;
    private FlightSample? _previous;
    private readonly Queue<FlightSample> _recent = new();
    private readonly Dictionary<int, double> _dwell = failedPoints.Distinct().ToDictionary(i => i, _ => 0.0);
    private readonly Dictionary<uint, double> _rails = (intermediateUv ?? []).Distinct().ToDictionary(uv => uv, _ => 0.0);
    public FlightSample? Last { get; private set; }
    public FlightSample? RecentAt(uint uv) => Last == null ? null :
        _recent.LastOrDefault(s => s.MeasuredUv == uv && Last.At - s.At <= FlightRecorder.HangEndsWithin);
    public LoadClocks? Clocks => LoadClocks.FromLoaded(_recent);
    public double Loaded { get; private set; }
    public double Revisited => _dwell.Values.Concat(_rails.Values).DefaultIfEmpty().Min();
    public IReadOnlyDictionary<int, double> RevisitedByPoint => _dwell;
    public IReadOnlyDictionary<uint, double> RevisitedByRailUv => _rails;

    public static bool RevisitedRail(TuningCard card, uint uv, uint mhz) =>
        uv >= card.MinUv && uv <= card.MaxUv && TuningHistory.Point(card, uv) is { } p &&
        uv != p.VoltageUv && mhz * 1000.0 >= p.EffectiveKhz * SoloRules.EffHeldRatio;

    public void Observe(IEnumerable<FlightSample> samples, bool inFront, DateTimeOffset now,
        Action<FlightSample, FlightSample>? onPair = null)
    {
        foreach (var s in samples.Where(s => s.At > _through && s.At <= now).OrderBy(s => s.At))
        {
            if (s.At <= _through) continue;
            _through = s.At;
            var reading = VfPoll.From(s);
            if (!inFront || now - s.At > TimeSpan.FromSeconds(2) ||
                !reading.Loaded || reading.Uv is not { } uv || TuningHistory.Point(card, uv) is not { } point ||
                point.Index < firstPoint || uv < card.MinUv || uv > card.MaxUv)
            {
                _previous = null;
                continue;
            }
            if (_previous is { } p && VfEvidence.Continuous(p.At, s.At))
            {
                double seconds = (s.At - p.At).TotalSeconds;
                Loaded += seconds;
                onPair?.Invoke(p, s);
                var prior = VfPoll.From(p);
                if (prior.Uv == uv && prior.Mhz == reading.Mhz)
                {
                    if (_dwell.ContainsKey(point.Index) && uv == point.VoltageUv && prior.MatchesReadback && reading.MatchesReadback)
                        _dwell[point.Index] += seconds;
                    // No point exists at an intermediate VID. Count that same physical rail under
                    // load, never the neighbouring index or an idle clock at the same voltage.
                    if (_rails.ContainsKey(uv) && RevisitedRail(card, uv, reading.Mhz!.Value))
                        _rails[uv] += seconds;
                }
            }
            _recent.Enqueue(s);
            Last = _previous = s;
        }
        while (_recent.TryPeek(out var first) && now - first.At > TimeSpan.FromSeconds(30)) _recent.Dequeue();
        if (!inFront) _previous = null;
    }

    public bool Passed(int seconds, DateTimeOffset now) => _previous != null && now - _previous.At <= TimeSpan.FromSeconds(1)
        && Loaded >= seconds && (_dwell.Count + _rails.Count == 0 || Revisited >= Required(seconds));

    public static double Required(int seconds) => Math.Min(10, seconds / 10.0);
}

public partial class AutoTuneJob
{
    protected virtual DateTimeOffset GameNow => DateTimeOffset.UtcNow;

    protected virtual ObservedGame? FindGame(string name)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("game observation needs Windows");
        var processes = Process.GetProcessesByName(name);
        try
        {
            if (processes.Length > 1) throw new InvalidOperationException("multiple game processes share this name");
            if (processes.Length == 0 || processes[0].HasExited) return null;
            var p = processes[0];
            return new(p.Id, p.StartTime.ToUniversalTime(), Desktop.InFront(p.Id));
        }
        finally { foreach (var p in processes) p.Dispose(); }
    }

    protected virtual bool FaultEvent(string name, ObservedGame game, DateTimeOffset since) =>
        OperatingSystem.IsWindows() && SystemLog.ApplicationFault(since.UtcDateTime,
            xml => ObservedGame.MatchesFault(xml, name, game.Pid, since));

    private enum GamePass { Reference, Candidate, RepeatReference, RepeatCandidate, Stability }

    private int? PlayCandidate(ref UncoreSetting best)
    {
        _candidate = _firstCandidate = _repeatReference = null;
        _decision = null;
        if (_reference == null) return Play(best, GamePass.Stability);
        var changes = new GameChanges(_curve != _spec.Card.Encoded, best.XbarMhz != _domains.Start.XbarMhz,
            best.SysMhz != _domains.Start.SysMhz);
        var fault = Play(best, GamePass.Candidate, changes);
        if (fault != null || _decision?.Verdict != GameDecision.Pending) return fault;

        // Put and verify the actual starting curve AND both original domain offsets. A failure on
        // this leg belongs to the starting settings, not to the candidate we just took off.
        string candidate = _curve;
        _curve = _spec.Card.Encoded;
        fault = Play(_domains.Start, GamePass.RepeatReference, changes);
        if (fault != null)
        {
            best = _domains.Start;
            _search.ReturnTo(0);
            return fault;
        }
        _curve = candidate;
        if (_decision?.Verdict != GameDecision.Pending) return null;
        return Play(best, GamePass.RepeatCandidate, changes);
    }

    private void CompareCapture(GamePass pass, GameTrace trace, GameChanges changes)
    {
        if (pass == GamePass.Candidate) _firstCandidate = trace;
        if (pass == GamePass.RepeatReference) _repeatReference = trace;
        else _candidate = trace;
        _decision = GameBenchmark.CrossCheck(_reference!, _firstCandidate!, changes, _repeatReference,
            pass == GamePass.RepeatCandidate ? trace : null);
        _performanceNote = _decision.Reason;
        string status = _decision.Verdict is GameDecision.Pending or GameDecision.Win ? "pending" : "rejected";
        var attempt = new GameComparison(_candidate!, _decision, status,
            pass == GamePass.RepeatCandidate ? _firstCandidate : null, _repeatReference);
        if (pass == GamePass.Candidate) _gameComparisons.Add(attempt);
        else _gameComparisons[^1] = attempt;
    }

    // Never launch, inject input into or close a user's game. If a fault is confirmed, wait for the game
    // to leave the GPU before rescreening, and require the next play window to revisit the failed point.
    private int? Play(UncoreSetting best, GamePass pass, GameChanges? changes = null)
    {
        string name = _spec.Options.GameProcess!;
        bool reference = pass is GamePass.Reference or GamePass.RepeatReference;
        _pass = pass switch
        {
            GamePass.Reference => "A1", GamePass.Candidate => "B1", GamePass.RepeatReference => "A2",
            GamePass.RepeatCandidate => "B2", _ => "stability",
        };
        string waiting = pass switch
        {
            GamePass.Reference => "waiting for reference", GamePass.RepeatReference => "waiting for repeat reference",
            GamePass.RepeatCandidate => "waiting for repeat candidate", _ => "waiting for game",
        };
        _loaded = _revisited = 0;
        _gameClocks = null;
        _frameSeconds = 0;
        _measuredGame = null;
        _stage = _pass;
        using (var held = Hold(_log) ?? throw new InvalidOperationException("game trial lease unavailable"))
            Put(best, best != _domains.Start ? "game domains" : "game");
        var trial = _trial!;
        using var capture = pass != GamePass.Stability ? new Capture(this, trial, name) : null;
        var start = GameNow;
        var deadline = start.AddMinutes(30 + 3 * _spec.Options.GameMinutes);
        var coverage = new GameExposure(_live, _retest, start, _search.FirstPoint, _retestRails);
        _revisitedByPoint = coverage.RevisitedByPoint;
        _revisitedByRail = coverage.RevisitedByRailUv;
        int required = _spec.Options.GameMinutes * 60;
        bool closeRequested = false;
        string Prompt()
        {
            string missing = string.Join(", ", _retest.Where(i => _revisitedByPoint[i] < GameExposure.Required(required))
                .Select(i => Inv($"#{i} ({_live.Points[i].VoltageUv / 1000.0} mV)"))
                .Concat(_retestRails.Where(v => _revisitedByRail[v] < GameExposure.Required(required))
                    .Select(v => Inv($"measured {v / 1000.0} mV between points"))));
            string action = capture is { Trace: null }
                ? $"{_pass} ({(reference ? "starting settings" : "candidate")}). Play {name}.exe in the foreground. Same scene, settings, camera path and frame cap. " +
                  $"Use {GameBenchmark.WarmupSeconds} s warm-up and {GameBenchmark.PlaySeconds} continuous loaded seconds. Follow lab_status before closing."
                : $"Play {name}.exe in the foreground until the requested loaded time is complete.";
            return action + (missing.Length == 0 ? "" : $" Revisit {missing}.");
        }
        ObservedGame? observed = null;
        DateTimeOffset? exit = null;
        DateTimeOffset reported = DateTimeOffset.MinValue, checkedAt = start;
        bool foreground = false;
        Save(SweepStatus.Running, null, waiting, Prompt());
        while (GameNow < deadline)
        {
            CheckStop();
            WaitOneSecond();
            var now = GameNow;
            // Also requests live V/F readback and T.Limit, even when neither domain is adjustable.
            var flight = Flight(domains: true);
            if (flight == null)
            {
                if (now - checkedAt > CrashRecordWait) throw new InvalidOperationException("broker unavailable during play");
                foreground = false;
                continue;
            }
            var (session, samples) = flight.Value;
            if (session?.StartedAt != _spec.Session) throw new InvalidOperationException("the game trial's session ended");
            bool ended = session.Trial == null || session.Trial.Ending == Experiment.Crash;
            if (!ended && (session.Trial!.Id != trial.Id || session.Trial.At != trial.At || session.Trial.Ending != null))
                throw new InvalidOperationException("another trial replaced the game trial");
            if (!ended)
            {
                // Polling the recorder once a second must not discard a single hot quarter-second sample.
                if (samples.Any(s => s.At >= start && (s.TempC >= TemperatureLimit || s.TempMarginC <= LabTestPlan.MarginStopC)))
                    throw new InvalidOperationException("game temperature or thermal margin limit reached");
                if (samples.Any(s => s.At >= start && Warm(s.TempC, s.TempMarginC)))
                    throw new InvalidOperationException("insufficient thermal headroom for a game recommendation");
                if (FlightRecorder.HungNow(samples, now) != null)
                {
                    if (now - checkedAt > FlightRecorder.DefaultKeep) throw new InvalidOperationException("game telemetry stayed frozen");
                    foreground = false;
                    continue;
                }
                var last = samples.LastOrDefault(s => s.At >= start && s.TempC > 0 && s.ReadMs < FlightRecorder.BlockedMs);
                if (last == null || now - last.At > TimeSpan.FromSeconds(3))
                {
                    if (now - checkedAt > TimeSpan.FromSeconds(10)) throw new InvalidOperationException("game telemetry lost");
                    foreground = false;
                    continue;
                }
                checkedAt = now;
                var active = FindGame(name);
                if (observed != null && (active?.Pid != observed.Pid || active.Start != observed.Start))
                {
                    exit ??= now;
                    if (FaultEvent(name, observed, observed.Start > start ? observed.Start : start))
                    {
                        if (coverage.Last == null || exit - coverage.Last.At > TimeSpan.FromSeconds(2))
                            throw new InvalidOperationException("game fault had no recent loaded sample");
                        if (RecordFailure(trial.Id, $"auto_tune: {name}.exe Application Error, pid {observed.Pid}",
                                coverage.Last.At).State
                            != RecordingResult.Confirmed) throw new InvalidOperationException(FailureRecordingProblem);
                        ended = true;
                    }
                    else if (now - exit > TimeSpan.FromSeconds(10))
                    {
                        if (!closeRequested || active != null)
                            throw new InvalidOperationException("game exited or restarted before verification without a matching fault event");
                        CheckSession();
                        _live = Verify(_curve, best);
                        return null;
                    }
                    else continue;
                }
                if (active is { Foreground: true }) observed ??= active;
                coverage.Observe(samples, !ended && active?.Foreground == true && foreground, now,
                    capture == null ? null : capture.Pair);
                foreground = active?.Foreground == true;
                _loaded = Math.Round(coverage.Loaded, 2);
                _revisited = Math.Round(coverage.Revisited, 2);
                _gameClocks = coverage.Clocks;
                if (!ended && capture != null && capture.Trace == null)
                {
                    if (foreground && coverage.Loaded > 0) capture.Start(active!);
                    _frameSeconds = Math.Round(capture.Window?.PlayedSeconds ?? 0, 2);
                    if (capture.Poll())
                    {
                        CheckSession();
                        _live = Verify(_curve, best);
                        if (pass == GamePass.Reference)
                        {
                            _reference = capture.Trace!;
                            _performanceNote = GameBenchmark.BaselineIssue(_reference);
                        }
                        else CompareCapture(pass, capture.Trace!, changes!);
                        closeRequested = pass != GamePass.RepeatCandidate || _decision?.Verdict != GameDecision.Win;
                        Save(SweepStatus.Running, null, pass == GamePass.Reference ? "reference captured" :
                                _decision?.Verdict == GameDecision.Pending ? $"{_pass} captured" :
                                closeRequested ? "game comparison rejected" : "checking game stability",
                            closeRequested ? $"Close {name}.exe normally. Wait for lab_status before reopening it." : Prompt());
                        reported = now;
                        // Re-read the process, the trial and thermal telemetry after ETW collection.
                        continue;
                    }
                }
            }
            if (ended)
            {
                if (observed == null || coverage.Last == null || !CrashRecorded(trial.At.ToString("O")))
                    throw new InvalidOperationException("no matching loaded game trial and confirmed crash");
                if (reference) _reference = null;
                if (_gameComparisons.LastOrDefault() is { } last && (last.Status == "pending" || last.Candidate.TrialId == trial.Id))
                    _gameComparisons[^1] = last with { Status = "crashed" };
                _decision = null;
                _candidate = null;
                _performanceNote = "game fault. Discarded this trial's frame result";
                Save(SweepStatus.Running, null, "game crash", $"Close {name}.exe before the next core test. Reopen it when prompted.");
                int? point = RecoverFault(trial, true, coverage);
                if (point == null) throw new InvalidOperationException("game failure could not be located on the curve");
                CheckBudget();
                while (FindGame(name) != null)
                {
                    CheckStop();
                    if (GameNow >= deadline) throw new InvalidOperationException("game still running after the fault");
                    WaitOneSecond();
                }
                return point;
            }
            if (closeRequested) continue;
            if (!reference && (capture == null || _decision?.Verdict == GameDecision.Win) &&
                foreground && coverage.Passed(required, now))
            {
                CheckStop();
                CheckSession();
                Verify(_curve, best);
                _measuredGame = observed;
                return null;
            }
            if (observed == null && now - start > TimeSpan.FromMinutes(30)) break;
            if (now - reported >= TimeSpan.FromSeconds(5))
            {
                Save(SweepStatus.Running, null, !foreground ? waiting :
                    reference ? "measuring reference" : "playing", Prompt());
                reported = now;
            }
        }
        throw new InvalidOperationException("game window expired before the required foreground load and point coverage");
    }

    private void MarkGame(string name, ExperimentTrial trial)
    {
        if (_reference != null && (_firstCandidate == null || _repeatReference == null || _candidate?.TrialId != trial.Id ||
            _decision?.Verdict != GameDecision.Win || _pass != "B2"))
            throw new InvalidOperationException("the final trial has no complete repeated game comparison");
        // Verification and the ETW drain can take time. Check the trial, foreground process,
        // active load and thermal tail again before recording anything durable.
        var final = Flight(domains: true) ?? throw new InvalidOperationException("no final game telemetry");
        var now = GameNow;
        var tail = final.Samples.Where(s => s.At >= trial.At && s.At <= now && now - s.At <= TimeSpan.FromSeconds(3))
            .OrderBy(s => s.At).ToArray();
        if (final.Session?.StartedAt != _spec.Session || final.Session.Trial is not { Ending: null } live ||
            live.Id != trial.Id || live.At != trial.At || live.JobId != RunId ||
            tail.LastOrDefault() is not { } fresh || now - fresh.At > TimeSpan.FromSeconds(1) || !VfPoll.From(fresh).Loaded ||
            tail.Any(s => Warm(s.TempC, s.TempMarginC)) || FlightRecorder.HungNow(final.Samples, now) != null)
            throw new InvalidOperationException("game load, thermal telemetry or trial changed before the stable mark");
        var current = FindGame(name);
        if (current is not { Foreground: true } || current.Pid != _measuredGame?.Pid || current.Start != _measuredGame.Start ||
            _candidate != null && current.Pid != _candidate.Pid)
            throw new InvalidOperationException("the measured game is no longer in front");
        string evidence = string.Join(", ", _revisitedByPoint.Select(p => Inv($"#{p.Key} {p.Value:0.0} s"))
            .Concat(_revisitedByRail.Select(p => Inv($"measured {p.Key / 1000.0} mV {p.Value:0.0} s"))));
        string performance = _decision is { Verdict: GameDecision.Win } d
            ? Inv($" Compared with the starting settings: FPS {d.AvgGainPct:+0.00;-0.00;0}%, 1% low {d.Low1GainPct:+0.00;-0.00;0}%, P99 ms {d.P99ChangePct:+0.00;-0.00;0}%.")
            : " Stability only. No game performance gain claimed.";
        CheckStop();
        var marked = Broker("stable", Inv($"auto_tune: {name}.exe in foreground under load for {_loaded:0.0} s.")
            + (evidence.Length == 0 ? "" : $" Revisited {evidence}.") + performance, key: trial.Id);
        if (marked is not { Ok: true }) throw new InvalidOperationException("game result acknowledgement unavailable");
    }
}

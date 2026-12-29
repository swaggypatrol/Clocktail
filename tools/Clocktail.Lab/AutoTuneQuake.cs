using Clocktail.Domain.Game;
using Clocktail.Domain.Profiles;
using Clocktail.Lab.Game;

namespace Clocktail.Lab;

public sealed record QuakeCheck(string State, string? Job = null, double Seconds = 0, string? Why = null,
    bool Recorded = false, string? RecoveryError = null, string? TrialId = null);

/// <summary>Use the same guarded demo runner as game_test. No card levers, no independent trial,
/// and a fresh recovery receipt for each attempt, even after a backoff.</summary>
public static class AutoQuake
{
    public static QuakeCheck Run(string card, string pci, DateTimeOffset session, DateTimeOffset? trial,
        int maxTempC, string parent, string lab, Func<bool> stopped, Action<QuakeCheck> progress, Action<string>? log)
    {
        string exe = QuakeLocator.Find() ?? throw new InvalidOperationException("Quake II RTX disappeared after approval");
        if (QuakeInstall.Sha256(exe) != QuakeLocator.KnownSha256)
            throw new InvalidOperationException("Unrecognized Quake II RTX build. Use game_test separately or set quakeRtx=false.");
        var spec = new GameSpec(card, pci, exe, QuakeLocator.AutoSeconds, QuakeLocator.AutoSeed,
            QuakeLocator.AutoPatterns, [], MaxTempC: maxTempC, TrialAt: trial, SessionAt: session);
        string dir = Directory.CreateDirectory(Path.Combine(parent, "quake-" + Guid.NewGuid().ToString("N"))).FullName;
        // Same thread: the card mutex is reentrant. The outer job has released judge.lock.
        var test = new GameTest(spec, dir, lab, log)
        {
            ParentStop = stopped,
            Progress = s =>
            {
                if (s.State == GameStatus.Running) progress(new("running", s.Job, s.SecondsPlayed, s.Doing));
            },
        };
        if (stopped()) throw new OperationCanceledException("stopped before Quake II RTX");
        test.Run();
        var s = test.LastStatus ?? throw new InvalidOperationException("missing Quake II RTX result");
        string state = s.State == GameStatus.Done && s.RecoveryError == null ? s.Result switch
        {
            "survived" when s.SecondsPlayed >= spec.Seconds && s.TrialInForce == (trial != null)
                && s.LeversApplied.Count == 0 && s.CrashRecorded == false => "passed",
            "failed" when s.CrashRecorded == true && s.TrialInForce == false => "failed",
            _ => "inconclusive",
        } : s.State == GameStatus.Stopped ? "stopped" : "inconclusive";
        return new(state, s.Job, s.SecondsPlayed, s.Why, s.CrashRecorded == true, s.RecoveryError);
    }
}

public partial class AutoTuneJob
{
    private readonly List<QuakeCheck> _quake = [];

    protected virtual QuakeCheck RunQuake(ExperimentTrial trial, Action<QuakeCheck> progress) =>
        AutoQuake.Run(_spec.Card.Id, _spec.Pci, _spec.Session, trial.At, _spec.Options.MaxTempC,
            JobDir, LabExe, () => StopAsked, progress, _log);

    private bool QuakePassed(UncoreSetting setting)
    {
        if (!_spec.RunQuake) return true;
        WaitForHeadroom();
        CheckSession();
        _live = Verify(_curve, setting);
        var trial = _trial!;
        _quake.Add(new("running", TrialId: trial.Id));
        Save(SweepStatus.Running, null, "Quake II RTX", "Let the offline demo play in front. Use lab_stop to cancel.");
        var result = RunQuake(trial, update =>
        {
            _quake[^1] = update with { TrialId = trial.Id };
            Save(SweepStatus.Running, null, "Quake II RTX", update.Why);
        });
        _quake[^1] = result with { TrialId = trial.Id };
        if (result.RecoveryError != null)
        {
            _recovery = result.RecoveryError;
            throw new InvalidOperationException("Quake II RTX recovery pending: " + _recovery);
        }
        CheckStop();
        if (result is { State: "failed", Recorded: true })
        {
            var point = RecoverFault(trial, game: false);
            if (point == null && setting == _domains.Start)
                throw new InvalidOperationException("Quake II RTX failed without an attributable V/F point. No automatic core reduction.");
            return false;
        }
        if (result.State != "passed" || result.Recorded || !double.IsFinite(result.Seconds) || result.Seconds < QuakeLocator.AutoSeconds)
            throw new InvalidOperationException("Quake II RTX did not confirm this candidate: " + result.Why);
        CheckSession();
        _live = Verify(_curve, setting);
        return true;
    }
}

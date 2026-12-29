using Clocktail.Domain.Lab;
using Clocktail.Domain.Profiles;

namespace Clocktail.Lab;

public partial class AutoTuneJob
{
    private int _cooldownSeconds;

    private bool Warm(double? temperature, int? margin) =>
        temperature >= _spec.Options.MaxTempC - 2 || margin <= LabTestPlan.MarginStopC + 2;

    // A long series of individually safe tests can start the next one almost at the thermal
    // stop. Cool at idle, without changing the fan curve or the power limit. Always check twice
    // across a trial write. A repeated B run or the independent C01 has no intermediate write.
    private void WaitForHeadroom()
    {
        const int timeout = 90;
        int target = _spec.Options.MaxTempC - 12;
        string stage = _stage;
        var started = GameNow;
        int missing = 0;
        for (int second = 0; second <= timeout; second++)
        {
            CheckStop();
            RequireGameClosed();
            var flight = Flight(domains: true);
            var now = GameNow;
            if (flight is { } f && (f.Session?.StartedAt != _spec.Session ||
                f.Session.Trial?.Id != _trial?.Id || f.Session.Trial?.At != _trial?.At || f.Session.Trial?.Ending != null))
                throw new InvalidOperationException("the trial changed during temperature preflight");
            var samples = flight?.Samples.Where(s => s.At <= now && now - s.At <= TimeSpan.FromSeconds(1))
                .OrderBy(s => s.At).ToArray() ?? [];
            if (samples.Any(s => s.TempC >= TemperatureLimit || s.TempMarginC <= LabTestPlan.MarginStopC))
                throw new InvalidOperationException("thermal stop before the next write or load");
            var latest = samples.LastOrDefault();
            bool readable = latest is { TempC: > 0, UtilPercent: not null, ReadMs: >= 0 and <= 125 };
            if (!readable)
            {
                if (++missing >= 5) throw new InvalidOperationException("no fresh temperature for the next write or load");
            }
            else
            {
                missing = 0;
                // The first request enables margin sampling. Allow at least one new reading
                // on cards that do not keep this sensor on outside an active measurement.
                if ((latest!.TempMarginC != null || latest.At > started) &&
                    samples.All(s => s.TempC is > 0 && s.TempC <= target && s.TempMarginC is null or >= 10 &&
                        s.UtilPercent is null or <= 50))
                {
                    if (second != 0) Save(SweepStatus.Running, null, stage);
                    return;
                }
            }
            if (second == timeout) break;
            if (second % 5 == 0)
                Save(SweepStatus.Running, null, "cooling before " + stage,
                    $"Keep the GPU idle. Waiting up to {timeout - second} s for temperature at or below {target} °C and thermal margin of at least 10 °C when available.");
            WaitOneSecond();
            _cooldownSeconds++;
        }
        throw new InvalidOperationException("temperature or GPU activity did not settle before the next write or load");
    }
}

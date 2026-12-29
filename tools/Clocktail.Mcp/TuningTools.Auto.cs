using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Clocktail.Domain.Broker;
using Clocktail.Domain.Fps;
using Clocktail.Domain.Game;
using Clocktail.Domain.Lab;
using Clocktail.Domain.Profiles;
using Clocktail.Domain.Vf;
using ModelContextProtocol.Server;

namespace Clocktail.Mcp;

public sealed partial class TuningTools
{
    [McpServerTool(Name = "auto_tune", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false),
     Description("One RTX 50 trial session. Search V/F and measured XBAR/SYS clocks. Automatically run a foreground Quake II RTX check if installed. With gameProcess, compare delivered FPS and frame pacing against a reference before accepting a gain. Confirmed crashes trigger shape-preserving 7.5 or 15 MHz backoff and a retest. Follow lab_status or cancel with lab_stop. Keeping a temporary trial needs separate approval. " + AsksItself)]
    public Task<string> AutoTune(McpServer server,
        [Description("Optional game executable name, e.g. dota2.exe. Begin with it closed and follow lab_status to play the same scene on request. Omit to skip manual game comparison.")] string? gameProcess = null,
        [Description("Required foreground time under GPU load for each trial, 1..240 minutes.")] int gameMinutes = 20,
        [Description("Stop at this many recorded failures in the new session, 1..20.")] int maxCrashes = 3,
        [Description("Search up to this many MHz above the starting working curve. 0 checks and repairs only.")] int maxGainMhz = 150,
        [Description("Maximum offset increase per available XBAR/SYS domain in MHz. 0 disables the domain search.")] int domainGainMhz = 120,
        [Description("7.5 tries one half bin, falling back to 15 when needed to preserve the working curve. 15 always uses whole bins.")] double stepMhz = 7.5,
        [Description("Temperature stop in degrees Celsius, 40..100. Default 85. The thermal margin stop also applies.")] int maxTempC = 85,
        [Description("Read the card and replay matching records without starting a session, job or GPU load.")] bool previewOnly = false,
        [Description("Defaults to true for gameProcess with a gain search. Capture A1/B1/A2/B2 on the same scene using pinned PresentMon. False checks game stability only. A known unsafe starting curve is repaired without replaying it.")] bool? compareGame = null,
        [Description("Run the installed Quake II RTX demo in the foreground for 120 credited seconds per confirmed candidate. Skips absent installations. Set false for no automatic game launch.")] bool quakeRtx = true,
        [Description(ConfirmCode)] string? confirm = null, CancellationToken cancellationToken = default)
    {
        string? name = gameProcess?.Trim();
        if (name?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true) name = name[..^4];
        var options = new AutoTuneOptions(name, gameMinutes, maxCrashes, maxGainMhz, domainGainMhz,
            stepMhz switch { 7.5 => VfTuning.Half, 15 => VfTuning.Whole, _ => 0 }, maxTempC, compareGame);
        try { options.Validate(); }
        catch (ArgumentException e) { return Task.FromResult(Out(new { success = false, error = e.Message })); }
        string quake;
        try { quake = QuakeLocator.AutoPlan(quakeRtx); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        { return Task.FromResult(Out(new { success = false, error = e.Message })); }
        if (previewOnly) return Task.FromResult(Guard(() => AutoPlan(options, true, quake)));
        if (quake == "needs_setup") return Task.FromResult(Out(new { success = false, error =
            "Finish Quake II RTX's free demo setup in Steam and close it, or request quakeRtx=false." }));
        var play = name == null ? "No manual game comparison." : $"Observe {name}.exe for {gameMinutes} loaded foreground minutes per attempt.";
        if (quake == "planned") play += $" Launch and close the installed Quake II RTX offline demo in the foreground for {QuakeLocator.AutoSeconds} credited seconds per confirmed candidate, without changing power, fans or Boost Lock.";
        if (options.CompareFrames) play += $" Capture frames for this process with PresentMon. Repeat the same scene on starting settings and candidate twice each (A1/B1/A2/B2), {GameBenchmark.PlaySeconds} measured seconds per pass. Close the game on request. An unsafe starting curve will be repaired without a performance claim.";
        return Asked(server, $"Start a new automatic tuning session from this GPU's current settings. Test up to +{maxGainMhz} MHz on the working V/F curve and +{domainGainMhz} MHz each on XBAR and SYS. " +
            $"Use matching crash records and back off by {stepMhz} MHz{(stepMhz == 7.5 ? " or 15 MHz if necessary" : "")} per failure. " +
            $"Stop at {maxCrashes} failures or {maxTempC} °C. {play} A driver reset or game crash can interrupt your work. " +
            "Leave a successful trial active until you restore or keep it. Your daily profile will not be changed.",
            confirm, cancellationToken, () => AutoPlan(options, false, quake));
    }

    private static void RequireAutoLab(string exe)
    {
        // An old lab must be detected before opening a session on the broker.
        using var process = Process.Start(new ProcessStartInfo(exe, "tuning-protocol")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
        }) ?? throw new InvalidOperationException("cannot check the lab version");
        if (!process.WaitForExit(10_000))
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
            throw new InvalidOperationException("the lab version check timed out");
        }
        if (process.ExitCode != 0 || !int.TryParse(process.StandardOutput.ReadToEnd().Trim(), out int protocol) ||
            protocol != TuningCard.Protocol)
            throw new InvalidOperationException($"auto_tune requires a matching lab (tuning protocol {TuningCard.Protocol})");
    }

    private string AutoPlan(AutoTuneOptions options, bool preview, string quake)
    {
        using var starting = preview ? null : StartLock();
        string? exe = preview ? null : JobPreflight(requireSession: false).Exe;
        if (!Card.IsRtx50(card.Target.Name)) throw new InvalidOperationException("auto_tune requires a verified RTX 50 series GPU");
        var read = card.Broker(BrokerRequest.OpExperiment, "tuning-state");
        bool ready = read.Ok && TuningCard.Compatible(read.Result);
        if (!ready && !preview)
            throw new InvalidOperationException($"automatic tuning needs the matching broker and lab (tuning protocol {TuningCard.Protocol}). {read.Error}");
        if (!preview) RequireAutoLab(exe!);
        string id = card.StableId, vbios = card.Vbios;
        string driver = FormattableString.Invariant($"{card.DriverVersion / 100}.{card.DriverVersion % 100:00}");
        var current = ready ? read.Result!.Value.Deserialize<TuningCard>()!
            : card.WithDriver((hw, session) => TuningCard.Read(hw, session, id, vbios, driver));
        current.Validate();
        if (current.Id != id) throw new InvalidOperationException("broker and MCP GPU selections differ");
        string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Clocktail", id, Experiment.DataFileName);
        var profile = card.Broker(BrokerRequest.OpProfile, "show");
        var daily = profile.Result is { } res && res.TryGetProperty("profile", out var saved)
            ? saved.Deserialize<DailyProfile>() : DailyProfile.Load(DailyProfile.PathBeside(data));
        var faults = TuningHistory.Read(current, data, daily);
        var quakePlan = new { state = quake, seconds = quake == "planned" ? QuakeLocator.AutoSeconds : 0,
            next = quake == "needs_setup" ? "Complete Steam's free demo setup and close Quake II RTX, or set quakeRtx=false." : null };
        var search = new CurveSearch(current, faults, options);
        var repair = search.Initial();
        if (preview)
        {
            string? mismatch = null;
            try { current.Verify(current, current.Encoded, null, null); }
            catch (InvalidDataException e) { mismatch = e.Message; }
            return Out(new
            {
                success = true, preview_only = true, written = WriteOutcome.None, matching_broker = ready,
                required_tuning_protocol = TuningCard.Protocol, quake_rtx = quakePlan,
                compare_game = options.CompareFrames, repair_only = repair != null,
                game_benchmark = !options.CompareFrames || repair != null ? null : new
                {
                    process = options.GameProcess, warmup_seconds = GameBenchmark.WarmupSeconds,
                    passes = new[] { "A1", "B1", "A2", "B2" }, blocks = GameBenchmark.BlockCount, seconds_per_block = GameBenchmark.BlockSeconds,
                    loaded_minutes = options.GameMinutes,
                    instructions = "Start closed. Follow lab_status. Replay the same scene with identical settings, frame generation and dynamic resolution off. No repeatable gain restores daily.",
                },
                screening = "56 s: burn, solo and an adaptive sweep. Coverage gaps are inconclusive.",
                confirmation = "150 s vf, 30 s Leap when the sweep repeatedly jumps at least 90 MHz, then a separate 45 s C01 CPU oracle. Unmeasured points remain untested.",
                gpu = card.Target.Name, pci = card.PciBusId, driver = current.Driver,
                points = current.Points.Count, first_point = search.FirstPoint, first_mv = current.Points[search.FirstPoint].VoltageUv / 1000.0,
                working_max_mv = current.MaxUv / 1000.0, effective_mismatch = mismatch,
                xbar = current.Xbar, sys = current.Sys, matching_records = faults.Count(f => f.Applies),
                domains_blocked_by_game = faults.Any(f => f.BlocksDomains),
                observed_faults = faults.Take(30).Select(f => new { f.At, f.Point, mv = f.Uv / 1000.0, f.Mhz, f.Source,
                    f.Applies, f.BlocksDomains, sample_at = f.SampleAt, xbar_mhz = f.XbarKhz / 1000.0, sys_mhz = f.SysKhz / 1000.0, temp_c = f.TempC }),
                initial_delta_mhz = repair?.DeltaKhz / 1000.0 ?? 0,
                next_backoff_mhz = VfTuning.Lower(current, search.FirstPoint, options.StepKhz)?.DeltaKhz / 1000.0,
                next = ready ? "Review the plan and request auto_tune without previewOnly." : "Install the matching broker, lab and MCP before running trials.",
            });
        }
        current.Verify(current, current.Encoded, null, null);
        foreach (var game in new[] { options.GameProcess, quake == "planned" ? "q2rtx" : null }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var active = Process.GetProcessesByName(game);
            try
            {
                if (active.Length != 0) throw new InvalidOperationException($"close {game}.exe before starting the trial");
            }
            finally { foreach (var process in active) process.Dispose(); }
        }
        if (daily is { Suspended: false } && !(profile.Ok && profile.Result is { } info &&
            info.TryGetProperty("approved", out var approved) && approved.ValueKind == JsonValueKind.True))
            throw new InvalidOperationException("the existing daily profile needs approval before it can be restored");
        var begin = card.Broker(BrokerRequest.OpExperiment, "begin", JsonSerializer.Serialize(new
        {
            game = options.GameProcess ?? "auto_tune", note = "auto_tune: V/F and measured domain offsets; separate approval to keep",
            only_if_idle = true, unattended = true, max_crashes = options.MaxCrashes,
        }));
        if (!begin.Ok || begin.Result is not { } result) return Reply(begin);
        var session = result.GetProperty("experiment").GetProperty("StartedAt").GetDateTimeOffset();
        var spec = new AutoTuneSpec(current, card.PciBusId, options, session, TuningHistory.Binding(current, daily), faults) { RunQuake = quake == "planned" };
        var (job, dir, detached) = StartJob(exe!, "auto", "auto-tune", spec);
        return Out(new
        {
            started = true, job, dir, quake_rtx = quakePlan, first_point = search.FirstPoint, initial_delta_mhz = repair?.DeltaKhz / 1000.0 ?? 0,
            compare_game = options.CompareFrames, repair_only = repair != null,
            matching_records = faults.Count(f => f.Applies), detached = detached ? null : StaysInJob,
            next = "Follow lab_status. Start the requested game only when prompted. lab_stop cancels and restores the original settings. A completed trial needs preview_daily and approval to keep.",
        });
    }
}

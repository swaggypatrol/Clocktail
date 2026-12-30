using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Clocktail.Lab;
using Clocktail.Lab.Game;

// clocktail-lab: the lab the MCP server's lab_test and tune_memory start. Exit codes of run: 0 pass, 4 fail, 5 inconclusive,
// 2 the lab itself failed (no CUDA, no NVML, no such GPU), 64 a usage error.
if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine("""
        clocktail-lab run --profile core|vf|memory|uncore|all [--seconds N] [--json FILE] [--gpu-pci ID]
        clocktail-lab run --phases burn,light,pulse,solo,leap,sweep,memory,latency,l2 --seconds N [--json FILE] [--gpu-pci ID] [--target-w W]
                          (custom schedules accept burn:30,solo:60,leap:60 with --seconds 150)
                          [--light-div N] [--mem-fraction F] [--mem-cap-mib M] [--inject-at N] [--max-temp-c C]
        clocktail-lab sweep-memory --job DIR      (the job's spec.json; detaches itself; status in DIR\status.json)
        clocktail-lab tune-uncore --job DIR       (the same, for the uncore tuner)
        clocktail-lab auto-tune --job DIR         (V/F search, XBAR/SYS comparisons, optional game observation)
        clocktail-lab tuning-protocol             (offline protocol version only)
        clocktail-lab game-test --job DIR         (the same, for the Quake II RTX game test)
        clocktail-lab vk-devices                  (the ray-tracing Vulkan devices, JSON; inventory only)
        clocktail-lab game-info --gpu-pci ID --device-id HEX --subsystem-id HEX
                                                  (the card host's context-free PnP/CUDA/Vulkan identity proof)
        clocktail-lab game-plan --seconds N [--seed S] [--patterns LIST] [--levers LIST] [--max-scale P] [--json]
                                                  (the game test's script, offline: no game, no GPU)
        clocktail-lab probe [--gpu-pci ID]
        clocktail-lab c01 [--seconds N] [--intensity F] [--seed HEX] [--max-temp-c C] [--json FILE] [--gpu-pci ID]
        """);
    return 64;
}

var opt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
for (int i = 1; i < args.Length; i++)
    if (args[i].StartsWith("--", StringComparison.Ordinal))
        opt[args[i][2..]] = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : "true";
string? O(string k) => opt.TryGetValue(k, out var v) ? v : null;
double D(string k, double d) => O(k) is { } v ? double.Parse(v, CultureInfo.InvariantCulture) : d;

try
{
    switch (args[0])
    {
        case "tuning-protocol":
            Console.WriteLine(Clocktail.Domain.Vf.TuningCard.Protocol.ToString(CultureInfo.InvariantCulture));
            return 0;
        case "c01":
            return C01Command.Run(D("seconds", 180), D("intensity", 1), O("seed") ?? "5eed5eed5eed5eed",
                D("max-temp-c", 85), O("gpu-pci"), O("json"));
        case "run":
        {
            // A profile takes whole seconds; a schedule with no --seconds runs for the sum of its durations.
            var plan = O("profile") is { } goal ? Clocktail.Domain.Lab.LabTestPlan.Create(goal, O("phases"),
                    O("seconds") is { } duration ? int.TryParse(duration, NumberStyles.Integer, CultureInfo.InvariantCulture, out int whole) ? whole
                        : throw new ArgumentException("--seconds is a whole number of seconds with --profile") : null)
                : O("seconds") == null && O("phases") is { } custom ? Clocktail.Domain.Lab.LabTestPlan.Create(phases: custom) : null;
            if (plan?.Profile == "aria")
                return C01Command.Run(plan.Seconds, D("intensity", 1), O("seed") ?? "5eed5eed5eed5eed",
                    D("max-temp-c", 85), O("gpu-pci"), O("json"));
            if (plan?.Profile == "symphony")
                throw new ArgumentException("the symphony score is run through lab_test so its workers share one card lease");
            var phases = plan == null ? LabConfig.Parse(O("phases") ?? "burn", D("seconds", 60))
                : LabConfig.Parse(plan.PhaseArgument, plan.Seconds);
            var cfg = new LabConfig(phases, TargetW: D("target-w", 0), LightDiv: (int)D("light-div", 64), MaxTempC: D("max-temp-c", double.PositiveInfinity));
            using var cu = CudaApi.Load();
            int ordinal = Ordinal(cu, O("gpu-pci"));
            using var sampler = new NvmlSampler(cu.DevicePciBusId(cu.Device(ordinal)));
            // What else is using the GPU before the lab allocates, and again after its load (work that started during the run,
            // a screen saver): utilization over a second, the median of five looks (one look at 100 % is the tail of the run
            // before, the work of a moment), and the video memory others hold. The buffer never takes more than is free:
            // WDDM lets CUDA allocate past the card and pages the rest to system memory (a 21.6 GiB buffer beside a 30 GiB
            // llama-server took 10 s a pass instead of 30 ms).
            double Busy()
            {
                var looks = new List<double>();
                for (int i = 0; i < 5; i++) { looks.Add(sampler.Read(0, -1).UtilPct ?? 0); Thread.Sleep(200); }
                return looks.Order().ElementAt(looks.Count / 2);
            }
            double busy = Busy();
            var (vramUsed, vramTotal) = sampler.Vram() ?? (0UL, 0UL);
            ulong cap = (ulong)(D("mem-cap-mib", 0) * (1 << 20));
            if (vramTotal > 0)
            {
                ulong fits = vramTotal > vramUsed + (1UL << 30) ? vramTotal - vramUsed - (1UL << 30) : 256UL << 20;
                cap = cap == 0 ? fits : Math.Min(cap, fits);
            }
            bool memoryNeeded = phases.Any(p => p.Item1 is LabPhase.Memory or LabPhase.Latency or LabPhase.L2);
            using var engine = new CudaEngine(cu, ordinal, D("mem-fraction", 0.7), cap, allocateMemory: memoryNeeded) { InjectAtComputeLaunch = (int)D("inject-at", 0) };
            var started = DateTime.UtcNow;
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            var runner = new LabRunner(cfg, engine, sampler, log: Console.Error.WriteLine);
            var results = runner.Run(cts.Token);
            var (verdict, reasons) = LabRunner.Judge(results, phases.Count, runner.Interrupted);
            var finished = DateTime.UtcNow;
            Thread.Sleep(1000);   // the utilization window past the lab's own last launch
            var r = new LabResult(engine.Name, engine.PciBusId, engine.MemoryBufferBytes >> 20, engine.SmCount, started, finished, results, verdict, reasons, busy,
                vramTotal > 0 ? vramUsed >> 20 : null, Busy(), verdict == LabResult.Inconclusive ? runner.InterruptedBy : null, vramTotal >> 20);
            string json = JsonSerializer.Serialize(r, LabJson.Options);
            if (O("json") is { } path) File.WriteAllText(path, json); else Console.WriteLine(json);
            return r.ExitCode;
        }
        case "sweep-memory":
        case "tune-uncore":
        case "auto-tune":
        case "game-test":
        {
            string dir = O("job") ?? throw new ArgumentException("--job DIR is needed");
            string self = Environment.ProcessPath ?? throw new InvalidOperationException("no process path");
            if (O("attached") == null)
            {
                // Start the sweep from a process that exits at once, so it is nobody's child, and out of its host's job
                // (Detach): the MCP server's worker ends with its whole process tree when the driver goes away, and a
                // sweep past the memory's edge can do that.
                var (pid, inJob) = Detach.Start(self, [args[0], "--job", dir, "--attached"]);
                Console.WriteLine($"{pid.ToString(CultureInfo.InvariantCulture)} {(inJob ? "in-job" : "detached")}");
                return 0;
            }
            string specJson = File.ReadAllText(Path.Combine(dir, "spec.json"));
            using var logFile = new StreamWriter(Path.Combine(dir, "sweep.log"), append: true) { AutoFlush = true };
            void Log(string line) => logFile.WriteLine($"{DateTime.Now:HH:mm:ss} {line}");
            if (args[0] == "game-test")
                return new GameTest(JsonSerializer.Deserialize<GameSpec>(specJson, LabJson.Options) ?? throw new InvalidDataException("spec.json is empty"), dir, self, Log).Run();
            if (args[0] == "auto-tune")
                return new AutoTuneJob(JsonSerializer.Deserialize<Clocktail.Domain.Lab.AutoTuneSpec>(specJson, LabJson.Options)
                    ?? throw new InvalidDataException("spec.json is empty"), dir, self, Log).Run();
            return args[0] == "tune-uncore"
                ? new UncoreTune(JsonSerializer.Deserialize<UncoreSpec>(specJson, LabJson.Options) ?? throw new InvalidDataException("spec.json is empty"), dir, self, Log).Run()
                : new MemorySweep(JsonSerializer.Deserialize<SweepSpec>(specJson, LabJson.Options) ?? throw new InvalidDataException("spec.json is empty"), dir, self, Log).Run();
        }
        case "game-plan":
        {
            var plan = GameScript.Plan(new GamePlanOptions(D("seconds", 600), (int)D("seed", 1),
                Clocktail.Domain.Game.GameCatalog.Parse(O("patterns"), Clocktail.Domain.Game.GameCatalog.AllPatterns, Clocktail.Domain.Game.GameCatalog.DefaultPatterns, "patterns"),
                GameScript.PlayMaps.Take(3).ToList(), (int)D("max-scale", 150),
                Clocktail.Domain.Game.GameCatalog.Parse(O("levers"), Clocktail.Domain.Game.GameCatalog.AllLevers, Clocktail.Domain.Game.GameCatalog.DefaultLevers, "levers"),
                (uint)(D("start-w", 600) * 1000), (uint)(D("min-w", 400) * 1000), (int)D("refresh-hz", 144)));
            if (O("json") != null) { Console.WriteLine(JsonSerializer.Serialize(plan, LabJson.Options)); return 0; }
            double at = 0;
            foreach (var st in plan.Steps)
            {
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{at,7:0.00}s  {st.Index,4}  {st.Pattern,-8} {st.Name,-18} {st.Kind,-7} {st.Seconds,5:0.##}s  {st.Render.Words()}")
                    + (st.Scene is { } sc ? (sc.Kind == Scene.Demo ? $"  [demo @{sc.Seek:0}s]" : $"  [map {sc.Map}]") : "")
                    + (st.RtApi != null ? "  [renderer restart]" : "")
                    + (st.Levers is { } lv ? "  {" + string.Join("; ", lv.Select(l => l.Words())) + "}" : "")
                    + (st.Actions is { } ac && ac.Count > 0 ? "  <" + string.Join(", ", ac) + ">" : ""));
                at += st.Seconds;
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{plan.Steps.Count} steps, {plan.Nominal:0} s nominal for {plan.Seconds:0} s; levers: {string.Join(" | ", plan.Epochs)}"));
            return 0;
        }
        case "game-info":
        {
            string pci = O("gpu-pci") ?? throw new ArgumentException("--gpu-pci is required");
            uint deviceId = uint.Parse(O("device-id") ?? "", NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            uint subsystem = uint.Parse(O("subsystem-id") ?? "", NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var address = Clocktail.Hw.PciAddress.Parse(pci) ?? throw new NotSupportedException("invalid PCI target");
            Clocktail.Hw.GpuTarget.Match(Clocktail.Hw.DisplayInventory.Read(), pci, deviceId, subsystem);
            using var cu = CudaApi.Load(); // identification only: never retain/create a CUDA context
            int device = cu.DeviceByPci(pci);
            int major = cu.Attribute(device, 75), minor = cu.Attribute(device, 76);
            if (Clocktail.Hw.PciAddress.Parse(cu.DevicePciBusId(device)) != address || Clocktail.Hw.GpuFamilies.FromComputeCapability(major, minor) == null)
                throw new NotSupportedException("CUDA and the selected target disagree, or its compute capability is not a supported family");
            var rt = VulkanDevices.List();
            if (VulkanDevices.Refusal(rt, pci) is { } refused || rt.Count == 1 && rt[0].Device != deviceId >> 16)
                throw new NotSupportedException(VulkanDevices.Refusal(rt, pci) ?? "the Vulkan PCI device ID differs from the card host");
            Console.WriteLine(JsonSerializer.Serialize(new { verified = true, pci, major, minor }, LabJson.Options));
            return 0;
        }
        case "vk-devices":
        {
            Console.WriteLine(JsonSerializer.Serialize(VulkanDevices.List(), LabJson.Options));
            return 0;
        }
        case "probe":
        {
            using var cu = CudaApi.Load();
            using var engine = new CudaEngine(cu, Ordinal(cu, O("gpu-pci")), 0.05);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                device = engine.Name, pci = engine.PciBusId, sms = engine.SmCount, buffer_mib = engine.MemoryBufferBytes >> 20,
                compute = engine.RunCompute(4096, true), memory = engine.RunMemory(1, AccessPattern.Permute), latency = engine.RunLatency(1024),
            }, LabJson.Options));
            return 0;
        }
        default:
            Console.Error.WriteLine($"unknown command '{args[0]}'");
            return 64;
    }
}
catch (ArgumentException e)
{
    Console.Error.WriteLine(e.Message);
    return 64;
}
catch (Exception e) when (e is CudaException or DllNotFoundException or EntryPointNotFoundException or InvalidOperationException or Clocktail.Hw.NvmlException or IOException or NotSupportedException or PlatformNotSupportedException)
{
    Console.Error.WriteLine($"{e.GetType().Name}: {e.Message}");
    return 2;
}

// Resolve the lab’s target to a CUDA ordinal for this process.
static int Ordinal(CudaApi cu, string? pci) =>
    GpuSelection.Select(Enumerable.Range(0, cu.DeviceCount()), "CUDA", pci, i => cu.DevicePciBusId(cu.Device(i)));

using System.Text.Json;
using System.Text.RegularExpressions;
using Clocktail.Core.Gpu;
using Clocktail.Domain;
using Clocktail.Domain.Broker;
using Clocktail.Domain.Power;
using Clocktail.Domain.Rails;
using Clocktail.Domain.Thermal;
using Rail = Clocktail.Domain.Rails.Rail;
using Clocktail.Domain.Vf;
using Clocktail.Hw;

namespace Clocktail.Mcp;

/// <summary>
/// The GPU Clocktail talks to (<see cref="Pick"/>), read the way the tray reads it (no elevation needed: NVML, the rails' status, the V/F curve), and the
/// broker for everything that writes or keeps state. Driver calls go one at a time (the SDK may call tools in parallel),
/// and a read that cannot get to the driver within <see cref="DriverWait"/> says so instead of hanging (<see cref="DriverLane"/>).
/// </summary>
public sealed partial class Card : IDisposable
{
    /// <summary>Driver handles opened and published together for the selected GPU.</summary>
    private sealed record Connection(GpuManager Manager, GpuDevice Gpu, NvClient Client, GpuSession Session);

    private Connection? _connection;
    private DateTimeOffset _retryAfter;
    private string? _unavailable;
    private GpuManager Manager => Connect().Manager;
    private GpuDevice Gpu => Connect().Gpu;
    private NvClient Hardware => Connect().Client;
    private GpuSession Session => Connect().Session;
    /// <summary>How long a read waits for the driver before it says the driver is not answering (CLOCKTAIL_MCP_DRIVER_WAIT_S).</summary>
    public static readonly TimeSpan DriverWait = TimeSpan.FromSeconds(
        int.TryParse(Environment.GetEnvironmentVariable("CLOCKTAIL_MCP_DRIVER_WAIT_S"), out var s) && s > 0 ? s : 5);
    private readonly DriverLane _lane = new(DriverWait);
    private uint? _railMask;

    /// <summary>
    /// Open the selected GPU on first use. An unavailable driver leaves MCP discovery online and is retried after a
    /// short delay so the background sampler does not repeatedly load the driver during startup or recovery.
    /// </summary>
    private Connection Connect()
    {
        if (Volatile.Read(ref _connection) is { } connected) return connected;
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("GPU access requires Windows and an NVIDIA RTX 50 series driver");

        using (_lane.Enter("opening the GPU driver"))
        {
            if (_connection is { } existing) return existing;
            if (DateTimeOffset.UtcNow < _retryAfter) throw new InvalidOperationException(_unavailable);
            GpuManager? manager = null;
            try
            {
                manager = GpuManager.Open();
                var gpu = Pick(manager.Gpus) ?? throw new InvalidOperationException("no supported NVIDIA RTX 50 GPU was found");
                var opened = new Connection(manager, gpu, new NvClient(manager.NvApi), new GpuSession(gpu.NvapiHandle, gpu.Identity.Name));
                Volatile.Write(ref _connection, opened);
                return opened;
            }
            catch (Exception e) when (e is NotSupportedException or InvalidOperationException or InvalidDataException
                or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
                or System.ComponentModel.Win32Exception or UnauthorizedAccessException or NvmlException or NvApiException)
            {
                manager?.Dispose();
                _unavailable = $"GPU unavailable: {e.Message}. Check the NVIDIA driver and GPU selection, then retry.";
                _retryAfter = DateTimeOffset.UtcNow.AddSeconds(5);
                throw new InvalidOperationException(_unavailable, e);
            }
        }
    }

    /// <summary>GpuManager has already selected and identified one supported card by PCI address. Never fall back.</summary>
    public static GpuDevice? Pick(IReadOnlyList<GpuDevice> gpus) => gpus.Count == 1 && gpus[0].Target is { Major: 12, Minor: 0 } ? gpus[0] : null;

    [GeneratedRegex(@"RTX\s*50\d\d")]
    private static partial Regex Rtx50Regex();

    public static bool IsRtx50(string name) => Rtx50Regex().IsMatch(name);

    /// <summary>The other NVIDIA GPUs in this PC, by name: Clocktail neither reads nor tunes them.</summary>
    public IReadOnlyList<string> OtherGpus => Manager.OtherGpus;

    public string StableId => Gpu.Identity.StableId;

    /// <summary>The card's PCI address as CUDA writes it ("0000:01:00.0"): how the lab finds the same GPU.</summary>
    public string PciBusId => Gpu.Target?.Pci ?? throw new NotSupportedException("the GPU has no verified PCI identity");
    public GpuTarget Target => Gpu.Target ?? throw new NotSupportedException("the GPU identity is not verified");

    /// <summary>NVIDIA's temperature thresholds for this GPU, absolute °C: where it slows down to stay safe (max operating; the
    /// driver's T.Limit margin counts down to it), the hardware slowdown and the shutdown (90 / 93 / 96 on the reference
    /// card). Null each where NVML does not answer.</summary>
    public (uint? MaxOperatingC, uint? SlowdownC, uint? ShutdownC) TemperatureLimits()
    {
        using (_lane.Enter("the temperature thresholds"))
        {
            if (Manager.Nvml is not { } n || !Gpu.HasNvml) return (null, null, null);
            var h = Gpu.NvmlHandle;
            return (n.TemperatureThresholdC(h, NvmlTemperatureThreshold.GpuMax), n.TemperatureThresholdC(h, NvmlTemperatureThreshold.Slowdown),
                n.TemperatureThresholdC(h, NvmlTemperatureThreshold.Shutdown));
        }
    }

    /// <summary>The PCIe link (NvmlApi.PcieLink); null without NVML.</summary>
    public NvmlPcieLink? PcieLink()
    {
        using (_lane.Enter("the PCIe link"))
            return Manager.Nvml is { } n && Gpu.HasNvml ? n.PcieLink(Gpu.NvmlHandle) : null;
    }

    /// <summary>NVAPI's GetPerfDecreaseInfo (public nvapi.h): the reasons the driver is holding performance down, as bits;
    /// null where it does not answer. 0 at idle and at the 600 W wall on the reference card.</summary>
    public uint? PerfDecrease()
    {
        using (_lane.Enter("the performance-decrease reasons"))
            return Hardware.ReadScalar(Session, Slot.GetPerfDecreaseInfo, out uint v).IsOk ? v : null;
    }

    /// <summary>The public names of GetPerfDecreaseInfo's bits.</summary>
    private static readonly (uint Bit, string Name)[] PerfDecreaseReasonBits =
    [
        (0x1, "thermal_protection"), (0x2, "power_control"), (0x4, "ac_battery"), (0x8, "api_triggered"),
        (0x10, "insufficient_power"), (0x80000000, "unknown"),
    ];

    public static IReadOnlyList<string> PerfDecreaseReasons(uint bits)
    {
        if (bits == 0) return [];
        var list = new List<string>(PerfDecreaseReasonBits.Length);
        foreach (var (bit, name) in PerfDecreaseReasonBits)
            if ((bits & bit) != 0) list.Add(name);
        return list;
    }

    /// <summary>Why the driver this process opened is gone, or null while it is there. Takes no driver call and no lane.</summary>
    public string? DriverGone() => Volatile.Read(ref _connection) is { } opened
        ? DriverLoss.Why(opened.Manager.Nvml, [opened.Session]) : null;
    public string Name => Gpu.Identity.Name;
    public string Vbios => Gpu.Identity.Vbios;
    /// <summary>NVAPI's driver version (61742 = 617.42).</summary>
    public uint DriverVersion => Manager.Driver.Version;
    /// <summary>NVAPI's driver branch ("r617_00").</summary>
    public string DriverBranch => Manager.Driver.Branch;

    /// <summary>One look at the card: NVML's telemetry, both rails' present voltage, NVVDD's MAX and VMIN and the Core curve,
    /// and from the power monitor each rail's output with the current limit in force (null when the table is unreadable).</summary>
    public sealed record Look(TelemetrySnapshot? Telemetry, uint? NvvddUv, uint? MsvddUv, uint? NvvddMaxUv, VfCurveSnapshot Curve,
        CurrentLimits? Limits = null, MonitorReading? NvvddOut = null, MonitorReading? MsvddOut = null, RailRecord? Msvdd = null,
        BoardInput? Input = null, uint? NvvddVminUv = null);

    public Look Read()
    {
        using (_lane.Enter("a full read of the card"))
        {
            TelemetrySnapshot? t = null;
            if (Manager.Nvml != null && Gpu.HasNvml)
                try { t = Telemetry.Read(Gpu, Manager.Nvml); } catch (Exception e) when (e is NvmlException or InvalidOperationException) { }
            uint? nvvdd = null, msvdd = null, max = null, vmin = null;
            RailRecord? msvddRail = null;
            try
            {
                var rails = RailsReader.Read(Hardware, Session);
                _railMask ??= rails.Mask;
                nvvdd = RailsReader.ExtractPresentUv(rails.RawStatus, rails.Mask, Rail.Nvvdd);
                msvdd = RailsReader.ExtractPresentUv(rails.RawStatus, rails.Mask, Rail.Msvdd);
                max = rails.Get(Rail.Nvvdd)?.Limits.MaxUv;
                vmin = rails.Get(Rail.Nvvdd)?.Limits.VminUv is > 0 and var v ? v : null;
                msvddRail = rails.Get(Rail.Msvdd);
            }
            catch (InvalidOperationException)
            {
                _railMask ??= RailsReader.Mask(Hardware, Session);
                if (_railMask is { } mask)
                    (nvvdd, msvdd) = RailsReader.PresentUvPair(Hardware, Session, mask);
            }
            CurrentLimits? limits = null;
            MonitorReading? nvvddOut = null, msvddOut = null;
            BoardInput? input = null;
            try
            {
                limits = CurrentLimitsReader.Read(Hardware, Session);
                _monitorLayout = limits;
                _monitorAt = DateTime.UtcNow;
                var readings = CurrentLimitsReader.Monitor(Hardware, Session, limits.Channels);
                nvvddOut = limits.Output(Rail.Nvvdd, readings);
                msvddOut = limits.Output(Rail.Msvdd, readings);
                input = BoardInput.From(limits, readings);
            }
            catch (Exception e) when (e is InvalidOperationException or InvalidDataException) { }
            return new Look(t, nvvdd, msvdd, max, VfReader.Read(Hardware, Session), limits, nvvddOut, msvddOut, msvddRail, input, vmin);
        }
    }

    /// <summary>A light sample for a stress run's 2 Hz log: telemetry, both rails' present voltage, and each rail's output
    /// from the power monitor beside its current limit (the channels and limits read at most every 5 s: a trial can lower a
    /// limit, nothing else moves them). No curve: it does not move under load.</summary>
    public sealed record Sample(DateTimeOffset At, TelemetrySnapshot? Telemetry, uint? NvvddUv, uint? MsvddUv, MonitorReading? NvvddOut, MonitorReading? MsvddOut,
        IReadOnlyDictionary<int, uint>? ClocksKhz = null, CurrentLimits? Limits = null, GpcVoltages.Reading? Gpc = null, double? MemoryC = null,
        int ReadMs = 0, uint? EffectiveKhz = null)
    {
        /// <summary>A domain's clock from the driver's clock table (AllClocksLayout ids), MHz.</summary>
        public double? Mhz(int domain) => ClocksKhz != null && ClocksKhz.TryGetValue(domain, out var k) ? Math.Round(k / 1000.0) : null;

        /// <summary>The sample as the limiter reads it; <paramref name="peakW"/> is the highest instantaneous board power
        /// seen since the last sample, where it was watched. Null without NVML's telemetry.</summary>
        public LimiterReading? Reading(double? peakW = null) => Telemetry is not { } t ? null : new LimiterReading(
            t.PowerWatts, t.PowerEnforcedWatts ?? t.PowerLimitWatts, t.GraphicsClockMhz, NvvddUv, t.GpuUtilPercent, t.ThrottleReasons,
            peakW is { } p && (t.PowerInstantWatts is not { } i || p > i) ? p : t.PowerInstantWatts,
            NvvddOut?.Ma / 1000.0, Limits?.Get(Rail.Nvvdd)?.LimitMa / 1000.0, MsvddOut?.Ma / 1000.0, Limits?.Get(Rail.Msvdd)?.LimitMa / 1000.0);
    }

    private CurrentLimits? _monitorLayout;
    private DateTime _monitorAt;
    public static readonly TimeSpan MonitorLayoutFor = TimeSpan.FromSeconds(5);

    public Sample ReadSample(bool includeExtended = true, bool includeVf = false)
    {
        using (_lane.Enter("a sample"))
        {
            TelemetrySnapshot? t = null;
            if (Manager.Nvml != null && Gpu.HasNvml)
                try { t = Telemetry.Read(Gpu, Manager.Nvml); } catch (Exception e) when (e is NvmlException or InvalidOperationException) { }
            _railMask ??= RailsReader.Mask(Hardware, Session);
            uint? nvvdd = null, msvdd = null;
            if (_railMask is { } mask)
                (nvvdd, msvdd) = RailsReader.PresentUvPair(Hardware, Session, mask);
            uint? effective = includeVf ? VfReader.CurrentEffectiveKhz(Hardware, Session, nvvdd) : null;
            MonitorReading? nvvddOut = null, msvddOut = null;
            try
            {
                if (_monitorLayout == null || DateTime.UtcNow - _monitorAt > MonitorLayoutFor)
                {
                    _monitorLayout = CurrentLimitsReader.Read(Hardware, Session);
                    _monitorAt = DateTime.UtcNow;
                }
                var readings = CurrentLimitsReader.Monitor(Hardware, Session, _monitorLayout.Channels);
                nvvddOut = _monitorLayout.Output(Rail.Nvvdd, readings);
                msvddOut = _monitorLayout.Output(Rail.Msvdd, readings);
            }
            catch (Exception e) when (e is InvalidOperationException or InvalidDataException) { }
            IReadOnlyDictionary<int, uint>? clocks = null;
            GpcVoltages.Reading? gpc = null;
            double? memC = null;
            if (includeExtended)
            {
                try { clocks = PowerSplitReader.ReadClocks(Hardware, Session); } catch (InvalidOperationException) { }
                gpc = GpcLocked();
                memC = ThermChannels.MemoryC(Hardware, Session);
            }
            return new Sample(DateTimeOffset.Now, t, nvvdd, msvdd, nvvddOut, msvddOut, clocks, _monitorLayout, gpc, memC,
                EffectiveKhz: effective);
        }
    }

    private uint? _adcMask;
    private bool _adcMaskRead;

    /// <summary>The memory's temperature (<see cref="ThermChannels"/>), °C; null when the driver gives none.</summary>
    public double? MemoryC()
    {
        using (_lane.Enter("the memory temperature")) return ThermChannels.MemoryC(Hardware, Session);
    }

    /// <summary>The voltage each GPC measures (<see cref="GpcVoltages"/>); null off the layout it was verified on.</summary>
    public GpcVoltages.Reading? Gpc()
    {
        using (_lane.Enter("the GPCs' voltages")) return GpcLocked();
    }

    private GpcVoltages.Reading? GpcLocked()
    {
        if (!_adcMaskRead) { _adcMask = GpcVoltages.Mask(Hardware, Session); _adcMaskRead = true; }
        return _adcMask is { } m ? GpcVoltages.Read(Hardware, Session, m) : null;
    }

    /// <summary>The highest instantaneous board power over <paramref name="span"/>, read every 20 ms (NVML's instant field:
    /// the wall answers peaks a 1 s average hides); null when NVML does not give it.</summary>
    public double? PeakInstantW(TimeSpan span)
    {
        var until = DateTime.UtcNow + span;
        double? peak = null;
        do
        {
            using (_lane.Enter("an instantaneous power read"))
                if (Manager.Nvml != null && Gpu.HasNvml && Manager.Nvml.FieldValues(Gpu.NvmlHandle, NvmlField.PowerInstantMw)?[0].Value is { } mw)
                    peak = Math.Max(peak ?? 0, mw / 1000.0);
            Thread.Sleep(20);
        } while (DateTime.UtcNow < until);
        return peak;
    }

    /// <summary>The lightest look, for the residency sampler: NVVDD's present voltage, core clock, utilization, board W.</summary>
    public (uint? Uv, uint? Mhz, uint? Util, double? W) ReadPoint()
    {
        using (_lane.Enter("the once-a-second read"))
        {
            (uint? Mhz, uint? Util, double? W) point = default;
            if (Manager.Nvml != null && Gpu.HasNvml)
                try { point = Telemetry.ReadPoint(Gpu, Manager.Nvml); } catch (Exception e) when (e is NvmlException or InvalidOperationException) { }
            _railMask ??= RailsReader.Mask(Hardware, Session);
            uint? uv = _railMask is { } mask ? RailsReader.PresentUv(Hardware, Session, mask, Rail.Nvvdd) : null;
            return (uv, point.Mhz, point.Util, point.W);
        }
    }

    /// <summary>The client clock limits in force (nvidia-smi -lgc, Afterburner's L, set_clock_lock); null when the record is
    /// unreadable or not the confirmed layout, which is not the same as no lock.</summary>
    public IReadOnlyList<Clocktail.Domain.Clocks.ClientLimit>? ClockLocks()
    {
        try { return WithDriver(Clocktail.Domain.Clocks.ClientLimitsLayout.Read); }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or NvApiException or DriverBusyException) { return null; }
    }

    /// <summary>Every clock domain's present clock from the driver's clock table (<see cref="AllClocksLayout"/> ids), kHz;
    /// null when the table is unreadable.</summary>
    public IReadOnlyDictionary<int, uint>? Clocks()
    {
        try { return WithDriver(PowerSplitReader.ReadClocks); }
        catch (Exception e) when (e is InvalidOperationException or NvApiException or DriverBusyException) { return null; }
    }

    /// <summary>GPC voltages, clock table, client clock locks, and memory temperature under a single driver lane acquisition.</summary>
    public (GpcVoltages.Reading? Gpc, IReadOnlyDictionary<int, uint>? Clocks, IReadOnlyList<Clocktail.Domain.Clocks.ClientLimit>? Locks, double? MemoryC) ReadStatusExtras()
    {
        using (_lane.Enter("GPU status extras"))
        {
            GpcVoltages.Reading? gpc = null;
            try { gpc = GpcLocked(); } catch (InvalidOperationException) { }
            IReadOnlyDictionary<int, uint>? clocks = null;
            try { clocks = PowerSplitReader.ReadClocks(Hardware, Session); } catch (Exception e) when (e is InvalidOperationException or NvApiException) { }
            IReadOnlyList<Clocktail.Domain.Clocks.ClientLimit>? locks = null;
            try { locks = Clocktail.Domain.Clocks.ClientLimitsLayout.Read(Hardware, Session); } catch (Exception e) when (e is InvalidOperationException or InvalidDataException or NvApiException) { }
            return (gpc, clocks, locks, ThermChannels.MemoryC(Hardware, Session));
        }
    }

    /// <summary>Any other read of the driver, in the same lane as every read above (a read that writes nothing needs no
    /// broker and no elevation, as the CLI's reads do). What <paramref name="f"/> throws reaches the caller.</summary>
    public T WithDriver<T>(Func<NvClient, GpuSession, T> f)
    {
        using (_lane.Enter("a driver read")) return f(Hardware, Session);
    }

    /// <summary>A broker op for this GPU, with the refusal code and whether the card can have changed
    /// (<see cref="WriteOutcome"/>; null for the ops that only read). A service that cannot be reached wrote nothing; one
    /// that stops answering after the request went out may have. <paramref name="key"/>: the request's
    /// <see cref="BrokerRequest.Key"/> (for an experiment "crash", the trial the run measured).</summary>
    public BrokerAnswer Broker(string op, string? kind = null, string? value = null, string? key = null, string? expectedProfileFingerprint = null)
    {
        bool reads = op is BrokerRequest.OpPing or BrokerRequest.OpOwnership || kind is "show" or "saved" or "preview" or "preview-adopt" or "alive" or "quiet" or "flight" or "tuning-state";
        BrokerResponse? r;
        // Ping is service-wide and remains available when the worker cannot open a GPU.
        try { r = BrokerClient.TryCall(new BrokerRequest(op, op == BrokerRequest.OpPing ? null : StableId,
            Kind: kind, Key: key, Value: value, ExpectedProfileFingerprint: expectedProfileFingerprint)); }
        catch (Exception e) when (e is IOException or InvalidDataException or ObjectDisposedException or TimeoutException)
        {
            return new(false, null, $"the Clocktail service stopped answering after the request was sent ({e.Message}); {WriteOutcome.ReadFirst}",
                "no_answer", reads ? null : WriteOutcome.Unknown);
        }
        if (r == null)
            return new(false, null, "the Clocktail service does not answer: if it was never installed, call install_service (one UAC prompt); otherwise check the ClocktailBroker scheduled task",
                BrokerCode.BrokerUnreachable, reads ? null : WriteOutcome.None);
        return new(r.Ok, r.Result, r.Error ?? (r.Ok ? null : r.Code ?? "failed"), r.Code, reads ? null : WriteOutcome.Of(r.Ok, r.Code, r.Result));
    }

    /// <summary>Disposal leaves the driver unopened if it was never used.</summary>
    public void Dispose() => Volatile.Read(ref _connection)?.Manager.Dispose();
}

public static class SampleQuantiles
{
    public static double? At(List<double> buf, double q)
    {
        if (buf.Count == 0) return null;
        buf.Sort();
        return Math.Round(buf[(int)Math.Clamp(Math.Round(q * (buf.Count - 1)), 0, buf.Count - 1)], 1);
    }

    public static (double? P10, double? P50, double? P90) P10P50P90<T>(IReadOnlyList<T> items, Func<T, double?> pick, List<double> buf)
    {
        buf.Clear();
        for (int i = 0; i < items.Count; i++)
            if (pick(items[i]) is { } v) buf.Add(v);
        if (buf.Count == 0) return (null, null, null);
        buf.Sort();
        int n = buf.Count - 1;
        return (
            Math.Round(buf[(int)Math.Clamp(Math.Round(0.1 * n), 0, n)], 1),
            Math.Round(buf[(int)Math.Clamp(Math.Round(0.5 * n), 0, n)], 1),
            Math.Round(buf[(int)Math.Clamp(Math.Round(0.9 * n), 0, n)], 1));
    }

    public static double? P50<T>(IReadOnlyList<T> items, Func<T, double?> pick, List<double> buf)
    {
        buf.Clear();
        for (int i = 0; i < items.Count; i++)
            if (pick(items[i]) is { } v) buf.Add(v);
        return At(buf, 0.5);
    }

    public static double? Avg<T>(IReadOnlyList<T> items, Func<T, double?> pick)
    {
        double sum = 0;
        int n = 0;
        for (int i = 0; i < items.Count; i++)
            if (pick(items[i]) is { } v) { sum += v; n++; }
        return n == 0 ? null : Math.Round(sum / n, 1);
    }
}

internal sealed record StressStat(
    double? clock_mhz, double? nvvdd_mv, double? msvdd_mv, double? board_w,
    double? nvvdd_w, double? nvvdd_a, double? msvdd_w, double? msvdd_a,
    double? xbar_mhz, double? sys_mhz, double? video_mhz, double? memory_mhz,
    double? temp_c, double? memory_c, double? vram_used_gib, double? gpc_mean_mv, double? gpc_min_mv);

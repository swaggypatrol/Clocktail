using System.Diagnostics;
using System.Text.Json;
using Clocktail.Domain.Broker;
using Clocktail.Domain.Fps;
using Clocktail.Domain.Lab;
using Clocktail.Domain.Profiles;

namespace Clocktail.Lab;

/// <summary>Only adjacent loaded foreground samples enter the time span. A gap or a pause
/// restarts the warmup. The comparison uses the first complete interval, never the fastest one.</summary>
public sealed class GameFrameWindow(DateTimeOffset anchor, long anchorQpc, long frequency)
{
    private readonly List<FlightSample> _span = [];
    private DateTimeOffset Start => _span[0].At.AddSeconds(GameBenchmark.WarmupSeconds);
    private DateTimeOffset End => Start.AddSeconds(GameBenchmark.PlaySeconds);
    public bool Complete => _span.Count > 0 && _span[^1].At >= End;
    public double PlayedSeconds => _span.Count == 0 ? 0 : Math.Clamp((_span[^1].At - Start).TotalSeconds, 0, GameBenchmark.PlaySeconds);
    public long StartQpc => Complete ? checked(anchorQpc + (long)Math.Round((Start - anchor).TotalSeconds * frequency)) :
        throw new InvalidOperationException("no continuous frame measurement");

    public void Add(FlightSample a, FlightSample b)
    {
        if (Complete || a.At < anchor) return;
        if (_span.Count == 0 || _span[^1].At != a.At)
        {
            _span.Clear();
            _span.Add(a);
        }
        _span.Add(b);
    }

    public bool Ready(DateTimeOffset now, long nowQpc)
    {
        if (frequency <= 0 || Math.Abs((now - anchor).TotalSeconds - (nowQpc - anchorQpc) / (double)frequency) > 0.2)
            throw new InvalidDataException("system clock changed during frame capture");
        if (now - anchor > TimeSpan.FromSeconds(GameBenchmark.CaptureSeconds - 3))
            throw new InvalidDataException("no complete foreground benchmark window before frame capture expired");
        return Complete && (now - End).TotalSeconds >= 2; // let ETW deliver the tail
    }

    public RenderLoad[] Loads()
    {
        if (!Complete) throw new InvalidOperationException("frame measurement is incomplete");
        var result = new RenderLoad[GameBenchmark.BlockCount];
        for (int i = 0; i < result.Length; i++)
        {
            var from = Start.AddSeconds(i * GameBenchmark.BlockSeconds);
            var to = from.AddSeconds(GameBenchmark.BlockSeconds);
            var samples = _span.Where(s => s.At >= from && s.At < to).ToArray();
            var stats = LoadClocks.FromLoaded(samples) ?? throw new InvalidDataException("missing clocks during game capture");
            result[i] = new(stats.CoreMhz, stats.XbarMhz, stats.SysMhz, samples.Max(s => s.TempC)!.Value,
                LabRunner.P50(samples.Select(s => s.Watts))!.Value, samples.Length);
        }
        return result;
    }
}

public partial class AutoTuneJob
{
    protected virtual long GameCounter => Stopwatch.GetTimestamp();

    // The broker alone starts its pinned PresentMon build. Stop by exact path even on cancel,
    // reset or exceptions. A capture for a replacement trial or an unrelated watch is left alone.
    private sealed class Capture(AutoTuneJob owner, ExperimentTrial trial, string name) : IDisposable
    {
        private string? _path;
        private int _pid;
        public GameFrameWindow? Window { get; private set; }
        public GameTrace? Trace { get; private set; }

        public void Start(ObservedGame process)
        {
            if (Window != null) return;
            var r = owner.Broker("trial-start", JsonSerializer.Serialize(new { pid = process.Pid }),
                BrokerRequest.OpFps, trial.Id);
            if (r is not { Ok: true, Result: { } root } || !root.TryGetProperty("path", out var path) ||
                path.ValueKind != JsonValueKind.String || path.GetString() is not { Length: > 0 } file)
                throw new InvalidOperationException(r?.Error ?? "PresentMon did not start. No game performance result.");
            _path = file;
            _pid = process.Pid;
            Window = new(owner.GameNow, owner.GameCounter, Stopwatch.Frequency);
        }

        public void Pair(FlightSample a, FlightSample b) => Window?.Add(a, b);

        public bool Poll()
        {
            if (Trace != null) return true;
            if (_path == null || Window == null || !Window.Ready(owner.GameNow, owner.GameCounter)) return false;
            var file = _path;
            var ended = Close();
            if (ended is not { Ok: true, Result: { } result } || !result.TryGetProperty("stopped", out var stop) ||
                stop.ValueKind != JsonValueKind.True)
                throw new InvalidOperationException("the frame capture expired or was replaced. The result was discarded");
            if (new FileInfo(file).Length > 128L * 1024 * 1024)
                throw new InvalidDataException("frame capture exceeded the comparison budget");
            Trace = GameBenchmark.Read(File.ReadLines(file), trial.Id!, name, _pid, Window.StartQpc, Stopwatch.Frequency, Window.Loads());
            return true;
        }

        private BrokerResponse? Close()
        {
            if (_path == null) return null;
            var r = owner.Broker("stop", JsonSerializer.Serialize(new { path = _path }), BrokerRequest.OpFps);
            if (r?.Ok == true) _path = null;
            return r;
        }
        public void Dispose() => Close();
    }
}

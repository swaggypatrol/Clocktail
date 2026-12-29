using Clocktail.Hw;

namespace Clocktail.Lab;

/// <summary>One look at the card through NVML: what the load ran at. Null fields where NVML did not answer.</summary>
public sealed record LabSample(double T, int Phase, double? BoardW, uint? TempC, uint? SmMhz, uint? MemMhz, uint? UtilPct,
    int? PState = null, double? LimitW = null, int? MarginC = null);

public interface ISampler : IDisposable
{
    LabSample Read(double t, int phase);
}

public interface ITemperatureSensor : IDisposable
{
    uint? ReadTemperature();
    int? ReadMargin() => null;
}

/// <summary>
/// NVML on the GPU the CUDA engine runs on, matched by PCI address (the two number cards differently; NVML writes an
/// 8-digit domain, CUDA a 4-digit one). Reads only.
/// </summary>
public sealed class NvmlSampler : ISampler, ITemperatureSensor
{
    private readonly NvmlApi _nvml;
    private readonly nint _h;

    public NvmlSampler(string cudaPciBusId)
    {
        _nvml = NvmlApi.Load();
        try
        {
            var handles = Enumerable.Range(0, checked((int)_nvml.DeviceCount())).Select(i => _nvml.HandleByIndex((uint)i));
            _h = GpuSelection.Select(handles, "NVML", cudaPciBusId, h => _nvml.Pci(h).BusId);
        }
        catch
        {
            _nvml.Dispose();
            throw;
        }
    }

    public LabSample Read(double t, int phase)
    {
        T? Try<T>(Func<T> f) where T : struct { try { return f(); } catch (NvmlException) { return null; } }
        return new(t, phase, Try(() => _nvml.PowerUsageMw(_h) / 1000.0), Try(() => _nvml.TemperatureC(_h)),
            Try(() => _nvml.ClockMhz(_h, NvmlClock.Graphics)), Try(() => _nvml.ClockMhz(_h, NvmlClock.Memory)), Try(() => _nvml.Utilization(_h).Gpu),
            _nvml.PerformanceState(_h), Try(() => _nvml.PowerEnforcedMw(_h) / 1000.0), ReadMargin());
    }

    public int? ReadMargin() => _nvml.MarginTemperatureC(_h);

    public uint? ReadTemperature()
    {
        try { return _nvml.TemperatureC(_h); } catch (NvmlException) { return null; }
    }

    /// <summary>Video memory in use and in all, bytes (NVML's _v2 count: the driver's reservation left out); null when unread.</summary>
    public (ulong Used, ulong Total)? Vram()
    {
        try { var m = _nvml.Memory(_h); return (m.Used, m.Total); } catch (NvmlException) { return null; }
    }

    /// <summary>The pids with a graphics context on this GPU (nvidia-smi's G / C+G); null when the driver does not say.</summary>
    public IReadOnlyList<uint>? GraphicsPids()
    {
        try { return _nvml.GraphicsPids(_h); } catch (NvmlException) { return null; }
    }

    public void Dispose() => _nvml.Dispose();

    internal ulong ClockEventReasons() => _nvml.ThrottleReasons(_h);
}

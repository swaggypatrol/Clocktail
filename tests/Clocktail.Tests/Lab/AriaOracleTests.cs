using Bwt.Workloads;
using Bwt.Contracts;
using System.Text.Json;
using Clocktail.Domain.Lab;
using Clocktail.Lab;
using Clocktail.Mcp;

namespace Clocktail.Tests.Lab;

public sealed class AriaOracleTests
{
    [Theory]
    [InlineData(45, 30, 1.0, true, true)]
    [InlineData(45, 10, 1.0, true, false)]
    [InlineData(45, 35, 0.9, false, false)]
    [InlineData(17, 14, 1.0, false, true)]
    public void C01_report_preserves_checked_work_and_separates_oracle_success_from_dwell(
        int seconds, int busy, double fraction, bool complete, bool dwell)
    {
        var run = new RunResult("c01", Outcome.Pass, new Execution(true, "CUDA", null, 1000, 1000, 1000, 0, 5,
            busy * 1_000_000_000L, seconds * 1_000_000_000L, 40_000_000, null),
            new Validation("cpu", 8192, CheckScope.Full, fraction, 0, 0, 0, 0, 0, null), 1000, null, null, []);
        var start = DateTime.UnixEpoch;
        var phase = C01Command.ReportPhase("pass", start, start.AddSeconds(seconds), 70, 1, 45, 5, 0, null, run);
        var raw = JsonSerializer.SerializeToElement(new { verdict = "pass", pci = TuneFixture.Pci,
            phases = new[] { phase }, reasons = Array.Empty<string>() }, BwtJson.Indented);
        var read = raw.Deserialize<LabResult>(LabJson.Options)!;
        var p = Assert.Single(read.Phases);
        Assert.Equal(LabPhase.C01, p.Kind);
        Assert.Equal(start, p.StartedUtc);
        Assert.Equal(start.AddSeconds(seconds), p.FinishedUtc);
        Assert.Equal(1000, p.Launches);
        Assert.Equal(fraction == 1, p.OracleVerified);
        Assert.Equal(dwell, p.VfWindows?.Count == 1);
        var plan = LabTestPlan.Create("aria", seconds: 45);
        Assert.Equal(complete, TuningTools.CompletedSchedule(plan, raw));
        Assert.Equal(complete, plan.Stages[0].CoveredBy("c01", p.Seconds, p.Completed, p.Launches, p.ComparedLaunches,
            p.OracleVerified == true));
    }

    [Fact]
    public void Only_a_full_check_of_all_completed_C01_batches_can_confirm_a_trial()
    {
        var run = new RunResult("c01", Outcome.Pass, new Execution(true, "CUDA", null, 5, 5, 1000, 0, 5, 50_000_000,
            60_000_000, 10_000_000, null), new Validation("cpu", 8192, CheckScope.Full, 1, 0, 0, 0, 0, 0, null), 5, null, null, []);
        Assert.True(C01Command.FullOracle(run));
        Assert.False(C01Command.FullOracle(run with { Batches = 6 }));
        Assert.False(C01Command.FullOracle(run with { Execution = run.Execution with { GpuEventElapsedNs = null } }));
        Assert.False(C01Command.FullOracle(run with { Validation = run.Validation with { FullyCheckedFraction = 0.99 } }));
        Assert.False(C01Command.FullOracle(run with { Validation = run.Validation with { CheckScope = CheckScope.Sampled } }));
        Assert.False(C01Command.FullOracle(run with { Validation = run.Validation with { StaleOrMissingCount = 1 } }));
    }

    [Fact]
    public void Scalar_and_vector_oracles_agree_bit_for_bit()
    {
        foreach (int accumulators in new[] { 8, 16, 32 })
        foreach (int hash in new[] { 8, 32 })
        foreach (ulong nonce in new[] { 0UL, 1UL, 0x5eed5eed5eed5eedUL, ulong.MaxValue })
        foreach (uint cls in new[] { 0u, 1u, 31u })
        foreach (uint segments in new[] { 0u, 1u, 3u, 100u })
        {
            var scalar = C01Kernel.Reference(nonce, cls, accumulators, segments, scalar: true, hashInterval: hash);
            var vector = C01Kernel.Reference(nonce, cls, accumulators, segments, scalar: false, hashInterval: hash);
            Assert.Equal(scalar.H, vector.H);
            Assert.Equal(scalar.XBits, vector.XBits);
        }
    }

    [Theory]
    [InlineData("none")]
    [InlineData("device_bit_flip")]
    [InlineData("non_finite")]
    [InlineData("comparator_fixture")]
    [InlineData("skip_output")]
    [InlineData("short_output")]
    [InlineData("stale_epoch")]
    [InlineData("replay_previous")]
    public void Oracle_detects_corruption_missing_outputs_and_replays(string fault)
    {
        const int n = 257, acc = 16, classes = 32, blocks = 2;
        const uint epoch = 2;
        const ulong nonce = 123;
        var refs = new uint[classes * acc];
        var refH = new uint[classes];
        for (int k = 0; k < classes; k++)
        {
            var expected = C01Kernel.Reference(nonce, (uint)k, acc, 3, hashInterval: 8);
            expected.XBits.CopyTo(refs, k * acc); refH[k] = expected.H;
        }
        var values = new uint[n * acc]; var hashes = new uint[n]; var tags = new uint[blocks]; var wanted = refs.ToArray();
        ulong actualNonce = fault == "replay_previous" ? nonce - 1 : nonce;
        for (int tid = 0; tid < n; tid++)
        {
            var expected = C01Kernel.Reference(actualNonce, (uint)(tid % classes), acc, 3, hashInterval: 8);
            for (int a = 0; a < acc; a++) values[a * n + tid] = expected.XBits[a];
            hashes[tid] = expected.H;
        }
        for (int b = 0; b < blocks; b++) tags[b] = Hash.Tag(fault == "stale_epoch" ? epoch - 1 : epoch, actualNonce, (uint)b, 0);
        if (fault == "device_bit_flip") values[n * acc / 3] ^= 1u << 17;
        if (fault == "non_finite") values[n * acc / 2] = 0x7fc00000;
        if (fault == "comparator_fixture") wanted[0] ^= 1u << 5;
        if (fault == "skip_output") { Array.Fill(values, C01Fp32Fma.OutSentinel); Array.Fill(hashes, C01Fp32Fma.OutSentinel); Array.Clear(tags); }
        if (fault == "short_output") { for (int a = 0; a < acc; a++) values[a * n + 256] = C01Fp32Fma.OutSentinel; hashes[256] = C01Fp32Fma.OutSentinel; tags[1] = 0; }
        var result = C01Kernel.Compare(values, hashes, tags, wanted, refH, n, acc, classes, epoch, nonce, 0,
            C01Fp32Fma.OutSentinel, 0, "test");
        Assert.Equal(fault == "none", result.Clean);
    }

    [Fact]
    public void Class_parallel_oracle_agrees_bit_for_bit_with_per_class_reference()
    {
        const uint classes = 32;
        foreach (int accumulators in new[] { 8, 16, 32 })
        foreach (int hash in new[] { 8, 32 })
        foreach (ulong nonce in new[] { 0UL, 1UL, 0x5eed5eed5eed5eedUL })
        foreach (uint segments in new[] { 0u, 1u, 3u, 25u })
        {
            var actualBits = new uint[classes * accumulators];
            var actualH = new uint[classes];
            C01Kernel.ReferenceAllClasses(nonce, classes, accumulators, segments, actualBits, actualH, hashInterval: hash);
            for (int k = 0; k < classes; k++)
            {
                var (expectedBits, expectedH) = C01Kernel.Reference(nonce, (uint)k, accumulators, segments, hashInterval: hash);
                Assert.Equal(expectedH, actualH[k]);
                Assert.Equal(expectedBits, actualBits.AsSpan(k * accumulators, accumulators).ToArray());
            }
        }
    }
}

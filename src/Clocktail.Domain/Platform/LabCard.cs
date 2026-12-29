namespace Clocktail.Domain.Platform;

/// <summary>
/// The names the lab's background jobs and the MCP server that starts them agree on, per card: the mutex one job holds for
/// its whole life (one job at a time on a card), and the one the server holds around a job's preflight and start (two agents
/// that both found the card free cannot both start one). Local names: the jobs and the server run in the person's session.
/// </summary>
public static class LabCard
{
    // An idle desktop can retain more than 4 GiB on a large card. Only extend the
    // allowance at or below 15% busy, up to a quarter of VRAM, capped at 8 GiB.
    public static bool BusyMemory(ulong? usedMib, ulong? totalMib, double? busyPct) =>
        usedMib > (busyPct is >= 0 and <= 15 ? Math.Clamp((totalMib ?? 0) / 4, 4096UL, 8192UL) : 4096UL);

    public static string JobMutex(string stableId) => $@"Local\Clocktail.Lab.{stableId}";
    public static string StartMutex(string stableId) => $@"Local\Clocktail.LabStart.{stableId}";
}

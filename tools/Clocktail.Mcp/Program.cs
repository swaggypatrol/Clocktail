using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Clocktail.Domain.Platform;
using Clocktail.Mcp;

// The agent starts the relay, which loads no driver library and runs this program again as the worker that does: a
// worker that dies in the driver (or leaves because the driver went away) is started again and the agent keeps its
// tools (Relay). CLOCKTAIL_MCP_DIRECT=1 runs the server in this process instead.
bool worker = args.Contains("--worker");
bool lite = LiteMode.On(args, Environment.GetEnvironmentVariable(LiteMode.Variable));
if (!worker && OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("CLOCKTAIL_MCP_DIRECT") != "1" && Environment.ProcessPath is { } self)
{
    // Every worker inherits the resolved mode, including replacements after a driver restart.
    Environment.SetEnvironmentVariable(LiteMode.Variable, lite ? "lite" : "full");
    return Relay.Run(self);
}

// stdio is the protocol: every log line goes to stderr, never to stdout.
var builder = Host.CreateApplicationBuilder(args.Where(a => a is not ("--worker" or "--lite" or "--full")).ToArray());
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Services.AddSingleton<Card>();
builder.Services.AddSingleton<Residency>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Residency>());
builder.Services.AddSingleton<LiveWatch>();
builder.Services.AddHostedService<Heartbeat>();
if (worker) builder.Services.AddHostedService<DriverWatch>();
var server = builder.Services.AddMcpServer(o =>
    {
        o.ServerInfo = new() { Name = "clocktail-mcp", Version = ReleaseVersion.Current };
        o.ServerInstructions = lite ? ManualTools.LiteInstructions : ManualTools.Instructions;
    })
    .WithStdioServerTransport().WithTools<TuningTools>().WithTools<SettingsTools>().WithTools<LiveTools>().WithTools<ManualTools>();
if (lite)
    server.WithRequestFilters(f => f.AddListToolsFilter(next => async (request, ct) =>
    {
        var list = await next(request, ct);
        list.Tools = [.. list.Tools.Where(t => LiteMode.Tools.Contains(t.Name))];
        return list;
    }));
_ = Task.Run(UpdateCheck.Latest);   // ask npm once at start, so the first card_report need not wait
var host = builder.Build();
// A save from the curve editor window still in flight (its curve on the card, the keep not done) gets up to 30 s to finish
// before the worker stops under the window (the agent disconnected, the relay ended it).
host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() => Clocktail.Mcp.CurveEditor.EditorState.WaitForSave(TimeSpan.FromSeconds(30)));
await host.RunAsync();
return 0;

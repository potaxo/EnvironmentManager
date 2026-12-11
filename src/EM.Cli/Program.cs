using System.Text;
using System.Text.Json;
using EM.Core;
using EM.Runtime;
using EM.Windows;

Console.OutputEncoding = Encoding.UTF8;
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, signal) => { signal.Cancel = true; cancellation.Cancel(); };
var ct = cancellation.Token;
var platform = new WindowsPlatform();
var runtime = new EnvironmentRuntime(platform, new ConfigurationStore(Environment.GetEnvironmentVariable("EM_DATA_DIRECTORY")));
var json = args is not ["help"] && args.Length > 0;
if (!json)
{
    Console.WriteLine("""
        Environment Manager
        em status
        em apps list | running
        em apps inspect <name-or-id>
        em apps add <exe-or-lnk> [name]
        em apps start <name-or-id>
        em apps close <name-or-id> windows|exit
        em modes list
        em modes preview <name-or-id>
        em modes apply <name-or-id>
        em history
        """);
    return 0;
}

try
{
    object result = args switch
    {
        ["status"] => await StatusAsync(),
        ["apps", "list"] => await ListAsync(false),
        ["apps", "running"] => await ListAsync(true),
        ["apps", "inspect", var id] => await InspectAsync(id),
        ["apps", "add", var path] => await RegisterAsync(path, null),
        ["apps", "add", var path, var name] => await RegisterAsync(path, name),
        ["apps", "start", var id] => await runtime.ApplyApplicationAsync(id, DesiredState.Running, "CLI", ct),
        ["apps", "close", var id, "windows"] => await runtime.ApplyApplicationAsync(id, DesiredState.CloseWindows, "CLI", ct),
        ["apps", "close", var id, "exit"] => await runtime.ApplyApplicationAsync(id, DesiredState.ExitApplication, "CLI", ct),
        ["modes", "list"] => runtime.ReadConfiguration().Configuration.Modes,
        ["modes", "preview", var id] => await runtime.PreviewAsync(id, ct),
        ["modes", "apply", var id] => await runtime.ApplyModeAsync(id, "CLI", ct),
        ["history"] => runtime.ReadConfiguration().Configuration.History,
        _ => throw new ArgumentException("Unknown command. Run em help.")
    };
    WriteJson(result);
    return (result switch
    {
        OperationResult operation => operation.Outcome,
        ModeResult mode => mode.Outcome,
        _ => OperationOutcome.Success
    }) switch
    {
        OperationOutcome.Success or OperationOutcome.AlreadySatisfied => 0,
        OperationOutcome.Cancelled => 130,
        _ => 2
    };
}
catch (OperationCanceledException)
{
    WriteJson(new { outcome = "Cancelled" });
    return 130;
}
catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
{
    WriteJson(new { error = ex.Message });
    return 1;
}

static void WriteJson(object value) => Console.WriteLine(JsonSerializer.Serialize(value, ConfigurationStore.Json));

async Task<object> ListAsync(bool running)
{
    var snapshot = await runtime.SnapshotAsync(true, ct);
    return snapshot.Applications.Where(app => !running || app.Observation.Processes.Count > 0)
        .Select(app => new
        {
            app.Definition.Id, app.Definition.Name, app.Definition.Kind, app.Definition.Source,
            app.Definition.Aumid, app.Definition.Executable, app.Observation.State,
            processes = app.Observation.Processes.Count, windows = app.Observation.Windows.Count
        }).ToArray();
}

async Task<ApplicationSummary> InspectAsync(string id)
{
    var snapshot = await runtime.SnapshotAsync(true, ct);
    var matches = snapshot.Applications.Where(app => ApplicationIdentity.Same(app.Definition.Id, id) ||
        ApplicationIdentity.Same(app.Definition.Aumid, id) || ApplicationIdentity.Same(app.Definition.Name, id)).ToArray();
    return matches.Length == 1 ? matches[0] : throw new ArgumentException(matches.Length == 0
        ? "Application was not found." : "Multiple applications match. Use the application ID.");
}

async Task<object> StatusAsync()
{
    var snapshot = await runtime.SnapshotAsync(false, ct);
    return new
    {
        snapshot.System.Timestamp, snapshot.System.CpuPercent, snapshot.System.TotalMemory, snapshot.System.AvailableMemory,
        applications = snapshot.Applications.Count, running = snapshot.Applications.Count(app => app.Observation.Processes.Count > 0),
        lastMode = snapshot.LastModePlan?.Mode.Name, lastModeSatisfied = snapshot.LastModePlan?.IsSatisfied,
        lastOperation = snapshot.Data.Configuration.History.FirstOrDefault(), snapshot.Data.Notice
    };
}

async Task<ApplicationDefinition> RegisterAsync(string path, string? name)
{
    var app = await platform.CreateRegistrationAsync(path, name, ct) ??
        throw new ArgumentException("Select an executable or a shortcut to a supported executable.");
    await runtime.SaveApplicationAsync(app, ct);
    return app;
}

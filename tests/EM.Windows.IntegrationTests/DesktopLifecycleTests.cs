using EM.Core;
using EM.Runtime;

namespace EM.Windows.IntegrationTests;

public sealed class DesktopLifecycleTests
{
    public static bool DesktopEnabled => Environment.GetEnvironmentVariable("EM_RUN_DESKTOP_TESTS") == "1";
    public static bool PackageEnabled => Environment.GetEnvironmentVariable("EM_RUN_CALCULATOR_TEST") == "1";

    [Theory(SkipUnless = nameof(DesktopEnabled), Skip = "Set EM_RUN_DESKTOP_TESTS=1 in an interactive Windows session.")]
    [InlineData("normal", OperationOutcome.Success, ApplicationState.NotRunning)]
    [InlineData("minimized", OperationOutcome.Success, ApplicationState.NotRunning)]
    [InlineData("multiple", OperationOutcome.Success, ApplicationState.NotRunning)]
    [InlineData("modal", OperationOutcome.Blocked, ApplicationState.AwaitingUserInteraction)]
    [InlineData("background", OperationOutcome.PartialSuccess, ApplicationState.BackgroundRunning)]
    public async Task ControlledWin32Application(string scenario, OperationOutcome expected, ApplicationState state)
    {
        var ct = TestContext.Current.CancellationToken;
        var lease = Path.GetTempFileName();
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixture", "EM.Windows.Fixture.exe");
        var app = ApplicationDefinition.Win32("EM Win32 fixture", fixture, "Test") with { StartArguments = [scenario, lease] };
        var platform = new WindowsPlatform();
        var lifecycle = new LifecycleController(platform);
        Assert.True(File.Exists(fixture));
        var registered = await platform.CreateRegistrationAsync(fixture, app.Name, ct);
        Assert.Equal(app.Id, registered?.Id);
        try
        {
            var started = await lifecycle.ApplyAsync(app, DesiredState.WindowOpen, TimeSpan.FromSeconds(8), ct);
            Assert.True(started.Outcome == OperationOutcome.Success, started.ToString());
            if (scenario == "minimized")
                Assert.False(Assert.Single(started.After.Windows).Minimized);
            var duplicate = await lifecycle.ApplyAsync(app, DesiredState.Running, TimeSpan.FromSeconds(8), ct);
            Assert.Equal(OperationOutcome.AlreadySatisfied, duplicate.Outcome);
            Assert.Single(duplicate.After.Processes);
            if (scenario == "multiple")
                Assert.Equal(2, duplicate.After.Windows.Count);
            var closed = await lifecycle.ApplyAsync(app, DesiredState.ExitApplication, TimeSpan.FromSeconds(3), ct);
            Assert.True(closed.Outcome == expected, closed.ToString());
            Assert.Equal(state, closed.After.State);
        }
        finally
        {
            File.Delete(lease);
            for (var i = 0; i < 25; i++)
            {
                if (ApplicationIdentity.Inspect(app, await platform.ObserveAsync(CancellationToken.None)).State == ApplicationState.NotRunning)
                    break;
                await Task.Delay(100, CancellationToken.None);
            }
        }
    }

    [Fact(SkipUnless = nameof(DesktopEnabled), Skip = "Set EM_RUN_DESKTOP_TESTS=1 in an interactive Windows session.")]
    public async Task TwoRuntimesApplyModesWithoutDuplicatingRequests()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Environment.GetEnvironmentVariable("EM_TEST_DIRECTORY") ?? Path.GetTempPath(),
            "em-modes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var lease = Path.Combine(directory, "fixture.lease");
        await File.WriteAllTextAsync(lease, "", ct);
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixture", "EM.Windows.Fixture.exe");
        var app = ApplicationDefinition.Win32("EM mode fixture", fixture, "Test") with { StartArguments = ["normal", lease] };
        var platform = new WindowsPlatform();
        var store = new ConfigurationStore(directory);
        var primary = new EnvironmentRuntime(platform, store);
        var secondary = new EnvironmentRuntime(new WindowsPlatform(), new ConfigurationStore(directory));
        try
        {
            await primary.SaveApplicationAsync(app, ct);
            var show = await primary.SaveModeAsync(new("", "Show fixture", [new(app.Id, DesiredState.WindowOpen)]), ct);
            var stop = await primary.SaveModeAsync(new("", "Stop fixture", [new(app.Id, DesiredState.ExitApplication)]), ct);
            Assert.Equal(PlanAction.Start, Assert.Single((await primary.PreviewAsync(show.Id, ct)).Items).Action);
            var start = await Task.WhenAll(primary.ApplyModeAsync(show.Id, "Test", ct), secondary.ApplyModeAsync(show.Id, "Test", ct));
            Assert.Contains(start, result => result.Outcome == OperationOutcome.Success);
            Assert.Contains(start, result => result.Outcome == OperationOutcome.AlreadySatisfied);
            var observed = ApplicationIdentity.Inspect(app, await platform.ObserveAsync(ct));
            Assert.Single(observed.Processes);
            Assert.Single(observed.Windows);
            var close = await Task.WhenAll(primary.ApplyModeAsync(stop.Id, "Test", ct), secondary.ApplyModeAsync(stop.Id, "Test", ct));
            Assert.Contains(close, result => result.Outcome == OperationOutcome.Success);
            Assert.Contains(close, result => result.Outcome == OperationOutcome.AlreadySatisfied);
            Assert.True((await primary.PreviewAsync(stop.Id, ct)).IsSatisfied);
            Assert.Equal(8, store.Read().Configuration.History.Count);
        }
        finally
        {
            File.Delete(lease);
            for (var i = 0; i < 25; i++)
            {
                if (ApplicationIdentity.Inspect(app, await platform.ObserveAsync(CancellationToken.None)).State == ApplicationState.NotRunning)
                    break;
                await Task.Delay(100, CancellationToken.None);
            }
            foreach (var file in Directory.EnumerateFiles(directory))
                File.Delete(file);
            Directory.Delete(directory);
        }
    }

    [Fact(SkipUnless = nameof(PackageEnabled), Skip = "Set EM_RUN_CALCULATOR_TEST=1 for a disposable Calculator session.")]
    public async Task DiscoverStartAndClosePackagedCalculator()
    {
        const string aumid = "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App";
        var ct = TestContext.Current.CancellationToken;
        var platform = new WindowsPlatform();
        var lifecycle = new LifecycleController(platform);
        var apps = await platform.DiscoverAsync(ct);
        var app = Assert.Single(apps, item => ApplicationIdentity.Same(item.Aumid, aumid));
        var before = ApplicationIdentity.Inspect(app, await platform.ObserveAsync(ct));
        Assert.SkipWhen(before.State != ApplicationState.NotRunning, $"Calculator already has activity: {before.State}.");
        var started = await lifecycle.ApplyAsync(app, DesiredState.WindowOpen, TimeSpan.FromSeconds(12), ct);
        Assert.True(started.Outcome == OperationOutcome.Success, started.ToString());
        Assert.Equal(OperationOutcome.AlreadySatisfied,
            (await lifecycle.ApplyAsync(app, DesiredState.Running, TimeSpan.FromSeconds(6), ct)).Outcome);
        var closed = await lifecycle.ApplyAsync(app, DesiredState.CloseWindows, TimeSpan.FromSeconds(8), ct);
        Assert.True(closed.Outcome == OperationOutcome.Success, closed.ToString());
        Assert.Empty(closed.After.Windows);
    }
}

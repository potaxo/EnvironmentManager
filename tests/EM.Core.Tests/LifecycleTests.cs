using EM.Core;
using EM.Runtime;

namespace EM.Core.Tests;

public sealed class LifecycleTests
{
    private static readonly ApplicationDefinition App = ApplicationDefinition.Win32("Editor", "Editor.exe", "Test");
    private static readonly ProcessObservation Process = new(12, DateTimeOffset.UtcNow, "Editor", App.Executable,
        null, null, null, null, null);
    private static readonly WindowObservation Window = new(123, 12, 12, 7, "Editor", "Test", true, false);
    private static readonly SystemObservation Stopped = new(DateTimeOffset.UtcNow, [], [], true);
    private static readonly SystemObservation Open = Stopped with { Processes = [Process], Windows = [Window] };
    private static readonly SystemObservation Background = Open with { Windows = [] };

    [Fact]
    public async Task RunningClosedAndIgnoredTargetsDoNotDispatch()
    {
        var platform = new TestPlatform(Open);
        Assert.Equal(OperationOutcome.AlreadySatisfied, (await Apply(platform, DesiredState.Running)).Outcome);
        platform.Current = Stopped;
        Assert.Equal(OperationOutcome.AlreadySatisfied, (await Apply(platform, DesiredState.ExitApplication)).Outcome);
        var checks = platform.Checks;
        Assert.Equal(OperationOutcome.AlreadySatisfied, (await Apply(platform, DesiredState.Ignore)).Outcome);
        Assert.Equal(checks, platform.Checks);
        Assert.Equal(0, platform.Starts + platform.Closes);
    }

    [Fact]
    public async Task UnknownStateBlocksApplicationControl()
    {
        var inaccessible = Process with { Executable = null, IdentityReadable = false };
        var platform = new TestPlatform(Stopped with { Processes = [inaccessible] });
        Assert.Equal(OperationOutcome.Blocked, (await Apply(platform, DesiredState.Running)).Outcome);
        Assert.Equal(OperationOutcome.Blocked, (await Apply(platform, DesiredState.ExitApplication)).Outcome);
        Assert.Equal(0, platform.Starts + platform.Closes);
    }

    [Fact]
    public async Task ApplicationExitUsesClientProcessAndReportsDeniedAccess()
    {
        var app = ApplicationDefinition.Win32("Launcher-based app", "Launcher.exe", "Test") with
        {
            AdditionalExecutables = ["Client.exe"],
            RequiresElevation = true
        };
        var client = Process with { Name = "Client", Executable = "Client.exe" };
        var platform = new TestPlatform(Open with { Processes = [client] })
        {
            CloseResult = new("WM_CLOSE", false, "Windows blocked the window message.", true)
        };
        var ct = TestContext.Current.CancellationToken;
        var controller = new LifecycleController(platform);
        var plan = LifecycleController.Plan(app, DesiredState.ExitApplication, ApplicationIdentity.Inspect(app, platform.Current));
        Assert.Equal(PlanAction.RequestClose, plan.Action);
        var denied = await controller.ApplyAsync(app, DesiredState.ExitApplication, TimeSpan.FromSeconds(1), ct);
        Assert.Equal(OperationOutcome.Blocked, denied.Outcome);
        Assert.Equal(ApplicationState.WindowOpen, denied.After.State);
        Assert.Equal("WM_CLOSE", denied.Method);

        platform.Current = platform.Current with
        {
            Processes = [client with { Executable = null, IdentityReadable = false, AccessDenied = true }]
        };
        denied = await controller.ApplyAsync(app, DesiredState.ExitApplication, TimeSpan.FromSeconds(1), ct);
        Assert.Equal(OperationOutcome.Blocked, denied.Outcome);
        Assert.Equal(ApplicationState.AccessDenied, denied.After.State);
        Assert.Equal(1, platform.Closes);
    }

    [Fact]
    public async Task ClosingWindowsAndExitingHaveDifferentPostconditions()
    {
        var platform = new TestPlatform(Open) { AfterClose = Background };
        var result = await Apply(platform, DesiredState.ExitApplication, TimeSpan.FromMilliseconds(300));
        Assert.Equal(OperationOutcome.PartialSuccess, result.Outcome);
        Assert.Equal(ApplicationState.BackgroundRunning, result.After.State);
        Assert.Equal(OperationOutcome.AlreadySatisfied, (await Apply(platform, DesiredState.CloseWindows)).Outcome);
        Assert.Equal(1, platform.Closes);
    }

    [Fact]
    public async Task BackgroundSteamExitUsesTheExitAction()
    {
        var steam = App with { Adapter = ApplicationAdapter.SteamClient };
        var platform = new TestPlatform(Background) { AfterClose = Stopped };
        var plan = LifecycleController.Plan(steam, DesiredState.ExitApplication, ApplicationIdentity.Inspect(steam, Background));
        Assert.Equal(PlanAction.RequestClose, plan.Action);
        var result = await new LifecycleController(platform).ApplyAsync(steam, DesiredState.ExitApplication,
            TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.Equal(OperationOutcome.Success, result.Outcome);
        Assert.Equal(DesiredState.ExitApplication, platform.LastCloseTarget);
        Assert.Equal(ApplicationState.NotRunning, result.After.State);
    }

    [Fact]
    public async Task ExistingMinimizedWindowIsRestoredAndPresentedWithoutRestarting()
    {
        var minimized = Open with { Windows = [Window with { Minimized = true, Foreground = false }] };
        var platform = new TestPlatform(minimized);
        var result = await new LifecycleController(platform).ApplyAsync(App, DesiredState.WindowOpen,
            TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal(OperationOutcome.Success, result.Outcome);
        Assert.False(Assert.Single(result.After.Windows).Minimized);
        Assert.True(Assert.Single(result.After.Windows).Foreground);
        Assert.Equal(new[] { false, true }, platform.PresentRequests);
        Assert.Equal(0, platform.Starts);
    }

    [Fact]
    public async Task TimeoutAndCancellationReturnStructuredResults()
    {
        var platform = new TestPlatform(Stopped);
        Assert.Equal(OperationOutcome.TimedOut,
            (await Apply(platform, DesiredState.Running, TimeSpan.FromMilliseconds(250))).Outcome);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var controller = new LifecycleController(platform);
        Assert.Equal(OperationOutcome.Cancelled,
            (await controller.ApplyAsync(App, DesiredState.Running, TimeSpan.FromSeconds(1), cancelled.Token)).Outcome);
        Assert.Equal(1, platform.Starts);
    }

    [Fact]
    public async Task ModalConfirmationStopsFurtherRequests()
    {
        var platform = new TestPlatform(Open) { AfterClose = Open with { Windows = [Window with { HasModalPopup = true }] } };
        Assert.Equal(OperationOutcome.Blocked, (await Apply(platform, DesiredState.ExitApplication)).Outcome);
        Assert.Equal(OperationOutcome.Blocked, (await Apply(platform, DesiredState.ExitApplication)).Outcome);
        Assert.Equal(1, platform.Closes);
    }

    [Fact]
    public void MatchingUsesPathPackageEntryAndVerifiedProcessIdentity()
    {
        Assert.False(ApplicationIdentity.Match(App, Process with { Executable = "Elsewhere/Editor.exe" }));
        Assert.False(ApplicationIdentity.Match(App, Process with { StartedAt = null }));
        var packaged = App with { Aumid = "Example!Editor", PackageFamily = "Example", Kind = ApplicationKind.Packaged };
        var sibling = Process with { Aumid = "Example!Other", PackageFamily = "Example" };
        Assert.False(ApplicationIdentity.Match(packaged, sibling));
        Assert.True(ApplicationIdentity.Match(packaged, sibling with { Aumid = "example!editor" }));
        Assert.False(ApplicationIdentity.Match(packaged, sibling with { Aumid = null, Executable = "msedgewebview2.exe" }));
        Assert.False(ApplicationIdentity.Match(packaged, sibling with { Aumid = "example!editor", Executable = "msedgewebview2.exe" }));
    }

    [Fact]
    public async Task ModesRecordPartialResultsAndIgnoreUnconfiguredApps()
    {
        using var data = new TemporaryData();
        var ct = TestContext.Current.CancellationToken;
        var platform = new TestPlatform(Stopped) { AfterStart = Open };
        var runtime = new EnvironmentRuntime(platform, data.Store);
        var mode = await runtime.SaveModeAsync(new("", "Work",
            [new(App.Id, DesiredState.Running), new("missing", DesiredState.ExitApplication)]), ct);
        Assert.Equal(PlanAction.Start, (await runtime.PreviewAsync(mode.Id, ct)).Items[0].Action);
        Assert.Equal(0, platform.Starts);
        var result = await runtime.ApplyModeAsync(mode.Id, "Test", ct);
        Assert.Equal(OperationOutcome.PartialSuccess, result.Outcome);
        Assert.Equal(OperationOutcome.Success, result.Results[0].Outcome);
        Assert.Equal(OperationOutcome.Blocked, result.Results[1].Outcome);
        Assert.Equal(mode.Id, data.Store.Read().Configuration.LastModeId);
        Assert.Equal(1, platform.Starts);
        Assert.Equal(0, platform.Closes);
        Assert.False(result.FinalPlan!.IsSatisfied);
    }

    [Fact]
    public async Task SavingTargetsAndRenamingPreserveConcurrentEdits()
    {
        using var data = new TemporaryData();
        var ct = TestContext.Current.CancellationToken;
        var platform = new TestPlatform(Background);
        var runtime = new EnvironmentRuntime(platform, data.Store);
        var other = new EnvironmentRuntime(platform, new(data.Store.DirectoryPath));
        var mode = await runtime.SaveModeAsync(new("", "VR", [new(App.Id, DesiredState.Running)]), ct);
        await Task.WhenAll(runtime.UpdateModeTargetsAsync(mode.Id, [new(App.Id, DesiredState.WindowOpen)], ct),
            other.UpdateModeTargetsAsync(mode.Id, [new("extra", DesiredState.Running)], ct),
            other.RenameModeAsync(mode.Id, " VR Setup ", ct));
        var saved = Assert.Single(data.Store.Read().Configuration.Modes);
        Assert.Equal(mode.Id, saved.Id);
        Assert.Equal("VR Setup", saved.Name);
        var plan = await runtime.PreviewAsync(saved.Id, ct);
        Assert.Equal(DesiredState.WindowOpen, Assert.Single(plan.Items, item => item.ApplicationId == App.Id).Target);
        Assert.Contains(plan.Items, item => item.ApplicationId == "extra" && item.Target == DesiredState.Running);
        await runtime.UpdateModeTargetsAsync(mode.Id, [new("extra", DesiredState.Ignore)], ct);
        Assert.Equal(App.Id, Assert.Single(Assert.Single(data.Store.Read().Configuration.Modes).Rules).ApplicationId);
        var secondMode = await runtime.SaveModeAsync(new("", "Study", []), ct);
        await Assert.ThrowsAsync<ArgumentException>(() => runtime.RenameModeAsync(secondMode.Id, "vr setup", ct));
        Assert.Contains(data.Store.Read().Configuration.Modes, item => item.Id == secondMode.Id && item.Name == "Study");
        Assert.Equal(0, platform.Starts + platform.Closes);
    }

    [Fact]
    public async Task TwoRuntimeInstancesSerializeAndReinspectBeforeStarting()
    {
        using var data = new TemporaryData();
        var ct = TestContext.Current.CancellationToken;
        var platform = new TestPlatform(Stopped) { AfterStart = Open };
        var runtime = new EnvironmentRuntime(platform, data.Store);
        var second = new EnvironmentRuntime(platform, new(data.Store.DirectoryPath));
        var results = await Task.WhenAll(runtime.ApplyApplicationAsync(App.Id, DesiredState.Running, "Test", ct),
            second.ApplyApplicationAsync(App.Id, DesiredState.Running, "Test", ct));
        Assert.Contains(results, result => result.Outcome == OperationOutcome.Success);
        Assert.Contains(results, result => result.Outcome == OperationOutcome.AlreadySatisfied);
        Assert.Equal(1, platform.Starts);
        Assert.Equal(2, data.Store.Read().Configuration.History.Count);
    }

    [Fact]
    public async Task CorruptPrimaryRecoversBackupAndPreservesBrokenFile()
    {
        using var data = new TemporaryData();
        var ct = TestContext.Current.CancellationToken;
        var runtime = new EnvironmentRuntime(new TestPlatform(Stopped), data.Store);
        await runtime.SaveSettingsAsync(new(RefreshSeconds: 11), ct);
        await runtime.SaveSettingsAsync(new(RefreshSeconds: 12), ct);
        await File.WriteAllTextAsync(data.Store.ConfigurationPath, "{ invalid", ct);
        Assert.Equal(11, data.Store.Read().Configuration.Settings.RefreshSeconds);
        Assert.NotNull(data.Store.Read().Notice);
        await runtime.SaveSettingsAsync(new(RefreshSeconds: 15), ct);
        Assert.Equal(15, data.Store.Read().Configuration.Settings.RefreshSeconds);
        Assert.Single(Directory.EnumerateFiles(data.Store.DirectoryPath, "*.invalid-*"));
    }

    [Fact]
    public async Task InitialSystemThemeIsSavedAndSubsequentDefaultsDoNotOverwriteIt()
    {
        using var data = new TemporaryData();
        var ct = TestContext.Current.CancellationToken;
        await data.Store.InitializeThemeAsync(ThemePreference.Dark, ct);
        var restarted = new ConfigurationStore(data.Store.DirectoryPath);
        Assert.Equal(ThemePreference.Dark, (await restarted.InitializeThemeAsync(ThemePreference.Light, ct)).Configuration.Settings.Theme);
        var runtime = new EnvironmentRuntime(new TestPlatform(Stopped), restarted);
        await runtime.SaveSettingsAsync(new(ThemePreference.Light, RefreshSeconds: 12), ct);
        var settings = (await data.Store.InitializeThemeAsync(ThemePreference.Dark, ct)).Configuration.Settings;
        Assert.Equal(ThemePreference.Light, settings.Theme);
        Assert.Equal(12, settings.RefreshSeconds);
    }

    [Fact]
    public async Task AdministratorStartupPreferenceDefaultsOffAndSurvivesSettingsWrites()
    {
        using var data = new TemporaryData();
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(data.Store.DirectoryPath);
        await File.WriteAllTextAsync(data.Store.ConfigurationPath,
            """{"version":1,"settings":{},"modes":[],"applications":[],"history":[],"lastModeId":null}""", ct);
        Assert.False(data.Store.Read().Configuration.EnableAdministratorOnStartup);
        var platform = new TestPlatform(Stopped);
        var first = new EnvironmentRuntime(platform, data.Store);
        var reopened = new ConfigurationStore(data.Store.DirectoryPath);
        var second = new EnvironmentRuntime(platform, reopened);
        await Task.WhenAll(first.SaveAdministratorStartupPreferenceAsync(true, ct),
            second.SaveSettingsAsync(new(ThemePreference.Dark, RefreshSeconds: 9), ct));
        var saved = reopened.Read().Configuration;
        Assert.True(saved.EnableAdministratorOnStartup);
        Assert.Equal(9, saved.Settings.RefreshSeconds);
        await second.SaveAdministratorStartupPreferenceAsync(false, ct);
        Assert.False(data.Store.Read().Configuration.EnableAdministratorOnStartup);
    }

    private static Task<OperationResult> Apply(TestPlatform platform, DesiredState state, TimeSpan? duration = null) =>
        new LifecycleController(platform).ApplyAsync(App, state, duration ?? TimeSpan.FromSeconds(1), default);

    private sealed class TestPlatform(SystemObservation initial) : IApplicationPlatform
    {
        public int Starts, Closes, Checks;
        public SystemObservation Current = initial;
        public SystemObservation? AfterStart, AfterClose;
        public DispatchResult? CloseResult;
        public DesiredState? LastCloseTarget;
        public List<bool> PresentRequests { get; } = [];

        public Task<IReadOnlyList<ApplicationDefinition>> DiscoverAsync(CancellationToken ct, SystemObservation? observed = null) =>
            Task.FromResult<IReadOnlyList<ApplicationDefinition>>([App]);
        public Task<SystemObservation> ObserveAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Checks++;
            return Task.FromResult(Current);
        }
        public async Task<DispatchResult> RequestStartAsync(ApplicationDefinition application, bool reactivate, CancellationToken ct)
        {
            Starts++;
            await Task.Delay(30, ct);
            Current = AfterStart ?? Current;
            return new("Start", true);
        }
        public Task<DispatchResult> RequestCloseAsync(ApplicationDefinition application, ApplicationObservation observed,
            DesiredState target, CancellationToken ct)
        {
            Closes++;
            LastCloseTarget = target;
            Current = AfterClose ?? Current;
            return Task.FromResult(CloseResult ?? new DispatchResult("Close", true));
        }

        public Task<DispatchResult> PresentWindowAsync(ApplicationDefinition application, ApplicationObservation observed,
            bool requestForeground, CancellationToken ct)
        {
            PresentRequests.Add(requestForeground);
            Current = Current with
            {
                Windows = Current.Windows.Select(window => window with
                    { Minimized = false, Foreground = window.Foreground || requestForeground }).ToArray()
            };
            return Task.FromResult(new DispatchResult("Present window", true));
        }
    }

    private sealed class TemporaryData : IDisposable
    {
        public ConfigurationStore Store { get; } = new(Path.Combine(
            Environment.GetEnvironmentVariable("EM_TEST_DIRECTORY") ?? Path.GetTempPath(), "em-tests-" + Guid.NewGuid().ToString("N")));
        public void Dispose()
        {
            if (Directory.Exists(Store.DirectoryPath))
            {
                foreach (var file in Directory.EnumerateFiles(Store.DirectoryPath))
                    File.Delete(file);
                Directory.Delete(Store.DirectoryPath);
            }
        }
    }
}

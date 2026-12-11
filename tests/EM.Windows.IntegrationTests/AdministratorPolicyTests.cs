using EM.Core;

namespace EM.Windows.IntegrationTests;

public sealed class AdministratorPolicyTests
{
    [Fact]
    public void AdministrativeTargetsRequireTheCanonicalExecutableAndIdentity()
    {
        var taskManager = Assert.IsType<ApplicationDefinition>(AdministrativeTargets.Resolve(AdministrativeApp.TaskManager));
        Assert.Equal(AdministrativeApp.TaskManager, AdministrativeTargets.Match(taskManager));
        Assert.Null(AdministrativeTargets.Match(taskManager with { Id = "user-entry" }));
        Assert.Null(AdministrativeTargets.Match(taskManager with { Executable = @"C:UsersPublicTaskmgr.exe" }));
        Assert.Null(AdministrativeTargets.Match(taskManager with { Aumid = "different-app" }));
        Assert.Null(AdministrativeTargets.Resolve((AdministrativeApp)100));
        var windowsFeatures = Assert.IsType<ApplicationDefinition>(AdministrativeTargets.Resolve(AdministrativeApp.WindowsFeatures));
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "OptionalFeatures.exe"), windowsFeatures.Executable);
        Assert.True(windowsFeatures.RequiresElevation);
    }

    [Fact]
    public async Task AdministratorFramesRejectAnOversizedMessageBeforeReadingItsPayload()
    {
        var ct = TestContext.Current.CancellationToken;
        using var stream = new MemoryStream([0, 0, 1, 0]);
        await Assert.ThrowsAsync<InvalidDataException>(() => AdminFrames.ReadAsync<AdminRequest>(stream, ct));
    }
}

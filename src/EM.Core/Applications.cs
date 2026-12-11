using System.Security.Cryptography;
using System.Text;

namespace EM.Core;

public enum ApplicationKind { Unknown, Win32, Packaged, PackagedDesktop, Uwp, Background, Service }
public enum ApplicationState { Unknown, AccessDenied, NotRunning, WindowOpen, BackgroundRunning, AwaitingUserInteraction }
public enum DesiredState { Ignore, Running, WindowOpen, CloseWindows, ExitApplication }
public enum OperationOutcome { AlreadySatisfied, Success, PartialSuccess, Failed, TimedOut, Cancelled, Blocked }
public enum ApplicationAdapter { Default, SteamClient }

public sealed record ApplicationDefinition(string Id, string Name, ApplicationKind Kind, string Source,
    string? Executable = null, string? Aumid = null, string? PackageFamily = null, string? PackageFullName = null,
    string? Shortcut = null, IReadOnlyList<string>? AdditionalExecutables = null, string? Notes = null,
    string? Publisher = null, string? InstallPath = null, string? PackageRuntime = null, string? PackageTrust = null,
    string? IconPath = null, string? WorkingDirectory = null, IReadOnlyList<string>? StartArguments = null,
    bool Pinned = false, uint? SteamAppId = null, bool RequiresElevation = false,
    ApplicationAdapter Adapter = ApplicationAdapter.Default)
{
    public static ApplicationDefinition Win32(string name, string executable, string source, string? shortcut = null) =>
        new(StableId("win32", executable), name, ApplicationKind.Win32, source, Executable: executable, Shortcut: shortcut);

    public static string StableId(string kind, string identity) =>
        $"{kind}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToUpperInvariant())))[..24]}";
}

public sealed record ProcessObservation(int Pid, DateTimeOffset? StartedAt, string Name, string? Executable,
    string? Aumid, string? PackageFamily, long? WorkingSet, long? PrivateMemory, TimeSpan? ProcessorTime,
    bool IdentityReadable = true, string? PackageFullName = null, bool AccessDenied = false);

public sealed record WindowObservation(long Handle, int OwnerPid, int AppPid, uint ThreadId, string ClassName,
    string Title, bool Foreground, bool HasModalPopup, DateTimeOffset? OwnerStartedAt = null, bool Minimized = false);

public sealed record SystemObservation(DateTimeOffset Timestamp, IReadOnlyList<ProcessObservation> Processes,
    IReadOnlyList<WindowObservation> Windows, bool WindowEnumerationSucceeded,
    double? CpuPercent = null, long? TotalMemory = null, long? AvailableMemory = null);

public sealed record ApplicationObservation(ApplicationState State, IReadOnlyList<ProcessObservation> Processes,
    IReadOnlyList<WindowObservation> Windows, string? Detail = null)
{
    public static ApplicationObservation Unknown(string? detail = null) => new(ApplicationState.Unknown, [], [], detail);
}

public static class ApplicationIdentity
{
    public static bool Same(string? first, string? second) => first is not null && second is not null &&
        StringComparer.OrdinalIgnoreCase.Equals(first, second);

    public static bool Match(ApplicationDefinition app, ProcessObservation process)
    {
        if (process.StartedAt is null || !process.IdentityReadable)
            return false;
        if (app.Aumid is not null)
        {
            var entryMatches = PackageExecutableMatches(app, process);
            return Same(app.Aumid, process.Aumid) &&
                   (app.Executable is null || process.Executable is null || entryMatches) ||
                   process.Aumid is null && Same(app.PackageFamily, process.PackageFamily) && entryMatches;
        }

        return process.PackageFamily is null && (Same(app.Executable, process.Executable) ||
            app.AdditionalExecutables?.Any(path => Same(path, process.Executable)) == true);
    }

    private static bool PackageExecutableMatches(ApplicationDefinition app, ProcessObservation process)
    {
        if (Same(app.Executable, process.Executable))
            return true;
        if (app.Executable is null || app.InstallPath is null || process.Executable is null ||
            process.PackageFullName is null || !Same(app.PackageFamily, process.PackageFamily))
            return false;
        var separator = Path.DirectorySeparatorChar;
        var versionedFolder = separator + process.PackageFullName + separator;
        var index = process.Executable.IndexOf(versionedFolder, StringComparison.OrdinalIgnoreCase);
        return index >= 0 && Same(Path.GetRelativePath(app.InstallPath, app.Executable),
            process.Executable[(index + versionedFolder.Length)..]);
    }

    public static ApplicationObservation Inspect(ApplicationDefinition app, SystemObservation snapshot)
    {
        var matching = snapshot.Processes.Where(process => Match(app, process)).ToArray();
        var pids = matching.Select(process => process.Pid).ToHashSet();
        var windows = snapshot.Windows.Where(window => pids.Contains(window.AppPid)).ToArray();
        if (windows.Length > 0)
            return new(windows.Any(window => window.HasModalPopup) ? ApplicationState.AwaitingUserInteraction :
                ApplicationState.WindowOpen, matching, windows);
        if (!snapshot.WindowEnumerationSucceeded)
            return new(ApplicationState.Unknown, matching, windows, "Window enumeration was unavailable.");

        var uncertain = snapshot.Processes.FirstOrDefault(process =>
            (!process.IdentityReadable || process.StartedAt is null) &&
                (Same(Path.GetFileNameWithoutExtension(app.Executable), process.Name) ||
                 app.AdditionalExecutables?.Any(path => Same(Path.GetFileNameWithoutExtension(path), process.Name)) == true) ||
            !pids.Contains(process.Pid) && process.Aumid is null && Same(app.PackageFamily, process.PackageFamily) &&
                (app.Executable is null || process.Executable is null || PackageExecutableMatches(app, process)));
        if (uncertain is not null)
            return uncertain.AccessDenied
                ? new(ApplicationState.AccessDenied, matching, windows,
                    $"Windows denied access to a possible related process ({uncertain.Name}, PID {uncertain.Pid}).")
                : new(ApplicationState.Unknown, matching, windows, "A possible related process could not be identified.");

        return new(matching.Length > 0 ? ApplicationState.BackgroundRunning : ApplicationState.NotRunning, matching, windows);
    }
}

public sealed record DispatchResult(string Method, bool Requested, string? Detail = null, bool AccessDenied = false);

public interface IApplicationPlatform
{
    Task<IReadOnlyList<ApplicationDefinition>> DiscoverAsync(CancellationToken ct, SystemObservation? observed = null);
    Task<SystemObservation> ObserveAsync(CancellationToken ct);
    async Task<ApplicationObservation> InspectAsync(ApplicationDefinition app, CancellationToken ct,
        SystemObservation? observed = null) =>
        ApplicationIdentity.Inspect(app, observed ?? await ObserveAsync(ct).ConfigureAwait(false));
    Task<DispatchResult> RequestStartAsync(ApplicationDefinition app, bool reactivate, CancellationToken ct);
    Task<DispatchResult> RequestCloseAsync(ApplicationDefinition app, ApplicationObservation observed, DesiredState target, CancellationToken ct);
    Task<DispatchResult> PresentWindowAsync(ApplicationDefinition app, ApplicationObservation observed,
        bool requestForeground, CancellationToken ct);
}

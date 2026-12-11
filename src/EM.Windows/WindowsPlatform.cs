using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using EM.Core;

namespace EM.Windows;

public sealed class WindowsPlatform : IApplicationPlatform
{
    private readonly WindowsObservation observation = new();
    public AdministratorSession? Administration { get; init; }

    public async Task<IReadOnlyList<ApplicationDefinition>> DiscoverAsync(CancellationToken ct, SystemObservation? observed = null)
    {
        var snapshot = observed ?? await ObserveAsync(ct);
        return await RunStaAsync(() => WindowsCatalog.Discover(snapshot, ct), ct);
    }

    public Task<SystemObservation> ObserveAsync(CancellationToken ct) =>
        Task.Run(() => observation.Capture(ct), ct);

    internal Task<ApplicationObservation> InspectDirectWindowTargetAsync(ApplicationDefinition app, CancellationToken ct) =>
        Task.Run(() => ApplicationIdentity.Inspect(app, observation.Capture(ct,
            Path.GetFileNameWithoutExtension(app.Executable))), ct);

    public async Task<ApplicationObservation> InspectAsync(ApplicationDefinition app, CancellationToken ct,
        SystemObservation? observed = null)
    {
        if (ActiveTarget(app) is { } target)
        {
            try
            {
                var reply = await Administration!.RequestAsync(target, AdministrativeAction.Inspect, ct).ConfigureAwait(false);
                return reply.Observation ?? ApplicationObservation.Unknown(reply.Error ?? "No elevated observation was received.");
            }
            catch (IOException ex) { return ApplicationObservation.Unknown(ex.Message); }
        }
        return ApplicationIdentity.Inspect(app, observed ?? await ObserveAsync(ct).ConfigureAwait(false));
    }

    private AdministrativeApp? ActiveTarget(ApplicationDefinition app) =>
        Administration is { RoutesAdministrativeRequests: true } ? AdministrativeTargets.Match(app) : null;

    private async Task<DispatchResult> RequestAdministrativeAsync(AdministrativeApp target, AdministrativeAction action, CancellationToken ct)
    {
        try
        {
            var reply = await Administration!.RequestAsync(target, action, ct).ConfigureAwait(false);
            return reply.Dispatch ?? new("Administrator helper", false, reply.Error ?? "No administrator result was received.");
        }
        catch (IOException ex) { return new("Administrator helper", false, ex.Message); }
    }

    public Task<ApplicationDefinition?> CreateRegistrationAsync(string path, string? name, CancellationToken ct)
    {
        path = Path.GetFullPath(path);
        var displayName = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(path) : name.Trim();
        if (WindowsCatalog.IsExe(path) && File.Exists(path) && !WindowsCatalog.IsSharedHost(path))
            return Task.FromResult<ApplicationDefinition?>(SteamCatalog.EnrichClient(WindowsCatalog.RecognizeLeiGod(
                ApplicationDefinition.Win32(displayName, path, "Manual"))));
        if (Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
            return RunStaAsync(() => WindowsCatalog.ResolveShortcut(path, displayName, "Manual"), ct);
        return Task.FromResult<ApplicationDefinition?>(null);
    }

    public Task<DispatchResult> RequestStartAsync(ApplicationDefinition app, bool reactivate, CancellationToken ct) =>
        ActiveTarget(app) is { } target ? RequestAdministrativeAsync(target, AdministrativeAction.Start, ct) : RunStaAsync(() =>
        {
            var current = ApplicationIdentity.Inspect(app, observation.Capture(ct));
            var state = reactivate ? DesiredState.WindowOpen : DesiredState.Running;
            var action = LifecycleController.Plan(app, state, current).Action;
            if (action is not (PlanAction.Start or PlanAction.Reactivate))
                return new DispatchResult("Inspect", false, current.Detail ?? "Application state changed before launch.");

            using var user = WindowsIdentity.GetCurrent();
            if (new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
                return new DispatchResult("Launch", false, "Start EM without elevation to launch an application.", true);
            ct.ThrowIfCancellationRequested();
            if (app.Aumid is not null)
                return ActivatePackage(app.Aumid, ct);
            if (action == PlanAction.Reactivate && app.Adapter == ApplicationAdapter.SteamClient)
                return SteamCommand(app, "steam://open/main", "Steam open");
            if (!WindowsCatalog.IsExe(app.Executable) || WindowsCatalog.IsSharedHost(app.Executable!))
                return new DispatchResult("ShellExecute", false, "No supported executable is configured.");
            if (app.SteamAppId is uint steamId)
            {
                if (steamId == 0 || !File.Exists(app.Executable))
                    return new DispatchResult("Steam", false, "The Steam application's registered executable is missing. Refresh applications.");
                try
                {
                    using var launched = Process.Start(new ProcessStartInfo(FormattableString.Invariant($"steam://rungameid/{steamId}"))
                        { UseShellExecute = true });
                    return new DispatchResult("Steam", true);
                }
                catch (Win32Exception ex)
                {
                    return new DispatchResult("Steam", false, ex.Message, ex.NativeErrorCode is 5 or 740);
                }
            }
            if (app.Shortcut is not null)
            {
                var currentLink = WindowsCatalog.ResolveShortcut(app.Shortcut, app.Name, app.Source);
                if (!ApplicationIdentity.Same(currentLink?.Executable, app.Executable))
                    return new DispatchResult("ShellExecute", false, "The shortcut target changed. Register it again.");
            }

            try
            {
                var executable = app.Executable!;
                var startInfo = new ProcessStartInfo(app.Shortcut ?? executable)
                {
                    UseShellExecute = true,
                    WorkingDirectory = app.WorkingDirectory ?? Path.GetDirectoryName(executable) ?? ""
                };
                if (app.Shortcut is null)
                    foreach (var argument in app.StartArguments ?? [])
                        startInfo.ArgumentList.Add(argument);
                using var started = Process.Start(startInfo);
                return new DispatchResult("ShellExecute", true);
            }
            catch (Win32Exception ex)
            {
                return new DispatchResult("ShellExecute", false, ex.Message, ex.NativeErrorCode is 5 or 740);
            }
        }, ct);

    private static DispatchResult ActivatePackage(string aumid, CancellationToken ct)
    {
        const string method = "IApplicationActivationManager";
        object? manager = null;
        try
        {
            manager = Activator.CreateInstance(Type.GetTypeFromCLSID(
                new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"), throwOnError: true)!);
            ((IApplicationActivationManager)manager!).ActivateApplication(aumid, null, 0, out _);
            return new(method, true);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            ct.ThrowIfCancellationRequested();
            var primaryError = $"Activation returned HRESULT 0x{ex.HResult:X8}.";
            try
            {
                using var shell = Process.Start(new ProcessStartInfo($"shell:AppsFolder\\{aumid}") { UseShellExecute = true });
                return new("Shell AppsFolder", true);
            }
            catch (Win32Exception shellError)
            {
                return new(method, false, $"{primaryError} Shell AppsFolder returned {shellError.NativeErrorCode}.",
                    shellError.NativeErrorCode == 5 || ex.HResult == unchecked((int)0x80070005));
            }
        }
        finally { WindowsCatalog.Release(manager); }
    }

    public Task<DispatchResult> RequestCloseAsync(ApplicationDefinition app, ApplicationObservation observed,
        DesiredState target, CancellationToken ct) => ActiveTarget(app) is { } elevated
        ? RequestAdministrativeAsync(elevated, AdministrativeAction.Close, ct) : Task.Run(() =>
    {
        if (target == DesiredState.ExitApplication && app.Adapter == ApplicationAdapter.SteamClient)
        {
            ct.ThrowIfCancellationRequested();
            var main = observed.Processes.FirstOrDefault(process => ApplicationIdentity.Same(process.Executable, app.Executable));
            if (main?.StartedAt is null)
                return new DispatchResult("Steam shutdown", true, "Waiting for Steam's remaining helper processes to exit.");
            var current = WindowsObservation.ReadProcess(main.Pid);
            return current.StartedAt == main.StartedAt && ApplicationIdentity.Same(current.Executable, app.Executable)
                ? SteamCommand(app, "-shutdown", "Steam shutdown")
                : new DispatchResult("Steam shutdown", false, "The Steam client changed before the exit request.");
        }
        const string method = "WM_CLOSE";
        if (observed.Processes.Any(process => process.Pid == Environment.ProcessId ||
            process.Executable is not null && WindowsCatalog.IsSharedHost(process.Executable)))
            return new DispatchResult(method, false, "The target includes the EM process or a shared Windows host.");

        var original = observed.Processes.ToDictionary(process => process.Pid);
        var accepted = 0;
        var denied = 0;
        foreach (var window in observed.Windows)
        {
            ct.ThrowIfCancellationRequested();
            if (!original.TryGetValue(window.AppPid, out var matched) || matched.StartedAt is null)
                continue;
            using var processHandle = Native.OpenProcess(0x1000, 0, matched.Pid);
            if (processHandle.IsInvalid)
            {
                if (Marshal.GetLastPInvokeError() == Native.AccessDenied)
                    denied++;
                continue;
            }
            var process = WindowsObservation.ReadProcess(processHandle, matched.Pid);
            if (process.StartedAt != matched.StartedAt || !ApplicationIdentity.Match(app, process))
                continue;

            var hwnd = (nint)window.Handle;
            var current = WindowsObservation.ReadWindow(hwnd, 0);
            if (!SameWindow(window, current))
                continue;
            if (current!.HasModalPopup)
                break;

            ct.ThrowIfCancellationRequested();
            if (Native.GetWindowThreadProcessId(hwnd, out var owner) != window.ThreadId || owner != window.OwnerPid)
                continue;
            if (Native.PostMessage(hwnd, 0x0010, 0, 0) != 0)
                accepted++;
            else if (Marshal.GetLastPInvokeError() == Native.AccessDenied)
                denied++;
        }
        var detail = denied > 0 ? $"Windows denied access to {denied} window target(s). A target running at higher integrity can block normal close requests." :
            accepted == 0 ? "No observed windows could be revalidated and closed." : null;
        return new DispatchResult(method, accepted > 0, detail, denied > 0);
    }, ct);

    public Task<DispatchResult> PresentWindowAsync(ApplicationDefinition app, ApplicationObservation observed,
        bool requestForeground, CancellationToken ct) => Task.Run(() =>
    {
        const string method = "Windows window activation";
        var original = observed.Processes.ToDictionary(process => process.Pid);
        foreach (var window in observed.Windows.OrderBy(window => window.Minimized))
        {
            ct.ThrowIfCancellationRequested();
            if (!original.TryGetValue(window.AppPid, out var matched) || matched.StartedAt is null)
                continue;
            using var handle = Native.OpenProcess(0x1000, 0, matched.Pid);
            if (handle.IsInvalid)
                continue;
            var process = WindowsObservation.ReadProcess(handle, matched.Pid);
            if (process.StartedAt != matched.StartedAt || !ApplicationIdentity.Match(app, process))
                continue;

            var hwnd = (nint)window.Handle;
            var current = WindowsObservation.ReadWindow(hwnd, Native.GetForegroundWindow());
            if (!SameWindow(window, current))
                continue;
            ct.ThrowIfCancellationRequested();
            if (Native.GetWindowThreadProcessId(hwnd, out var owner) != window.ThreadId || owner != window.OwnerPid)
                continue;
            var restored = current!.Minimized && Native.ShowWindowAsync(hwnd, requestForeground ? 9 : 4) != 0;
            var focused = requestForeground && (current.Foreground || Native.SetForegroundWindow(hwnd) != 0);
            return new DispatchResult(method, restored || focused,
                restored || focused ? null : "Windows did not accept the window activation request.");
        }
        return new DispatchResult(method, false, "No application window could be revalidated.");
    }, ct);

    private static bool SameWindow(WindowObservation original, WindowObservation? current) =>
        current is { OwnerStartedAt: not null } && current.OwnerStartedAt == original.OwnerStartedAt &&
        current.OwnerPid == original.OwnerPid && current.AppPid == original.AppPid &&
        current.ClassName == original.ClassName && current.ThreadId == original.ThreadId;

    private static DispatchResult SteamCommand(ApplicationDefinition app, string argument, string method)
    {
        if (!SteamCatalog.IsClient(app.Executable))
            return new(method, false, "The configured executable could not be verified as the Steam client.");
        using var user = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
            return new(method, false, "Run EM normally to send Steam commands.", true);
        try
        {
            var info = new ProcessStartInfo(app.Executable!)
            {
                WorkingDirectory = Path.GetDirectoryName(app.Executable)!,
                UseShellExecute = false
            };
            info.ArgumentList.Add(argument);
            using var process = Process.Start(info);
            return new(method, process is not null);
        }
        catch (Win32Exception ex)
        {
            return new(method, false, ex.Message, ex.NativeErrorCode is 5 or 740);
        }
    }

    private static Task<T> RunStaAsync<T>(Func<T> operation, CancellationToken ct)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                completion.TrySetResult(operation());
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { completion.TrySetCanceled(ct); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    [ComImport]
    [Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        void ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string? arguments, uint options, out uint processId);
    }
}

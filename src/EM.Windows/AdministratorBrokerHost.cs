using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Security.Principal;
using EM.Core;

namespace EM.Windows;

public static class AdministratorBrokerHost
{
    public static async Task<int> RunAsync(string[] arguments)
    {
        if (arguments is not [var pipeName, var id, var time] ||
            !pipeName.StartsWith("EM.Admin.", StringComparison.Ordinal) ||
            !Guid.TryParseExact(pipeName.AsSpan("EM.Admin.".Length), "N", out _) ||
            !int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var parentId) || parentId <= 0 ||
            !long.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out var parentTime))
            return 1;

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return 2;
            using var parent = Process.GetProcessById(parentId);
            using var current = Process.GetCurrentProcess();
            var parentImage = Path.GetFileName(parent.MainModule?.FileName);
            if (parent.SessionId != current.SessionId || parent.StartTime.ToUniversalTime().Ticks != parentTime ||
                !ApplicationIdentity.Same(parentImage, "EM.Desktop.exe") ||
                !SameUser(parentId, identity.User))
                return 2;

            using var lifetime = new CancellationTokenSource();
            EventHandler parentExited = (_, _) =>
            {
                try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
            };
            parent.Exited += parentExited;
            parent.EnableRaisingEvents = true;
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(10000, lifetime.Token).ConfigureAwait(false);
            if (Native.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverId) == 0 || serverId != parentId ||
                parent.HasExited)
                return 2;
            await AdminFrames.WriteAsync(pipe, new AdminReply(Ready: true), lifetime.Token).ConfigureAwait(false);

            var platform = new WindowsPlatform();
            while (!lifetime.IsCancellationRequested)
            {
                var request = await AdminFrames.ReadAsync<AdminRequest>(pipe, lifetime.Token).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                var reply = await DispatchAsync(platform, request, deadline.Token).ConfigureAwait(false);
                await AdminFrames.WriteAsync(pipe, reply, lifetime.Token).ConfigureAwait(false);
            }
            return 0;
        }
        catch (Exception ex) when (ex is EndOfStreamException or OperationCanceledException) { return 0; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or
            ArgumentException or UnauthorizedAccessException or Win32Exception or TimeoutException) { return 3; }
    }

    private static bool SameUser(int pid, SecurityIdentifier? sid)
    {
        using var process = Native.OpenProcess(0x1000, 0, pid);
        if (sid is null || process.IsInvalid || Native.OpenProcessToken(process, 0x0008, out var token) == 0)
            return false;
        using (token)
        using (var user = new WindowsIdentity(token.DangerousGetHandle()))
            return user.User is { } userSid && sid.Equals(userSid);
    }

    private static async Task<AdminReply> DispatchAsync(WindowsPlatform platform, AdminRequest request, CancellationToken ct)
    {
        if (AdministrativeTargets.Resolve(request.App) is not { } app || !Enum.IsDefined(request.Action))
            return new(Error: "This operation is not in the administrator helper's allowlist.");

        var observed = await platform.InspectDirectWindowTargetAsync(app, ct).ConfigureAwait(false);
        if (request.Action == AdministrativeAction.Inspect)
            return new(Observation: observed);
        if (observed.State is ApplicationState.Unknown or ApplicationState.AccessDenied or ApplicationState.AwaitingUserInteraction)
            return new(Dispatch: new("Administrator helper", false, observed.Detail ?? "The target cannot be safely operated on.",
                observed.State == ApplicationState.AccessDenied));
        if (request.Action == AdministrativeAction.Close)
        {
            var close = await platform.RequestCloseAsync(app, observed, DesiredState.ExitApplication, ct).ConfigureAwait(false);
            return new(Dispatch: close with { Method = "Administrator helper · " + close.Method });
        }
        if (observed.State != ApplicationState.NotRunning)
            return new(Dispatch: new("Administrator helper", false, "The application is already running."));
        ct.ThrowIfCancellationRequested();
        try
        {
            using var child = Process.Start(new ProcessStartInfo(app.Executable!)
            {
                WorkingDirectory = Environment.SystemDirectory,
                UseShellExecute = false
            });
            return new(Dispatch: new("Administrator helper · CreateProcess", child is not null));
        }
        catch (Win32Exception ex)
        {
            return new(Dispatch: new("Administrator helper · CreateProcess", false, ex.Message,
                ex.NativeErrorCode == Native.AccessDenied));
        }
    }
}

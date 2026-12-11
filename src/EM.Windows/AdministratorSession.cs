using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace EM.Windows;

public sealed class AdministratorSession : IDisposable
{
    private readonly object state = new();
    private readonly SemaphoreSlim requests = new(1, 1);
    private NamedPipeServerStream? connection;
    private CancellationTokenSource? starting;
    private bool disposed;
    private bool routesAdministrativeRequests;

    public bool IsEnabled { get { lock (state) return connection is not null; } }
    internal bool RoutesAdministrativeRequests { get { lock (state) return routesAdministrativeRequests; } }

    public async Task EnableAsync(CancellationToken ct)
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (state)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (connection is not null)
                return;
            if (starting is not null)
                throw new InvalidOperationException("The administrator helper is already starting.");
            starting = cancelled;
        }

        NamedPipeServerStream? server = null;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User ?? throw new UnauthorizedAccessException("The signed-in user could not be verified.");
            var access = new PipeSecurity();
            access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            access.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.FullControl, AccessControlType.Allow));
            var pipeName = $"EM.Admin.{Guid.NewGuid():N}";
            server = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, access);

            using var parent = Process.GetCurrentProcess();
            await Task.Run(() => AdministratorInstallation.Start(pipeName, parent, sid), cancelled.Token)
                .ConfigureAwait(false);
            using var connectDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancelled.Token);
            connectDeadline.CancelAfter(TimeSpan.FromSeconds(10));
            await server.WaitForConnectionAsync(connectDeadline.Token).ConfigureAwait(false);
            if (Native.GetNamedPipeClientProcessId(server.SafePipeHandle, out var pid) == 0 ||
                !AdministratorInstallation.IsInstalledBroker(pid))
                throw new UnauthorizedAccessException("The administrator helper's process did not match the session.");
            var greeting = await AdminFrames.ReadAsync<AdminReply>(server, connectDeadline.Token).ConfigureAwait(false);
            if (!greeting.Ready)
                throw new UnauthorizedAccessException("The administrator helper could not verify this session.");

            lock (state)
            {
                cancelled.Token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(disposed, this);
                connection = server;
                routesAdministrativeRequests = true;
                server = null;
            }
        }
        catch (OperationCanceledException) when (!cancelled.IsCancellationRequested)
        {
            throw new IOException("The administrator helper did not connect in time.");
        }
        finally
        {
            server?.Dispose();
            lock (state)
                starting = null;
        }
    }

    public void Disable()
    {
        NamedPipeServerStream? closing;
        lock (state)
        {
            starting?.Cancel();
            closing = connection;
            connection = null;
            routesAdministrativeRequests = false;
        }
        closing?.Dispose();
    }

    internal async Task<AdminReply> RequestAsync(AdministrativeApp target, AdministrativeAction action, CancellationToken ct)
    {
        await requests.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            NamedPipeServerStream pipe;
            lock (state)
                pipe = connection ?? throw new IOException("The administrator session has ended.");

            ct.ThrowIfCancellationRequested();
            // Once sent, read the reply even if the caller cancels so the next request stays in sync.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            AdminReply reply;
            try
            {
                await AdminFrames.WriteAsync(pipe, new AdminRequest(target, action), deadline.Token).ConfigureAwait(false);
                reply = await AdminFrames.ReadAsync<AdminReply>(pipe, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
            {
                // A request may have been sent before the read failed. Never reuse a broken exchange.
                lock (state)
                    if (ReferenceEquals(connection, pipe))
                        connection = null;
                pipe.Dispose();
                ct.ThrowIfCancellationRequested();
                throw new IOException("The administrator helper disconnected during the request.", ex);
            }
            ct.ThrowIfCancellationRequested();
            return reply;
        }
        finally { requests.Release(); }
    }

    public void Dispose()
    {
        lock (state)
            disposed = true;
        Disable();
    }
}

using System.Diagnostics;

namespace EM.Core;

public enum PlanAction { Ignore, AlreadySatisfied, Start, Reactivate, RestoreWindow, RequestClose, Blocked }

public sealed record PlanItem(string ApplicationId, string Name, DesiredState Target, ApplicationState State,
    PlanAction Action, string? Detail = null);

public sealed record OperationResult(string ApplicationId, string Name, DesiredState Target, DateTimeOffset StartedAt,
    TimeSpan Elapsed, ApplicationObservation Before, ApplicationObservation After, OperationOutcome Outcome,
    string? Method = null, string? Detail = null);

public sealed class LifecycleController(IApplicationPlatform platform)
{
    public static PlanItem Plan(ApplicationDefinition app, DesiredState target, ApplicationObservation observed)
    {
        var action = target switch
        {
            DesiredState.Ignore => PlanAction.Ignore,
            DesiredState.Running when observed.Processes.Count > 0 => PlanAction.AlreadySatisfied,
            DesiredState.WindowOpen when observed.Windows.Any(window => !window.Minimized) => PlanAction.AlreadySatisfied,
            _ when observed.State is ApplicationState.Unknown or ApplicationState.AccessDenied => PlanAction.Blocked,
            DesiredState.Running or DesiredState.WindowOpen when observed.State == ApplicationState.NotRunning =>
                app.Executable is not null || app.Aumid is not null ? PlanAction.Start : PlanAction.Blocked,
            DesiredState.WindowOpen when observed.State == ApplicationState.WindowOpen => PlanAction.RestoreWindow,
            DesiredState.WindowOpen when observed.State == ApplicationState.BackgroundRunning &&
                (app.Aumid is not null || app.Adapter == ApplicationAdapter.SteamClient) =>
                PlanAction.Reactivate,
            DesiredState.CloseWindows when observed.Windows.Count == 0 => PlanAction.AlreadySatisfied,
            DesiredState.ExitApplication when observed.State == ApplicationState.NotRunning => PlanAction.AlreadySatisfied,
            DesiredState.ExitApplication when observed.State == ApplicationState.BackgroundRunning &&
                app.Adapter == ApplicationAdapter.SteamClient => PlanAction.RequestClose,
            DesiredState.CloseWindows or DesiredState.ExitApplication when observed.State == ApplicationState.WindowOpen =>
                PlanAction.RequestClose,
            _ => PlanAction.Blocked
        };
        var detail = observed.Detail;
        if (action == PlanAction.Blocked && detail is null)
            detail = observed.State switch
            {
                ApplicationState.AwaitingUserInteraction => "A modal window is awaiting user interaction.",
                ApplicationState.BackgroundRunning => "No supported action for this background application and target.",
                _ => "No supported action for this application and target."
            };
        if (app.RequiresElevation && detail is null && action is PlanAction.RequestClose or PlanAction.Start)
            detail = action == PlanAction.RequestClose
                ? "This application runs elevated. Windows may deny a close request from a standard process."
                : "Windows may ask you to approve administrator access when this application starts.";
        if (target == DesiredState.ExitApplication && action == PlanAction.RequestClose &&
            app.Adapter == ApplicationAdapter.SteamClient)
            detail = "Ask the Steam client to exit, then verify that the client and its helpers have stopped.";
        return new(app.Id, app.Name, target, observed.State, action, detail);
    }

    public async Task<OperationResult> ApplyAsync(ApplicationDefinition app, DesiredState target,
        TimeSpan timeout, CancellationToken ct, bool requestForeground = true)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        var startedAt = DateTimeOffset.UtcNow;
        var elapsed = Stopwatch.StartNew();
        var before = ApplicationObservation.Unknown();
        var after = before;
        string? method = null;
        string? diagnostic = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);

        OperationResult Result(OperationOutcome outcome, string? detail = null) =>
            new(app.Id, app.Name, target, startedAt, elapsed.Elapsed, before, after, outcome, method, detail);

        async Task<OperationResult> WindowResultAsync(OperationOutcome outcome)
        {
            if (target != DesiredState.WindowOpen || !requestForeground ||
                after.Windows.Any(window => window.Foreground && !window.Minimized))
                return Result(outcome, diagnostic);

            var shown = await platform.PresentWindowAsync(app, after, true, deadline.Token);
            method = method is null || method == shown.Method ? shown.Method : $"{method} · {shown.Method}";
            if (shown.Requested)
                await Task.Delay(120, deadline.Token);
            after = await platform.InspectAsync(app, deadline.Token);
            if (!after.Windows.Any(window => !window.Minimized))
                return Result(OperationOutcome.Failed, "The application window could not be verified after activation.");
            return after.Windows.Any(window => window.Foreground && !window.Minimized)
                ? Result(outcome, diagnostic ?? "The window was brought to the foreground.")
                : Result(outcome, "The window is open. Windows did not grant foreground focus.");
        }

        try
        {
            if (target == DesiredState.Ignore)
                return Result(OperationOutcome.AlreadySatisfied, "Ignored by mode.");

            before = after = await platform.InspectAsync(app, deadline.Token);
            var plan = Plan(app, target, before);
            if (plan.Action == PlanAction.AlreadySatisfied)
                return await WindowResultAsync(OperationOutcome.AlreadySatisfied);
            if (plan.Action == PlanAction.Blocked)
                return Result(OperationOutcome.Blocked, plan.Detail);

            deadline.Token.ThrowIfCancellationRequested();
            var dispatch = plan.Action switch
            {
                PlanAction.RequestClose => await platform.RequestCloseAsync(app, before, target, deadline.Token),
                PlanAction.RestoreWindow => await platform.PresentWindowAsync(app, before, false, deadline.Token),
                _ => await platform.RequestStartAsync(app, target == DesiredState.WindowOpen, deadline.Token)
            };
            method = dispatch.Method;
            diagnostic = dispatch.Detail;
            var restored = plan.Action == PlanAction.RestoreWindow;
            do
            {
                after = await platform.InspectAsync(app, deadline.Token);
                var observedAction = Plan(app, target, after).Action;
                if (observedAction == PlanAction.AlreadySatisfied)
                    return await WindowResultAsync(OperationOutcome.Success);
                if (dispatch.AccessDenied)
                    return Result(OperationOutcome.Blocked, diagnostic ?? "Windows denied access to the target.");
                if (plan.Action == PlanAction.RequestClose && after.State == ApplicationState.AwaitingUserInteraction)
                    return Result(OperationOutcome.Blocked, "A modal window is awaiting user interaction.");
                if (!dispatch.Requested)
                    return Result(OperationOutcome.Failed, diagnostic);
                if (!restored && observedAction == PlanAction.RestoreWindow)
                {
                    var restore = await platform.PresentWindowAsync(app, after, false, deadline.Token);
                    method = $"{method} · {restore.Method}";
                    if (!restore.Requested)
                        return Result(OperationOutcome.Failed, restore.Detail);
                    restored = true;
                }

                await Task.Delay(180, deadline.Token);
            } while (true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Result(OperationOutcome.Cancelled, "The operation was cancelled.");
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return target == DesiredState.ExitApplication && before.Windows.Count > 0 &&
                after.State == ApplicationState.BackgroundRunning
                ? Result(OperationOutcome.PartialSuccess, "Windows closed, but associated processes remain.")
                : Result(OperationOutcome.TimedOut, diagnostic ?? "The target was not verified before the deadline.");
        }
        catch (UnauthorizedAccessException)
        {
            return Result(OperationOutcome.Blocked, "Windows denied access while inspecting or changing the target.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or
            System.Runtime.InteropServices.COMException or IOException or InvalidOperationException)
        {
            return Result(OperationOutcome.Failed, $"Windows operation failed (0x{ex.HResult:X8}).");
        }
    }
}

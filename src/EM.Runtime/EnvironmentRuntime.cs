using EM.Core;

namespace EM.Runtime;

public sealed record ApplicationSummary(ApplicationDefinition Definition, ApplicationObservation Observation);
public sealed record RuntimeSnapshot(ConfigurationRead Data, IReadOnlyList<ApplicationSummary> Applications,
    SystemObservation System, ModePlan? LastModePlan);

public sealed class EnvironmentRuntime(IApplicationPlatform platform, ConfigurationStore store)
{
    private readonly LifecycleController lifecycle = new(platform);
    private readonly SemaphoreSlim catalogGate = new(1, 1);
    private IReadOnlyList<ApplicationDefinition> catalog = [];
    private DateTimeOffset discoveredAt = DateTimeOffset.MinValue;

    public ConfigurationRead ReadConfiguration() => store.Read();

    public async Task<RuntimeSnapshot> SnapshotAsync(bool refresh, CancellationToken ct)
    {
        var data = store.Read();
        var system = await platform.ObserveAsync(ct).ConfigureAwait(false);
        var apps = await GetApplicationsAsync(data.Configuration, refresh, ct, system).ConfigureAwait(false);
        var summaries = await SummarizeAsync(apps, system, ct).ConfigureAwait(false);
        var lastMode = data.Configuration.Modes.FirstOrDefault(mode => mode.Id == data.Configuration.LastModeId);
        return new(data, summaries, system, lastMode is null ? null : Plan(lastMode, summaries));
    }

    public async Task<ModePlan> PreviewAsync(string id, CancellationToken ct)
    {
        var snapshot = await SnapshotAsync(false, ct).ConfigureAwait(false);
        return Plan(FindMode(snapshot.Data.Configuration, id), snapshot.Applications);
    }

    public static ModePlan Plan(ModeDefinition mode, IReadOnlyList<ApplicationSummary> apps)
    {
        var byId = apps.ToDictionary(app => app.Definition.Id, StringComparer.OrdinalIgnoreCase);
        var items = mode.Rules.Select(rule => byId.TryGetValue(rule.ApplicationId, out var app)
            ? LifecycleController.Plan(app.Definition, rule.Target, app.Observation)
            : new PlanItem(rule.ApplicationId, rule.ApplicationId, rule.Target, ApplicationState.Unknown,
                rule.Target == DesiredState.Ignore ? PlanAction.Ignore : PlanAction.Blocked,
                "Application is missing from the registry.")).ToArray();
        return new(mode, items);
    }

    public async Task<OperationResult> ApplyApplicationAsync(string id, DesiredState target, string source, CancellationToken ct)
    {
        await using var guard = await store.AcquireAsync(ct).ConfigureAwait(false);
        var config = store.Read().Configuration;
        var apps = await GetApplicationsAsync(config, false, ct).ConfigureAwait(false);
        var app = FindApplication(apps, id);
        var result = await lifecycle.ApplyAsync(app, target, Timeout(config), ct).ConfigureAwait(false);
        var warning = TryStoreHistory(config, [ToHistory(result, source, null)]);
        return warning is null ? result : result with
        {
            Detail = result.Detail is null ? warning : $"{result.Detail} {warning}"
        };
    }

    public async Task<ModeResult> ApplyModeAsync(string id, string source, CancellationToken ct)
    {
        await using var guard = await store.AcquireAsync(ct).ConfigureAwait(false);
        var config = store.Read().Configuration;
        var mode = FindMode(config, id);
        var apps = (await GetApplicationsAsync(config, false, ct).ConfigureAwait(false))
            .ToDictionary(app => app.Id, StringComparer.OrdinalIgnoreCase);
        var results = new List<OperationResult>();
        var started = DateTimeOffset.UtcNow;
        var initial = await ObserveModeAsync(mode, apps.Values, ct).ConfigureAwait(false);
        var foreground = initial.Items.LastOrDefault(item => item.Target == DesiredState.WindowOpen &&
            item.Action != PlanAction.Blocked)?.ApplicationId;
        foreach (var rule in initial.Items)
        {
            if (ct.IsCancellationRequested)
                break;
            if (!apps.TryGetValue(rule.ApplicationId, out var app))
            {
                var unknown = ApplicationObservation.Unknown();
                results.Add(new(rule.ApplicationId, rule.ApplicationId, rule.Target, DateTimeOffset.UtcNow,
                    TimeSpan.Zero, unknown, unknown,
                    rule.Target == DesiredState.Ignore ? OperationOutcome.AlreadySatisfied : OperationOutcome.Blocked,
                    Detail: "Application is missing from the registry."));
                continue;
            }
            results.Add(await lifecycle.ApplyAsync(app, rule.Target, Timeout(config), ct,
                ApplicationIdentity.Same(foreground, rule.ApplicationId)).ConfigureAwait(false));
        }

        ModePlan? final = null;
        var verificationFailed = false;
        if (!ct.IsCancellationRequested)
        {
            try { final = await ObserveModeAsync(mode, apps.Values, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                verificationFailed = true;
            }
        }
        var outcome = Aggregate(results, ct.IsCancellationRequested);
        if (final is { IsSatisfied: false } && outcome is OperationOutcome.Success or OperationOutcome.AlreadySatisfied)
            outcome = final.Items.Any(item => item.Action == PlanAction.AlreadySatisfied)
                ? OperationOutcome.PartialSuccess : OperationOutcome.Failed;
        if (verificationFailed && outcome is OperationOutcome.Success or OperationOutcome.AlreadySatisfied)
            outcome = OperationOutcome.PartialSuccess;
        var history = results.Select(result => ToHistory(result, source, mode.Name)).ToList();
        var verified = final switch
        {
            { IsSatisfied: true } => "All rules are satisfied.",
            { IsSatisfied: false } => "One or more rules are unsatisfied after execution.",
            _ when verificationFailed => "Final verification could not read the current application state.",
            _ => "Final verification was cancelled."
        };
        history.Add(new(started, source, mode.Name, "", null, null, null, null, outcome,
            $"Completed {results.Count} of {mode.Rules.Count} rules. {verified}", (DateTimeOffset.UtcNow - started).TotalMilliseconds));
        var warning = TryStoreHistory(config with { LastModeId = mode.Id }, history);
        return new(mode, outcome, results, final, warning);
    }

    private async Task<ModePlan> ObserveModeAsync(ModeDefinition mode, IEnumerable<ApplicationDefinition> apps, CancellationToken ct)
    {
        var snapshot = await platform.ObserveAsync(ct).ConfigureAwait(false);
        return Plan(mode, await SummarizeAsync(apps, snapshot, ct).ConfigureAwait(false));
    }

    private async Task<IReadOnlyList<ApplicationSummary>> SummarizeAsync(IEnumerable<ApplicationDefinition> apps,
        SystemObservation snapshot, CancellationToken ct)
    {
        var result = new List<ApplicationSummary>();
        foreach (var app in apps)
            result.Add(new(app, await platform.InspectAsync(app, ct, snapshot).ConfigureAwait(false)));
        return result;
    }

    public async Task<ModeDefinition> SaveModeAsync(ModeDefinition mode, CancellationToken ct)
    {
        var name = NormalizeModeName(mode.Name);
        var rules = mode.Rules.DistinctBy(rule => rule.ApplicationId, StringComparer.OrdinalIgnoreCase).ToArray();
        await using var guard = await store.AcquireAsync(ct).ConfigureAwait(false);
        var config = store.Read().Configuration;
        var id = string.IsNullOrWhiteSpace(mode.Id) ? Guid.NewGuid().ToString("N") : mode.Id;
        CheckUniqueModeName(config, id, name);
        return await WriteModeAsync(config, new ModeDefinition(id, name, rules), ct).ConfigureAwait(false);
    }

    public async Task<ModeDefinition> RenameModeAsync(string id, string name, CancellationToken ct)
    {
        name = NormalizeModeName(name);
        await using var guard = await store.AcquireAsync(ct).ConfigureAwait(false);
        var config = store.Read().Configuration;
        var mode = FindMode(config, id);
        CheckUniqueModeName(config, mode.Id, name);
        if (mode.Name == name)
            return mode;
        var renamed = mode with { Name = name };
        store.Write(config with { Modes = ReplaceMode(config, renamed) });
        return renamed;
    }

    private static string NormalizeModeName(string name)
    {
        var normalized = name.Trim();
        if (normalized.Length is 0 or > 80)
            throw new ArgumentException("Use a mode name between 1 and 80 characters.");
        return normalized;
    }

    private static void CheckUniqueModeName(UserConfiguration config, string id, string name)
    {
        if (config.Modes.Any(item => item.Id != id && ApplicationIdentity.Same(item.Name, name)))
            throw new ArgumentException("A mode with this name already exists.");
    }

    public async Task<ModeDefinition> UpdateModeTargetsAsync(string id, IReadOnlyList<ModeRule> changes, CancellationToken ct)
    {
        await using var guard = await store.AcquireAsync(ct).ConfigureAwait(false);
        var config = store.Read().Configuration;
        var mode = FindMode(config, id);
        var changed = changes.ToDictionary(rule => rule.ApplicationId, StringComparer.OrdinalIgnoreCase);
        var rules = new List<ModeRule>();
        foreach (var rule in mode.Rules)
        {
            var current = changed.Remove(rule.ApplicationId, out var replacement) ? replacement : rule;
            if (current.Target != DesiredState.Ignore)
                rules.Add(current);
        }
        rules.AddRange(changed.Values.Where(rule => rule.Target != DesiredState.Ignore));
        return await WriteModeAsync(config, mode with { Rules = rules.ToArray() }, ct).ConfigureAwait(false);
    }

    private async Task<ModeDefinition> WriteModeAsync(UserConfiguration config, ModeDefinition mode, CancellationToken ct)
    {
        var applications = await GetApplicationsAsync(config, false, ct).ConfigureAwait(false);
        var referenced = mode.Rules.Select(rule => rule.ApplicationId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var registered = config.Applications.Concat(applications.Where(app => referenced.Contains(app.Id)))
            .DistinctBy(app => app.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        store.Write(config with { Modes = ReplaceMode(config, mode), Applications = registered });
        return mode;
    }

    private static ModeDefinition[] ReplaceMode(UserConfiguration config, ModeDefinition mode) =>
        config.Modes.Where(item => item.Id != mode.Id).Append(mode).OrderBy(item => item.Name).ToArray();

    public async Task DeleteModeAsync(string id, CancellationToken ct)
    {
        await using var guard = await store.AcquireAsync(ct).ConfigureAwait(false);
        var config = store.Read().Configuration;
        var mode = FindMode(config, id);
        store.Write(config with { Modes = config.Modes.Where(item => item.Id != mode.Id).ToArray() });
    }

    public async Task SaveApplicationAsync(ApplicationDefinition app, CancellationToken ct)
    {
        await using var guard = await store.AcquireAsync(ct).ConfigureAwait(false);
        var config = store.Read().Configuration;
        store.Write(config with
        {
            Applications = config.Applications.Where(old => !ApplicationIdentity.Same(old.Id, app.Id)).Append(app).ToArray()
        });
    }

    public async Task SaveSettingsAsync(RuntimeSettings settings, CancellationToken ct)
    {
        await using var guard = await store.AcquireAsync(ct).ConfigureAwait(false);
        var config = store.Read().Configuration;
        var clean = ConfigurationStore.Normalize(settings);
        store.Write(config with { Settings = clean, History = config.History.Take(clean.HistoryLimit).ToArray() });
    }

    public async Task SaveAdministratorStartupPreferenceAsync(bool enabled, CancellationToken ct)
    {
        await using var guard = await store.AcquireAsync(ct).ConfigureAwait(false);
        var config = store.Read().Configuration;
        if (config.EnableAdministratorOnStartup != enabled)
            store.Write(config with { EnableAdministratorOnStartup = enabled });
    }

    private async Task<IReadOnlyList<ApplicationDefinition>> GetApplicationsAsync(UserConfiguration config,
        bool refresh, CancellationToken ct, SystemObservation? observed = null)
    {
        await catalogGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (refresh || DateTimeOffset.UtcNow - discoveredAt > TimeSpan.FromMinutes(5))
            {
                catalog = await platform.DiscoverAsync(ct, observed).ConfigureAwait(false);
                discoveredAt = DateTimeOffset.UtcNow;
            }
            var registered = config.Applications.ToDictionary(app => app.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var app in catalog)
            {
                if (registered.TryGetValue(app.Id, out var saved))
                {
                    registered[app.Id] = app with
                    {
                        Name = saved.Source == "Manual" ? saved.Name : app.Name,
                        Shortcut = saved.Source == "Manual" ? saved.Shortcut : app.Shortcut,
                        SteamAppId = saved.Source == "Manual" ? saved.SteamAppId : app.SteamAppId,
                        StartArguments = saved.StartArguments,
                        WorkingDirectory = saved.WorkingDirectory,
                        Pinned = saved.Pinned,
                        AdditionalExecutables = app.AdditionalExecutables is null ? saved.AdditionalExecutables :
                            app.AdditionalExecutables.Concat(saved.AdditionalExecutables ?? [])
                                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                        Notes = saved.Notes
                    };
                }
                else
                    registered.Add(app.Id, app);
            }
            return registered.Values.OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
        finally { catalogGate.Release(); }
    }

    private static ApplicationDefinition FindApplication(IEnumerable<ApplicationDefinition> apps, string id)
    {
        var matches = apps.Where(app => ApplicationIdentity.Same(app.Id, id) ||
            ApplicationIdentity.Same(app.Aumid, id) || ApplicationIdentity.Same(app.Name, id)).ToArray();
        return matches.Length == 1 ? matches[0] : throw new ArgumentException(matches.Length == 0
            ? "Application was not found." : "Multiple applications match. Use the application ID.");
    }

    private static ModeDefinition FindMode(UserConfiguration config, string id) => config.Modes.FirstOrDefault(mode =>
        ApplicationIdentity.Same(mode.Id, id) || ApplicationIdentity.Same(mode.Name, id)) ??
        throw new ArgumentException("Mode was not found.");

    private static TimeSpan Timeout(UserConfiguration config) => TimeSpan.FromSeconds(config.Settings.OperationTimeoutSeconds);

    private string? TryStoreHistory(UserConfiguration config, IEnumerable<HistoryEntry> entries)
    {
        try
        {
            store.Write(config with { History = entries.Reverse().Concat(config.History).Take(config.Settings.HistoryLimit).ToArray() });
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return "EM could not save the operation history.";
        }
    }

    private static HistoryEntry ToHistory(OperationResult result, string source, string? mode) =>
        new(result.StartedAt, source, mode, result.Name, result.Target, result.Before.State, result.After.State,
            result.Method, result.Outcome, result.Detail, result.Elapsed.TotalMilliseconds);

    internal static OperationOutcome Aggregate(IReadOnlyList<OperationResult> results, bool cancelled)
    {
        if (cancelled || results.Any(result => result.Outcome == OperationOutcome.Cancelled))
            return OperationOutcome.Cancelled;
        var applicable = results.Where(result => result.Target != DesiredState.Ignore).ToArray();
        if (applicable.All(result => result.Outcome == OperationOutcome.AlreadySatisfied))
            return OperationOutcome.AlreadySatisfied;
        if (applicable.All(result => result.Outcome is OperationOutcome.AlreadySatisfied or OperationOutcome.Success))
            return OperationOutcome.Success;
        return applicable.Any(result => result.Outcome is OperationOutcome.AlreadySatisfied or OperationOutcome.Success
            or OperationOutcome.PartialSuccess) ? OperationOutcome.PartialSuccess : OperationOutcome.Failed;
    }
}

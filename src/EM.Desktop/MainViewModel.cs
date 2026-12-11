using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using EM.Core;
using EM.Runtime;

namespace EM.Desktop;

internal sealed partial class MainViewModel : ObservableObject
{
    private readonly EnvironmentRuntime runtime;
    private readonly ObservableCollection<AppRow> apps = [];
    private readonly ObservableCollection<ProcessRow> processes = [];
    private readonly ObservableCollection<ActivityRow> history = [];
    private readonly ObservableCollection<RuleRow> rules = [];
    private readonly Dictionary<string, AppRow> rows = new(StringComparer.OrdinalIgnoreCase);
    private SystemObservation? previous;
    private IReadOnlyList<ApplicationSummary> latestApplications = [];
    private bool batchingTargets;
    private int modeRevision;
    private string? lastAppliedModeId;

    [ObservableProperty] private string appSearch = "";
    [ObservableProperty] private string ruleSearch = "";
    [ObservableProperty] private string activitySearch = "";
    [ObservableProperty] private string activityFilter = "All results";
    [ObservableProperty] private AppFilter appFilter = AppFilter.All;
    [ObservableProperty] private int page;
    [ObservableProperty] private int applicationsTab;
    [ObservableProperty] private bool busy;
    [ObservableProperty] private string status = "Reading applications…";
    [ObservableProperty] private string lastMode = "No mode applied";
    [ObservableProperty] private string conformance = "Apply a mode to check its rules.";
    [ObservableProperty] private string systemCpu = "—";
    [ObservableProperty] private string systemMemory = "—";
    [ObservableProperty] private string systemMemoryDetail = "";
    [ObservableProperty] private int runningCount;
    [ObservableProperty] private int startCount;
    [ObservableProperty] private int closeCount;
    [ObservableProperty] private string lastActivity = "No operations yet";
    [ObservableProperty] private ModeDefinition? selectedMode;
    [ObservableProperty] private IReadOnlyList<ModeDefinition> modes = [];
    [ObservableProperty] private IReadOnlyList<QuickModeChoice> quickModes = [];
    [ObservableProperty] private IReadOnlyList<PlanRow> planItems = [];
    [ObservableProperty] private PlanRow? selectedPlanItem;
    [ObservableProperty] private IReadOnlyList<OperationRow> results = [];
    [ObservableProperty] private IReadOnlyList<AppRow> quickApps = [];
    [ObservableProperty] private RuntimeSettings settings = new();

    public MainViewModel(EnvironmentRuntime runtime)
    {
        this.runtime = runtime;
        Applications = CollectionViewSource.GetDefaultView(apps);
        Applications.Filter = item => item is AppRow app &&
            (AppFilter != AppFilter.Running || app.Processes > 0) &&
            (AppFilter != AppFilter.Packaged || app.Summary.Definition.Aumid is not null) &&
            (AppSearch.Length == 0 || Contains(app.Name, AppSearch) || Contains(app.Summary.Definition.Aumid, AppSearch));

        Processes = CollectionViewSource.GetDefaultView(processes);
        Processes.Filter = item => item is ProcessRow process &&
            (AppSearch.Length == 0 || Contains(process.Name, AppSearch) ||
             Contains(process.Pid.ToString(CultureInfo.InvariantCulture), AppSearch) || Contains(process.Path, AppSearch));

        Activity = CollectionViewSource.GetDefaultView(history);
        Activity.Filter = item => item is ActivityRow entry &&
            (ActivityFilter == "All results" || ActivityFilter == entry.Outcome) &&
            (ActivitySearch.Length == 0 || Contains(entry.Application, ActivitySearch) ||
             Contains(entry.Detail, ActivitySearch) || Contains(entry.Source, ActivitySearch));

        Rules = CollectionViewSource.GetDefaultView(rules);
        Rules.Filter = item => item is RuleRow rule && (RuleSearch.Length == 0 || Contains(rule.Name, RuleSearch));
        Rules.SortDescriptions.Add(new(nameof(RuleRow.ConfiguredRank), ListSortDirection.Ascending));
        Rules.SortDescriptions.Add(new(nameof(RuleRow.Name), ListSortDirection.Ascending));
        if (Rules is ICollectionViewLiveShaping { CanChangeLiveSorting: true } sorting)
        {
            sorting.LiveSortingProperties.Add(nameof(RuleRow.ConfiguredRank));
            sorting.IsLiveSorting = true;
        }
    }

    public ICollectionView Applications { get; }
    public ICollectionView Processes { get; }
    public ICollectionView Activity { get; }
    public ICollectionView Rules { get; }
    public event Action<IReadOnlyList<ModeRule>>? ModeTargetsChanged;
    public bool RestoringModeSelection { get; private set; }
    public IReadOnlyList<ThemeChoice> Themes { get; } =
        [new(ThemePreference.Light, "Light"), new(ThemePreference.Dark, "Dark"), new(ThemePreference.System, "Use system theme once")];
    public Array Filters { get; } = Enum.GetValues<AppFilter>();
    public IReadOnlyList<string> ActivityFilters { get; } =
        ["All results", .. Enum.GetValues<OperationOutcome>().Select(outcome => Labels.Of(outcome))];
    public IReadOnlyList<TargetChoice> Targets { get; } =
        Enum.GetValues<DesiredState>().Select(target => new TargetChoice(target, Labels.Of(target))).ToArray();
    public bool Ready => !Busy;
    public string PageTitle => Page switch { 1 => "Applications", 2 => "Modes", 3 => "Activity", 4 => "Settings", _ => "Overview" };
    public string PageDescription => Page switch
    {
        1 => "Inspect application identity, windows and processes.",
        2 => "Choose what runs in each environment.",
        3 => "Review requests and their verified results.",
        4 => "Set how EM looks and runs on this device.",
        _ => "See how your current session matches your last applied mode."
    };

    partial void OnPageChanged(int value)
    {
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(PageDescription));
    }
    partial void OnBusyChanged(bool value) => OnPropertyChanged(nameof(Ready));
    partial void OnAppSearchChanged(string value) { Applications.Refresh(); Processes.Refresh(); }
    partial void OnAppFilterChanged(AppFilter value) => Applications.Refresh();
    partial void OnRuleSearchChanged(string value) => Rules.Refresh();
    partial void OnActivitySearchChanged(string value) => Activity.Refresh();
    partial void OnActivityFilterChanged(string value) => Activity.Refresh();
    partial void OnModesChanged(IReadOnlyList<ModeDefinition> value) => UpdateQuickModes();
    partial void OnSelectedModeChanged(ModeDefinition? value)
    {
        if (RestoringModeSelection)
            return;
        RebuildRules(value?.Rules ?? []);
        Results = [];
        UpdatePlan();
    }

    public async Task RefreshAsync(bool discover, CancellationToken ct)
    {
        var revision = modeRevision;
        var snapshot = await Task.Run(() => runtime.SnapshotAsync(discover, ct), ct);
        latestApplications = snapshot.Applications;
        if (snapshot.Data.Notice is not null)
            Status = snapshot.Data.Notice;
        var config = snapshot.Data.Configuration;
        Settings = config.Settings;
        var oldProcesses = previous?.Processes.ToDictionary(process => (process.Pid, process.StartedAt)) ?? [];
        var elapsed = (snapshot.System.Timestamp - (previous?.Timestamp ?? snapshot.System.Timestamp)).TotalSeconds;
        var cpu = snapshot.System.Processes.ToDictionary(process => process.Pid, process =>
        {
            if (elapsed <= 0 || process.StartedAt is null || process.ProcessorTime is null ||
                !oldProcesses.TryGetValue((process.Pid, process.StartedAt), out var old) || old.ProcessorTime is null)
                return (double?)null;
            var diff = (process.ProcessorTime.Value - old.ProcessorTime.Value).TotalSeconds;
            return Math.Clamp(100 * diff / (elapsed * Environment.ProcessorCount), 0, 100);
        });
        previous = snapshot.System;
        var currentIds = snapshot.Applications.Select(app => app.Definition.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var old in rows.Keys.Where(id => !currentIds.Contains(id)).ToArray())
        {
            apps.Remove(rows[old]);
            rows.Remove(old);
        }
        foreach (var item in snapshot.Applications)
        {
            if (!rows.TryGetValue(item.Definition.Id, out var row))
            {
                row = new(item);
                rows.Add(item.Definition.Id, row);
                apps.Add(row);
            }
            row.Update(item, item.Observation.Processes.Select(process => cpu.GetValueOrDefault(process.Pid)));
        }
        if (AppFilter == AppFilter.Running)
            Applications.Refresh();

        var pinned = apps.Where(app => app.Summary.Definition.Pinned).Take(8).ToArray();
        if (!QuickApps.SequenceEqual(pinned))
            QuickApps = pinned;

        if (Page == 1 && ApplicationsTab == 1)
        {
            processes.Clear();
            var windows = snapshot.System.Windows.ToLookup(window => window.AppPid);
            foreach (var process in snapshot.System.Processes)
                processes.Add(new(process, cpu.GetValueOrDefault(process.Pid), windows[process.Pid].Count()));
        }
        if (revision == modeRevision)
            ReplaceModes(config.Modes);
        if (discover)
            RebuildRules(Draft().Rules);
        UpdatePlan();

        if (history.Count != config.History.Count || history.FirstOrDefault()?.Entry != config.History.FirstOrDefault())
        {
            history.Clear();
            foreach (var entry in config.History)
                history.Add(new(entry));
        }

        LastMode = snapshot.LastModePlan?.Mode.Name ?? "No mode applied";
        var appliedModeId = snapshot.LastModePlan?.Mode.Id;
        if (lastAppliedModeId != appliedModeId)
        {
            lastAppliedModeId = appliedModeId;
            UpdateQuickModes();
        }
        Conformance = snapshot.LastModePlan switch
        {
            null => "Apply a mode to check its rules.",
            { IsSatisfied: true } => "All mode rules are satisfied.",
            _ => "Some mode rules need attention."
        };
        RunningCount = snapshot.Applications.Count(app => app.Observation.Processes.Count > 0);
        StartCount = snapshot.LastModePlan?.Items.Count(item => item.Action is PlanAction.Start or PlanAction.Reactivate) ?? 0;
        CloseCount = snapshot.LastModePlan?.Items.Count(item => item.Action == PlanAction.RequestClose) ?? 0;
        SystemCpu = Labels.Percent(snapshot.System.CpuPercent);
        if (snapshot.System.TotalMemory is > 0 and var total && snapshot.System.AvailableMemory is long available)
        {
            SystemMemory = Labels.Percent(100.0 * (total - available) / total);
            SystemMemoryDetail = $"{(total - available) / 1073741824d:F1} GB used · {total / 1073741824d:F1} GB total";
        }
        LastActivity = history.FirstOrDefault() is { } entryRow ? $"{entryRow.Application} · {entryRow.Outcome}" : "No operations yet";
    }

    private void UpdateQuickModes() =>
        QuickModes = Modes.Select(mode => new QuickModeChoice(mode, mode.Id == lastAppliedModeId)).ToArray();

    private void RebuildRules(IReadOnlyList<ModeRule> existing)
    {
        var chosen = existing.ToDictionary(rule => rule.ApplicationId, StringComparer.OrdinalIgnoreCase);
        rules.Clear();
        foreach (var app in apps.OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var target = chosen.Remove(app.Id, out var rule) ? rule.Target : DesiredState.Ignore;
            rules.Add(CreateRuleRow(app.Id, app.Name, target));
        }
        foreach (var rule in chosen.Values)
            rules.Add(CreateRuleRow(rule.ApplicationId, rule.ApplicationId, rule.Target));
    }

    private RuleRow CreateRuleRow(string id, string name, DesiredState target)
    {
        var row = new RuleRow(id, name, target);
        row.PropertyChanged += (_, change) =>
        {
            if (!batchingTargets && change.PropertyName == nameof(RuleRow.Target))
                PublishTargetChanges([new(row.Id, row.Target)]);
        };
        return row;
    }

    public void SetTargets(IReadOnlyList<RuleRow> selected, DesiredState target)
    {
        var changes = selected.Where(rule => rule.Target != target).ToArray();
        batchingTargets = true;
        try
        {
            foreach (var row in changes)
                row.Target = target;
        }
        finally { batchingTargets = false; }
        if (changes.Length > 0)
            PublishTargetChanges(changes.Select(row => new ModeRule(row.Id, target)).ToArray());
    }

    private void PublishTargetChanges(IReadOnlyList<ModeRule> changes)
    {
        modeRevision++;
        UpdatePlan();
        ModeTargetsChanged?.Invoke(changes);
    }

    private void UpdatePlan()
    {
        var draft = Draft();
        var rows = EnvironmentRuntime.Plan(draft, latestApplications).Items.Select(item => new PlanRow(item)).ToArray();
        if (PlanItems.SequenceEqual(rows))
            return;
        var selection = SelectedPlanItem?.Item.ApplicationId;
        PlanItems = rows;
        SelectedPlanItem = rows.FirstOrDefault(row => row.Item.ApplicationId == selection);
    }

    public void AcceptSavedMode(ModeDefinition saved, bool select)
    {
        modeRevision++;
        ReplaceModes(Modes.Where(item => item.Id != saved.Id).Append(saved).OrderBy(item => item.Name).ToArray());
        if (select)
            SelectedMode = saved;
        UpdatePlan();
    }

    public void RemoveSavedMode(string id)
    {
        modeRevision++;
        ReplaceModes(Modes.Where(item => item.Id != id).ToArray());
        UpdatePlan();
    }

    private void ReplaceModes(IReadOnlyList<ModeDefinition> updated)
    {
        if (Modes.SequenceEqual(updated, ModeComparer.Instance))
            return;
        var old = SelectedMode;
        var replacement = old is null ? null : updated.FirstOrDefault(item => item.Id == old.Id);
        RestoringModeSelection = true;
        try
        {
            Modes = updated;
            SelectedMode = replacement;
        }
        finally { RestoringModeSelection = false; }
        if (old is null)
            return;
        if (replacement is null || !SameRules(Draft().Rules, replacement.Rules))
            RebuildRules(replacement?.Rules ?? []);
        if (replacement is null)
            Results = [];
    }

    private static bool SameRules(IEnumerable<ModeRule> first, IEnumerable<ModeRule> second) =>
        first.OrderBy(rule => rule.ApplicationId, StringComparer.OrdinalIgnoreCase)
            .SequenceEqual(second.OrderBy(rule => rule.ApplicationId, StringComparer.OrdinalIgnoreCase));

    private ModeDefinition Draft() => new(SelectedMode?.Id ?? "", SelectedMode?.Name ?? "",
        rules.Where(rule => rule.Target != DesiredState.Ignore).Select(rule => new ModeRule(rule.Id, rule.Target)).ToArray());

    private static bool Contains(string? value, string query) =>
        value?.Contains(query.Trim(), StringComparison.CurrentCultureIgnoreCase) == true;

    private sealed class ModeComparer : IEqualityComparer<ModeDefinition>
    {
        public static ModeComparer Instance { get; } = new();
        public bool Equals(ModeDefinition? x, ModeDefinition? y) =>
            x is not null && y is not null && x.Id == y.Id && x.Name == y.Name && x.Rules.SequenceEqual(y.Rules);
        public int GetHashCode(ModeDefinition value) => value.Id.GetHashCode(StringComparison.Ordinal);
    }
}

internal enum AppFilter { All, Running, Packaged }
internal sealed record ThemeChoice(ThemePreference Value, string Text);
internal sealed record QuickModeChoice(ModeDefinition Mode, bool IsLastApplied)
{
    public string Name => Mode.Name;
}
internal sealed record TargetChoice(DesiredState Value, string Text)
{
    public string Detail => Labels.TargetDetail(Value);
}
internal sealed partial class RuleRow(string id, string name, DesiredState initialTarget) : ObservableObject
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public int ConfiguredRank => Target == DesiredState.Ignore ? 1 : 0;
    public string TargetDetail => Labels.TargetDetail(Target);
    [NotifyPropertyChangedFor(nameof(ConfiguredRank))]
    [NotifyPropertyChangedFor(nameof(TargetDetail))]
    [ObservableProperty] private DesiredState target = initialTarget;
}

internal sealed record PlanRow(PlanItem Item)
{
    public string Name => Item.Name;
    public string Target => Labels.Of(Item.Target);
    public string State => Labels.Of(Item.State);
    public string Action => Labels.Of(Item.Action);
    public string Description => Labels.TargetDetail(Item.Target);
    public string? Detail => Item.Detail;
}

internal static class Labels
{
    public static string Of(Enum value) => value switch
    {
        ApplicationState.WindowOpen => "Window open",
        ApplicationState.BackgroundRunning => "In background",
        ApplicationState.NotRunning => "Stopped",
        ApplicationState.AwaitingUserInteraction => "Waiting for you",
        ApplicationState.AccessDenied => "Access denied",
        DesiredState.Running => "Ensure running",
        DesiredState.WindowOpen => "Ensure window open",
        DesiredState.CloseWindows => "Close windows",
        DesiredState.ExitApplication => "Exit application",
        OperationOutcome.AlreadySatisfied => "Already satisfied",
        OperationOutcome.PartialSuccess => "Partial success",
        OperationOutcome.TimedOut => "Timed out",
        PlanAction.AlreadySatisfied => "Already satisfied",
        PlanAction.RequestClose => "Request close",
        PlanAction.Reactivate => "Reopen window",
        PlanAction.RestoreWindow => "Restore window",
        _ => value.ToString()
    };
    public static string TargetDetail(DesiredState target) => target switch
    {
        DesiredState.Running => "Keep the app running. A background process satisfies this target.",
        DesiredState.WindowOpen => "Open or restore a visible window. The last available window rule requests foreground focus when the mode is applied.",
        DesiredState.CloseWindows => "Request normal window closure. Related background processes can remain.",
        DesiredState.ExitApplication => "Request normal exit and verify that associated processes have stopped.",
        _ => "Leave this application alone."
    };
    public static string Percent(double? value) => value is null ? "—" : $"{value:F1}%";
    public static string Memory(long? value) => value is null ? "—" : $"{value / 1048576d:F1} MB";
}

internal sealed class AppRow(ApplicationSummary summary) : ObservableObject
{
    public ApplicationSummary Summary { get; private set; } = summary;
    public string Id => Summary.Definition.Id;
    public string Name => Summary.Definition.Name;
    public string Kind => Summary.Definition.Kind == ApplicationKind.PackagedDesktop ? "Packaged desktop" : Summary.Definition.Kind.ToString();
    public string State => Labels.Of(Summary.Observation.State);
    public int Processes => Summary.Observation.Processes.Count;
    public int Windows => Summary.Observation.Windows.Count;
    public double? CpuPercent { get; private set; }
    public string Cpu => Labels.Percent(CpuPercent);
    public long? WorkingSet => Summary.Observation.Processes.Any(process => process.WorkingSet is not null)
        ? Summary.Observation.Processes.Sum(process => process.WorkingSet ?? 0) : null;
    public string Memory => Labels.Memory(WorkingSet);
    private ImageSource? icon;
    private bool iconRequested;
    public ImageSource? Icon
    {
        get
        {
            if (!iconRequested)
            {
                iconRequested = true;
                _ = LoadIconAsync();
            }
            return icon;
        }
    }

    public void Update(ApplicationSummary update, IEnumerable<double?> cpu)
    {
        var samples = cpu.Where(value => value.HasValue).Select(value => value!.Value).ToArray();
        double? nextCpu = samples.Length == 0 ? null : samples.Sum();
        var changed = nextCpu != CpuPercent || Summary.Definition != update.Definition ||
            Summary.Observation.State != update.Observation.State ||
            Summary.Observation.Windows.Count != update.Observation.Windows.Count ||
            !Summary.Observation.Processes.SequenceEqual(update.Observation.Processes);
        CpuPercent = nextCpu;
        Summary = update;
        if (changed)
            OnPropertyChanged(string.Empty);
    }

    private async Task LoadIconAsync()
    {
        var app = Summary.Definition;
        icon = await Task.Run(() =>
        {
            try
            {
                if (app.IconPath is not null)
                {
                    using var input = File.OpenRead(app.IconPath);
                    var icon = BitmapFrame.Create(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    icon.Freeze();
                    return (ImageSource)icon;
                }
                if (app.Executable is null)
                    return null;
                using var original = System.Drawing.Icon.ExtractAssociatedIcon(app.Executable);
                if (original is null)
                    return null;
                var result = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(original.Handle,
                    System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                result.Freeze();
                return result;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                System.ComponentModel.Win32Exception or NotSupportedException or System.Runtime.InteropServices.COMException)
            {
                return null;
            }
        });
        OnPropertyChanged(nameof(Icon));
    }
}

internal sealed record ProcessRow(ProcessObservation Process, double? CpuPercent, int Windows)
{
    public int Pid => Process.Pid;
    public string Name => Process.Name;
    public string? Path => Process.Executable;
    public string Cpu => Labels.Percent(CpuPercent);
    public string Memory => Labels.Memory(Process.WorkingSet);
    public string PrivateMemory => Labels.Memory(Process.PrivateMemory);
    public string Started => Process.StartedAt?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "—";
    public string State => !Process.IdentityReadable ? "Limited access" : Windows > 0 ? "Window open" : "In background";
}

internal sealed record ActivityRow(HistoryEntry Entry)
{
    public string Time => Entry.StartedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
    public string Application => string.IsNullOrEmpty(Entry.Application) ? Entry.Mode ?? "Mode" : Entry.Application;
    public string Outcome => Labels.Of(Entry.Outcome);
    public string? Detail => Entry.Detail;
    public string Source => Entry.Source;
    public string Method => Entry.Method ?? "—";
    public string Target => Entry.Target is { } target ? Labels.Of(target) : "—";
    public string Before => Entry.Before is { } state ? Labels.Of(state) : "—";
    public string After => Entry.After is { } state ? Labels.Of(state) : "—";
}

internal sealed record OperationRow(OperationResult Result)
{
    public string Name => Result.Name;
    public string Target => Labels.Of(Result.Target);
    public string Outcome => Labels.Of(Result.Outcome);
    public string After => Labels.Of(Result.After.State);
    public string? Detail => Result.Detail;
}

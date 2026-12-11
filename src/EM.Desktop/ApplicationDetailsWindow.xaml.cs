using System.IO;
using System.Windows;
using EM.Core;
using EM.Runtime;

namespace EM.Desktop;

public partial class ApplicationDetailsWindow : Window
{
    private readonly ApplicationDefinition application;
    public ApplicationDefinition? Edited { get; private set; }

    public ApplicationDetailsWindow(ApplicationSummary summary, HistoryEntry? activity)
    {
        InitializeComponent();
        application = summary.Definition;
        DataContext = application;
        StatusText.Text = $"{Labels.Of(summary.Observation.State)} · {application.Source}";
        var fields = new (string Label, string? Info)[]
        {
            ("Application ID", application.Id), ("Type", application.Kind.ToString()),
            ("Publisher", application.Publisher), ("Install location", application.InstallPath),
            ("Executable", application.Executable), ("Shortcut", application.Shortcut), ("AUMID", application.Aumid),
            ("Package family", application.PackageFamily), ("Package full name", application.PackageFullName),
            ("Package runtime", application.PackageRuntime), ("Package trust", application.PackageTrust),
            ("Steam App ID", application.SteamAppId?.ToString()),
            ("Privileges", application.RequiresElevation ? "Administrator access requested by this application." : null),
            ("Launch method", application.Aumid is not null ? "Windows application activation" :
                application.SteamAppId is not null ? "Steam" : "Windows Shell"),
            ("Close method", "WM_CLOSE on verified application windows"),
            ("Latest operation", activity is null ? null : $"{Labels.Of(activity.Outcome)} · {activity.Detail}"),
            ("Diagnostic", summary.Observation.Detail)
        };
        IdentityText.Text = string.Join(Environment.NewLine, fields.Where(field => !string.IsNullOrWhiteSpace(field.Info))
            .Select(field => $"{field.Label}  ·  {field.Info}"));
        var processes = summary.Observation.Processes.Select(process =>
            $"PID {process.Pid}  ·  {process.Name}  ·  Working set {Labels.Memory(process.WorkingSet)}  ·  Private {Labels.Memory(process.PrivateMemory)}");
        var windows = summary.Observation.Windows.Select(window =>
            $"{(window.Minimized ? "Minimized" : window.Foreground ? "Foreground" : "Visible")}  ·  {(window.Title.Length == 0 ? window.ClassName : window.Title)}");
        ProcessList.ItemsSource = processes.Concat(windows).DefaultIfEmpty("No associated processes or windows observed.").ToArray();
        RelatedExecutables.Text = string.Join(Environment.NewLine, application.AdditionalExecutables ?? []);
        RelatedExecutables.IsEnabled = application.Aumid is null;
        NotesInput.Text = application.Notes ?? "";
        PinInput.IsChecked = application.Pinned;
    }

    private void SaveClick(object sender, RoutedEventArgs e)
    {
        var paths = RelatedExecutables.Text.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (paths.Any(path => !Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)))
        {
            ErrorText.Text = "Use full executable paths ending in .exe.";
            return;
        }
        try
        {
            Edited = application with
            {
                AdditionalExecutables = application.Aumid is null
                    ? paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                    : application.AdditionalExecutables,
                Notes = NotesInput.Text.Trim(), Pinned = PinInput.IsChecked == true
            };
            DialogResult = true;
        }
        catch (ArgumentException) { ErrorText.Text = "One of the executable paths is invalid."; }
    }
}

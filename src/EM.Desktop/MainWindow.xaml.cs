using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using EM.Core;
using EM.Runtime;
using EM.Windows;
using Microsoft.Win32;
using FluentWindow = Wpf.Ui.Controls.FluentWindow;
using ApplicationIdentity = EM.Core.ApplicationIdentity;
using Forms = System.Windows.Forms;
using MessageBox = System.Windows.MessageBox;

namespace EM.Desktop;

public partial class MainWindow : FluentWindow
{
    private readonly EnvironmentRuntime runtime;
    private readonly WindowsPlatform platform;
    private readonly MainViewModel viewModel;
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(4) };
    private CancellationTokenSource? operation;
    private Forms.NotifyIcon? tray;
    private bool refreshing;
    private bool exiting;
    private bool changingAdministrator;
    private bool? administratorInstalled;
    private bool checkingAdministratorInstallation;
    private bool enableAdministratorOnStartup;
    private bool restoreAdministratorOnLoad;
    private ThemePreference appliedTheme;
    private (TextBox Input, ModeDefinition? Mode)? modeNameEdit;
    private bool savingModeName;

    public MainWindow(EnvironmentRuntime runtime, WindowsPlatform platform, RuntimeSettings settings, string? notice,
        bool enableAdministratorOnStartup)
    {
        this.runtime = runtime;
        this.platform = platform;
        this.enableAdministratorOnStartup = enableAdministratorOnStartup;
        restoreAdministratorOnLoad = notice is null && enableAdministratorOnStartup;
        viewModel = new(runtime) { Settings = settings };
        if (notice is not null)
            viewModel.Status = notice;
        appliedTheme = settings.Theme;
        InitializeComponent();
        ((ContextMenu)Resources["ApplicationActionsMenu"]).AddHandler(MenuItem.ClickEvent, new RoutedEventHandler(ApplicationMenuClick));
        ((ContextMenu)Resources["ModeActionsMenu"]).AddHandler(MenuItem.ClickEvent, new RoutedEventHandler(ModeMenuClick));
        DataContext = viewModel;
        ShowAdministratorState();
        timer.Tick += async (_, _) => await RefreshAsync(false);
        viewModel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(MainViewModel.SelectedMode) &&
                !viewModel.RestoringModeSelection && viewModel.SelectedMode is not null)
                ModeTabs.SelectedIndex = 1;
            if (change.PropertyName == nameof(MainViewModel.Page))
            {
                if (viewModel.Page == 4)
                {
                    FillSettings();
                    _ = ReadAdministratorInstallationAsync();
                }
                if (viewModel.Page == 1)
                    _ = RefreshAsync(false);
            }
        };
        viewModel.ModeTargetsChanged += OnModeTargetsChanged;
    }

    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        var workArea = SystemParameters.WorkArea;
        if (Top < workArea.Top || Top + ActualHeight > workArea.Bottom)
        {
            Height = Math.Max(MinHeight, Math.Min(Height, workArea.Height - 18));
            Top = workArea.Top + Math.Max(0, (workArea.Height - Height) / 2);
        }
        if (restoreAdministratorOnLoad)
        {
            restoreAdministratorOnLoad = false;
            await ReadAdministratorInstallationAsync(restoreOnStartup: true);
        }
        await RefreshAsync(true);
        if (!lifetime.IsCancellationRequested)
            timer.Start();
    }

    private async Task RefreshAsync(bool discover, bool afterOperation = false)
    {
        if (refreshing || lifetime.IsCancellationRequested ||
            !discover && !afterOperation && (!IsVisible || WindowState == WindowState.Minimized || viewModel.Busy))
            return;
        refreshing = true;
        try
        {
            await viewModel.RefreshAsync(discover, lifetime.Token);
            if (discover && viewModel.Status is "Reading applications…" or "Refreshing applications…")
                viewModel.Status = "Ready";
            SyncShellSettings();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { viewModel.Status = $"Refresh failed · {ex.Message}"; }
        finally { refreshing = false; }
    }

    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        if (operation is not null || lifetime.IsCancellationRequested)
            return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        operation = cancellation;
        viewModel.Busy = true;
        try { await work(cancellation.Token); }
        catch (OperationCanceledException) { viewModel.Status = "Operation cancelled."; }
        catch (Exception ex) { viewModel.Status = ex.Message; }
        finally
        {
            operation = null;
            viewModel.Busy = false;
        }
    }

    private async void RefreshClick(object sender, RoutedEventArgs e)
    {
        if (refreshing)
            return;
        viewModel.Status = "Refreshing applications…";
        await RefreshAsync(true);
    }
    private void CancelClick(object sender, RoutedEventArgs e) => operation?.Cancel();
    private void OpenActivityClick(object sender, RoutedEventArgs e) => viewModel.Page = 3;
    private void OpenAppsClick(object sender, RoutedEventArgs e) => viewModel.Page = 1;

    private async void AddAppClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Applications and shortcuts|*.exe;*.lnk", Title = "Add an application" };
        if (dialog.ShowDialog(this) != true)
            return;
        await RunAsync(async ct =>
        {
            var app = await platform.CreateRegistrationAsync(dialog.FileName, null, ct);
            if (app is null)
            {
                viewModel.Status = "The selected file must be an executable or a shortcut to an executable.";
                return;
            }
            await runtime.SaveApplicationAsync(app, ct);
            await RefreshAsync(true, true);
            viewModel.Status = $"Added {app.Name}.";
        });
    }

    private async void ApplicationMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: DataGridRow { Item: AppRow app } } ||
            e.Source is not MenuItem item)
            return;
        if (item.Tag is DesiredState target)
            await ApplyApplicationAsync(app, target);
        else if (item.Tag is "Details")
            await ShowApplicationDetailsAsync(app);
    }

    private async Task ShowApplicationDetailsAsync(AppRow selected)
    {
        var activity = viewModel.Activity.Cast<ActivityRow>().FirstOrDefault(row => row.Entry.Application == selected.Name);
        var dialog = new ApplicationDetailsWindow(selected.Summary, activity?.Entry) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Edited is not { } app)
            return;
        await RunAsync(async ct =>
        {
            await runtime.SaveApplicationAsync(app, ct);
            await RefreshAsync(false, true);
            viewModel.Status = $"Saved recognition settings for {app.Name}.";
        });
    }

    private async void QuickAppStartClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: AppRow app })
            await ApplyApplicationAsync(app, DesiredState.Running);
    }

    private async Task ApplyApplicationAsync(AppRow app, DesiredState target)
    {
        if (target != DesiredState.Running && viewModel.Settings.ConfirmClose &&
            MessageBox.Show(this, $"{Labels.Of(target)} for {app.Name}?", "Confirm application operation",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        await RunAsync(async ct =>
        {
            viewModel.Status = $"{Labels.Of(target)} · {app.Name}…";
            var result = await runtime.ApplyApplicationAsync(app.Id, target, "Desktop", ct);
            await RefreshAsync(false, true);
            viewModel.Status = $"{result.Name} · {Labels.Of(result.Outcome)}. {result.Detail}".TrimEnd();
        });
    }

    private void NewModeClick(object sender, RoutedEventArgs e) => BeginModeNameEdit(NewModeInput, null);

    private async void ModeMenuClick(object sender, RoutedEventArgs e)
    {
        if (e.Source is not MenuItem { DataContext: ModeDefinition mode } item)
            return;
        switch (item.Tag)
        {
            case "Rename":
                if (SavedModes.ItemContainerGenerator.ContainerFromItem(mode) is ListBoxItem row &&
                    FindModeNameInput(row) is { } input)
                    BeginModeNameEdit(input, mode);
                break;
            case "Duplicate":
                await DuplicateModeAsync(mode);
                break;
            case "Delete":
                await DeleteModeAsync(mode);
                break;
        }
    }

    private static TextBox? FindModeNameInput(DependencyObject parent)
    {
        if (parent is TextBox { Name: "RenameModeInput" } input)
            return input;
        for (var index = 0; index < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            if (FindModeNameInput(System.Windows.Media.VisualTreeHelper.GetChild(parent, index)) is { } found)
                return found;
        }
        return null;
    }

    private void BeginModeNameEdit(TextBox input, ModeDefinition? mode)
    {
        if (savingModeName || modeNameEdit is not null)
            return;
        modeNameEdit = (input, mode);
        if (mode is null)
            NewModeButton.Visibility = Visibility.Collapsed;
        else
        {
            input.PreviewKeyDown += ModeNameKeyDown;
            input.LostKeyboardFocus += ModeNameLostFocus;
        }
        input.Text = mode?.Name ?? "";
        input.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (modeNameEdit?.Input == input)
            {
                input.Focus();
                input.SelectAll();
            }
        }));
    }

    private void EndModeNameEdit(TextBox input)
    {
        modeNameEdit = null;
        input.Visibility = Visibility.Collapsed;
        if (input == NewModeInput)
            NewModeButton.Visibility = Visibility.Visible;
        else
        {
            input.PreviewKeyDown -= ModeNameKeyDown;
            input.LostKeyboardFocus -= ModeNameLostFocus;
        }
    }

    private async void ModeNameKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is not TextBox input || modeNameEdit?.Input != input)
            return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (string.IsNullOrWhiteSpace(input.Text))
            {
                viewModel.Status = "Enter a mode name.";
                return;
            }
            await CommitModeNameAsync(input);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            EndModeNameEdit(input);
            if (input == NewModeInput)
                NewModeButton.Focus();
            else
                SavedModes.Focus();
        }
    }

    private async void ModeNameLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox input && (e.NewFocus is not DependencyObject next ||
            next != input && !input.IsAncestorOf(next)))
            await CommitModeNameAsync(input);
    }

    private async void CommitModeNameOnOutsideClick(object sender, MouseButtonEventArgs e)
    {
        if (modeNameEdit is { } edit && e.OriginalSource is DependencyObject hit &&
            hit != edit.Input && !edit.Input.IsAncestorOf(hit))
            await CommitModeNameAsync(edit.Input);
    }

    private async Task CommitModeNameAsync(TextBox input)
    {
        if (modeNameEdit is not { } edit || edit.Input != input)
            return;
        var name = input.Text.Trim();
        EndModeNameEdit(input);
        if (name.Length == 0 || name == edit.Mode?.Name)
            return;

        var selectedId = viewModel.SelectedMode?.Id;
        savingModeName = true;
        try
        {
            var saved = await Task.Run(() => edit.Mode is { } mode
                ? runtime.RenameModeAsync(mode.Id, name, lifetime.Token)
                : runtime.SaveModeAsync(new("", name, []), lifetime.Token), lifetime.Token);
            var selectNew = edit.Mode is null && viewModel.SelectedMode?.Id == selectedId;
            viewModel.AcceptSavedMode(saved, selectNew);
            if (selectNew)
                ModeTabs.SelectedIndex = 0;
            viewModel.Status = edit.Mode is null ? $"Created mode · {saved.Name}." : $"Renamed mode · {saved.Name}.";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { viewModel.Status = ex.Message; }
        finally { savingModeName = false; }
    }

    private void ModeClicked(object sender, MouseButtonEventArgs e)
    {
        if (modeNameEdit?.Input.IsKeyboardFocusWithin != true && e.OriginalSource is DependencyObject hit &&
            ItemsControl.ContainerFromElement((ItemsControl)sender, hit) is ListBoxItem)
            ModeTabs.SelectedIndex = 1;
    }

    private async Task DuplicateModeAsync(ModeDefinition mode)
    {
        var prefix = mode.Name[..Math.Min(mode.Name.Length, 65)];
        var name = prefix + " copy";
        for (var number = 2; viewModel.Modes.Any(item => ApplicationIdentity.Same(item.Name, name)); number++)
            name = $"{prefix} copy {number}";
        await RunAsync(async ct =>
        {
            var saved = await runtime.SaveModeAsync(mode with { Id = "", Name = name }, ct);
            viewModel.AcceptSavedMode(saved, true);
            viewModel.Status = $"Duplicated mode · {saved.Name}.";
        });
    }

    private async Task DeleteModeAsync(ModeDefinition mode)
    {
        if (MessageBox.Show(this, $"Delete the mode “{mode.Name}”?", "Delete mode",
            MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        await RunAsync(async ct =>
        {
            await runtime.DeleteModeAsync(mode.Id, ct);
            viewModel.RemoveSavedMode(mode.Id);
            await RefreshAsync(false, true);
            viewModel.Status = $"Deleted mode · {mode.Name}.";
        });
    }

    private async void ImportModeClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "EM mode files|*.json", Title = "Import an EM mode" };
        if (dialog.ShowDialog(this) != true)
            return;
        await RunAsync(async ct =>
        {
            await using var input = File.OpenRead(dialog.FileName);
            var mode = await JsonSerializer.DeserializeAsync<ModeDefinition>(input, ConfigurationStore.Json, ct);
            if (mode?.Name is null || mode.Rules is null ||
                mode.Rules.Any(rule => rule is null || string.IsNullOrWhiteSpace(rule.ApplicationId)))
                throw new InvalidDataException("The file does not contain a readable mode.");
            var saved = await runtime.SaveModeAsync(mode with { Id = "" }, ct);
            viewModel.AcceptSavedMode(saved, true);
            viewModel.Status = $"Imported mode · {saved.Name}.";
        });
    }

    private async void ExportModeClick(object sender, RoutedEventArgs e)
    {
        if (viewModel.SelectedMode is not { } mode)
            return;
        var dialog = new SaveFileDialog { Filter = "EM mode files|*.json", FileName = "EM mode.json", Title = "Export an EM mode" };
        if (dialog.ShowDialog(this) == true)
            await RunAsync(async ct =>
            {
                await File.WriteAllTextAsync(dialog.FileName, JsonSerializer.Serialize(mode, ConfigurationStore.Json), ct);
                viewModel.Status = $"Exported mode · {mode.Name}.";
            });
    }

    private void BulkTargetClick(object sender, RoutedEventArgs e)
    {
        if (BulkTarget.SelectedItem is TargetChoice target)
            viewModel.SetTargets(RuleGrid.SelectedItems.OfType<RuleRow>().ToArray(), target.Value);
    }

    private async void OnModeTargetsChanged(IReadOnlyList<ModeRule> changes)
    {
        if (viewModel.SelectedMode is not { } mode)
            return;
        await RunAsync(async ct =>
        {
            var saved = await Task.Run(() => runtime.UpdateModeTargetsAsync(mode.Id, changes, ct), ct);
            viewModel.AcceptSavedMode(saved, false);
            viewModel.Status = $"Targets saved · {saved.Name}.";
        });
    }

    private void CreateFirstModeClick(object sender, RoutedEventArgs e)
    {
        viewModel.Page = 2;
        BeginModeNameEdit(NewModeInput, null);
    }

    private async void QuickApplyClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ModeDefinition mode })
            await ApplyModeAsync(mode);
    }

    private async Task ApplyModeAsync(ModeDefinition mode, string source = "Desktop")
    {
        await RunAsync(async ct =>
        {
            viewModel.Status = $"Applying · {mode.Name}…";
            var result = await runtime.ApplyModeAsync(mode.Id, source, ct);
            await RefreshAsync(false, true);
            viewModel.SelectedMode = viewModel.Modes.FirstOrDefault(item => item.Id == mode.Id);
            viewModel.Results = result.Results.Select(entry => new OperationRow(entry)).ToArray();
            if (viewModel.Page == 2)
                ModeTabs.SelectedIndex = 2;
            viewModel.Status = $"{mode.Name} · {Labels.Of(result.Outcome)}. {result.HistoryWarning}".TrimEnd();
        });
    }

    private void CopyActivityClick(object sender, RoutedEventArgs e)
    {
        if (ActivityGrid.SelectedItem is not ActivityRow row)
        {
            viewModel.Status = "Select an activity entry first.";
            return;
        }
        try
        {
            System.Windows.Clipboard.SetText(JsonSerializer.Serialize(row.Entry, ConfigurationStore.Json));
            viewModel.Status = "Copied activity details.";
        }
        catch (System.Runtime.InteropServices.ExternalException) { viewModel.Status = "The clipboard is unavailable."; }
    }

    private void FillSettings()
    {
        var settings = viewModel.Settings;
        ThemeInput.SelectedValue = settings.Theme;
        RefreshInput.Text = settings.RefreshSeconds.ToString(CultureInfo.CurrentCulture);
        TimeoutInput.Text = settings.OperationTimeoutSeconds.ToString(CultureInfo.CurrentCulture);
        HistoryInput.Text = settings.HistoryLimit.ToString(CultureInfo.CurrentCulture);
        TrayInput.IsChecked = settings.KeepInTray;
        ConfirmInput.IsChecked = settings.ConfirmClose;
    }

    private async void SaveSettingsClick(object sender, RoutedEventArgs e)
    {
        if (ThemeInput.SelectedValue is not ThemePreference theme ||
            !int.TryParse(RefreshInput.Text, out var refresh) || refresh is < 2 or > 60 ||
            !int.TryParse(TimeoutInput.Text, out var timeout) || timeout is < 1 or > 120 ||
            !int.TryParse(HistoryInput.Text, out var history) || history is < 20 or > 2000)
        {
            viewModel.Status = "Enter a refresh interval of 2–60 s, a timeout of 1–120 s, and a history limit of 20–2,000.";
            return;
        }
        await RunAsync(async ct =>
        {
            var selectedTheme = theme == ThemePreference.System ? App.ReadSystemTheme() : theme;
            var settings = new RuntimeSettings(selectedTheme, refresh, timeout, TrayInput.IsChecked == true,
                ConfirmInput.IsChecked == true, history);
            await runtime.SaveSettingsAsync(settings, ct);
            viewModel.Settings = settings;
            SyncShellSettings();
            await RefreshAsync(false, true);
            FillSettings();
            viewModel.Status = "Settings saved.";
        });
    }

    private void SyncShellSettings()
    {
        var settings = viewModel.Settings;
        timer.Interval = TimeSpan.FromSeconds(settings.RefreshSeconds);
        if (settings.Theme != ThemePreference.System && appliedTheme != settings.Theme)
        {
            App.ApplyTheme(settings.Theme);
            appliedTheme = settings.Theme;
        }
        if (settings.KeepInTray && tray is null)
        {
            tray = new Forms.NotifyIcon { Icon = System.Drawing.SystemIcons.Application, Text = "Environment Manager", Visible = true };
            tray.DoubleClick += (_, _) => RestoreWindow();
            tray.ContextMenuStrip = new Forms.ContextMenuStrip();
            tray.ContextMenuStrip.Opening += (_, _) => FillTrayMenu();
        }
        else if (!settings.KeepInTray && tray is not null)
            DisposeTray();
        if (!changingAdministrator)
            ShowAdministratorState();
    }

    private void ShowAdministratorState(string? message = null)
    {
        var enabled = platform.Administration?.IsEnabled == true;
        AdministratorInput.IsChecked = enabled;
        AdministratorStartupInput.IsChecked = enableAdministratorOnStartup;
        AdministratorStatus.Text = message ?? (enabled
            ? enableAdministratorOnStartup
                ? "On. EM will reconnect when it next starts."
                : "On for this session. Supports Task Manager and Windows Features."
            : administratorInstalled switch
            {
                true => "Off. Enable access without another UAC prompt.",
                false => "Off. Install administrator access once with Windows approval.",
                null => "Off. Checking the installed authorization…"
            });
        AdministratorInput.IsEnabled = !changingAdministrator && administratorInstalled == true;
        AdministratorStartupInput.IsEnabled = !changingAdministrator && (enabled || enableAdministratorOnStartup);
        InstallAdministratorButton.Visibility = administratorInstalled == true ? Visibility.Collapsed : Visibility.Visible;
        InstallAdministratorButton.IsEnabled = !changingAdministrator && administratorInstalled == false &&
            AdministratorInstallation.PackageAvailable;
        RevokeAdministratorButton.Visibility = administratorInstalled == true ? Visibility.Visible : Visibility.Collapsed;
        RevokeAdministratorButton.IsEnabled = !changingAdministrator;
    }

    private async Task ReadAdministratorInstallationAsync(bool restoreOnStartup = false)
    {
        if (changingAdministrator || checkingAdministratorInstallation)
            return;
        checkingAdministratorInstallation = true;
        try
        {
            var installed = await Task.Run(AdministratorInstallation.IsRegistered);
            if (!changingAdministrator && !lifetime.IsCancellationRequested)
            {
                administratorInstalled = installed;
                ShowAdministratorState();
                if (restoreOnStartup && enableAdministratorOnStartup)
                {
                    if (installed && platform.Administration is { } session)
                        await EnableAdministratorAsync(session, restoring: true);
                    else
                        viewModel.Status = "Administrator access stayed off because its Windows authorization is unavailable.";
                }
            }
        }
        finally { checkingAdministratorInstallation = false; }
    }

    private async void InstallAdministratorClick(object sender, RoutedEventArgs e) => await ChangeAdministratorInstallationAsync(true);
    private async void RevokeAdministratorClick(object sender, RoutedEventArgs e) => await ChangeAdministratorInstallationAsync(false);

    private async Task ChangeAdministratorInstallationAsync(bool install)
    {
        if (platform.Administration is not { } session || changingAdministrator)
            return;
        changingAdministrator = true;
        AdministratorInput.IsEnabled = false;
        if (!install)
            session.Disable();
        ShowAdministratorState(install ? "Waiting for Windows to approve installation…" : "Waiting for Windows to approve revocation…");
        string message;
        try
        {
            await AdministratorInstallation.ChangeAsync(install, lifetime.Token);
            administratorInstalled = install;
            message = install
                ? "Installed. You can enable access here without another UAC prompt."
                : "Authorization revoked. Install it again to enable administrator access.";
            if (!install && await SaveAdministratorStartupPreferenceAsync(false) is { } error)
                message += $" {error}";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            message = "Windows approval was cancelled.";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            message = ex.Message;
        }
        finally
        {
            changingAdministrator = false;
        }
        ShowAdministratorState(message);
        await RefreshAsync(false, true);
    }

    private async void AdministratorClick(object sender, RoutedEventArgs e)
    {
        if (platform.Administration is not { } session || changingAdministrator)
            return;
        if (AdministratorInput.IsChecked != true)
        {
            session.Disable();
            await UpdateAdministratorStartupPreferenceAsync(false);
            await RefreshAsync(false, true);
            return;
        }
        await EnableAdministratorAsync(session);
    }

    private async void AdministratorStartupClick(object sender, RoutedEventArgs e)
    {
        var enabled = AdministratorStartupInput.IsChecked == true;
        if (!changingAdministrator && (!enabled || platform.Administration?.IsEnabled == true))
            await UpdateAdministratorStartupPreferenceAsync(enabled);
    }

    private async Task UpdateAdministratorStartupPreferenceAsync(bool enabled)
    {
        changingAdministrator = true;
        ShowAdministratorState("Saving the administrator startup preference…");
        string? error = null;
        try
        {
            error = await SaveAdministratorStartupPreferenceAsync(enabled);
        }
        finally
        {
            changingAdministrator = false;
            ShowAdministratorState(error);
        }
    }

    private async Task<string?> SaveAdministratorStartupPreferenceAsync(bool enabled)
    {
        if (enableAdministratorOnStartup == enabled)
            return null;
        try
        {
            await Task.Run(() => runtime.SaveAdministratorStartupPreferenceAsync(enabled, lifetime.Token), lifetime.Token);
            enableAdministratorOnStartup = enabled;
            return null;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return $"Could not save the administrator startup preference. {ex.Message}";
        }
    }

    private async Task EnableAdministratorAsync(AdministratorSession session, bool restoring = false)
    {
        changingAdministrator = true;
        ShowAdministratorState("Connecting to the installed administrator helper…");
        string? error = null;
        try { await session.EnableAsync(lifetime.Token); }
        catch (OperationCanceledException) { error = "Administrator access is off. Connection was cancelled."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            error = $"Administrator access is off. {ex.Message}";
        }
        finally
        {
            changingAdministrator = false;
            ShowAdministratorState(error);
        }
        if (error is null && !restoring)
            await RefreshAsync(false, true);
        else if (error is not null && restoring)
            viewModel.Status = error;
    }

    private async void ApplicationsTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && ReferenceEquals(e.OriginalSource, sender) && ApplicationsTabs.SelectedIndex == 1 && viewModel.Page == 1)
            await RefreshAsync(false);
    }

    private void FillTrayMenu()
    {
        if (tray?.ContextMenuStrip is not { } menu)
            return;
        while (menu.Items.Count > 0)
            menu.Items[0].Dispose();
        menu.Items.Add("Open EM", null, (_, _) => RestoreWindow());
        var data = runtime.ReadConfiguration().Configuration;
        var name = data.Modes.FirstOrDefault(mode => mode.Id == data.LastModeId)?.Name ?? "No mode applied";
        menu.Items.Add(new Forms.ToolStripMenuItem(name) { Enabled = false });
        if (data.Modes.Count > 0)
        {
            var switchMenu = new Forms.ToolStripMenuItem("Apply mode");
            foreach (var mode in data.Modes)
                switchMenu.DropDownItems.Add(mode.Name, null, async (_, _) => await ApplyModeAsync(mode, "Tray"));
            menu.Items.Add(switchMenu);
        }
        menu.Items.Add("Recent activity", null, (_, _) => { RestoreWindow(); viewModel.Page = 3; });
        menu.Items.Add("Exit EM", null, ExitClick);
    }

    private void ExitClick(object? sender, EventArgs e) { exiting = true; Close(); }

    private void RestoreWindow()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        timer.Start();
        _ = RefreshAsync(false);
    }

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (!exiting && tray is not null)
        {
            e.Cancel = true;
            Hide();
            timer.Stop();
            return;
        }
        if (viewModel.Busy)
        {
            e.Cancel = true;
            operation?.Cancel();
            viewModel.Status = "Cancelling. Close EM again after the operation finishes.";
            return;
        }
        lifetime.Cancel();
        timer.Stop();
        DisposeTray();
    }

    private void DisposeTray()
    {
        if (tray is null)
            return;
        tray.Visible = false;
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
        tray = null;
    }
}

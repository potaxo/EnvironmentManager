using System.Windows;
using System.IO;
using System.Windows.Media;
using EM.Core;
using EM.Runtime;
using EM.Windows;
using Wpf.Ui.Appearance;

namespace EM.Desktop;

public partial class App : System.Windows.Application
{
    private Mutex? instance;
    private AdministratorSession? administration;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var store = new ConfigurationStore(Environment.GetEnvironmentVariable("EM_DATA_DIRECTORY"));
        var group = EM.Core.ApplicationIdentity.Same(store.DirectoryPath, new ConfigurationStore().DirectoryPath)
            ? "default" : ApplicationDefinition.StableId("profile", store.DirectoryPath);
        instance = new Mutex(true, $@"Local\EnvironmentManager.Desktop.{group}", out var acquired);
        if (!acquired)
        {
            System.Windows.MessageBox.Show("EM is already open. Use the notification area to restore the window.", "Environment Manager");
            Shutdown();
            return;
        }
        administration = new AdministratorSession();
        var platform = new WindowsPlatform { Administration = administration };
        var runtime = new EnvironmentRuntime(platform, store);
        RuntimeSettings settings;
        var enableAdministratorOnStartup = false;
        string? notice;
        try
        {
            var initial = await Task.Run(store.Read);
            if (initial.Notice is null && initial.Configuration.Settings.Theme == ThemePreference.System)
            {
                var systemTheme = ReadSystemTheme();
                initial = await Task.Run(() => store.InitializeThemeAsync(systemTheme, CancellationToken.None));
            }
            settings = initial.Configuration.Settings;
            notice = initial.Notice;
            enableAdministratorOnStartup = initial.Configuration.EnableAdministratorOnStartup;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            settings = new();
            notice = $"Could not initialize settings · {ex.Message}";
        }
        ApplyTheme(settings.Theme == ThemePreference.System ? ReadSystemTheme() : settings.Theme);
        MainWindow = new MainWindow(runtime, platform, settings, notice, enableAdministratorOnStartup);
        MainWindow.Show();
    }

    internal static ThemePreference ReadSystemTheme() =>
        ApplicationThemeManager.GetSystemTheme() is SystemTheme.Dark ? ThemePreference.Dark : ThemePreference.Light;

    internal static void ApplyTheme(ThemePreference preference)
    {
        var dark = preference == ThemePreference.Dark;
        ApplicationThemeManager.Apply(dark ? ApplicationTheme.Dark : ApplicationTheme.Light);
        var colors = dark
            ? new[] { "#141D1F", "#1E292B", "#182426", "#304044", "#ECF4F4", "#AEC0C2", "#88D5C6", "#223B39" }
            : new[] { "#F1F5F5", "#FFFFFF", "#E7EEEE", "#D8E3E3", "#142C30", "#50676A", "#176B64", "#DCEDE9" };
        var keys = new[] { "EmCanvas", "EmSurface", "EmRail", "EmLine", "EmText", "EmMuted", "EmAccent", "EmTint" };
        for (var i = 0; i < keys.Length; i++)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[i]));
            brush.Freeze();
            Current.Resources[keys[i]] = brush;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        administration?.Dispose();
        instance?.Dispose();
        base.OnExit(e);
    }
}

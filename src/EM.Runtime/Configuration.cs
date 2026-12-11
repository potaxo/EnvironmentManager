using System.Text.Json;
using System.Text.Json.Serialization;
using EM.Core;

namespace EM.Runtime;

public enum ThemePreference { System, Light, Dark }

public sealed record RuntimeSettings(ThemePreference Theme = ThemePreference.System, int RefreshSeconds = 4,
    int OperationTimeoutSeconds = 8, bool KeepInTray = true, bool ConfirmClose = true, int HistoryLimit = 300);

public sealed record ModeRule(string ApplicationId, DesiredState Target);
public sealed record ModeDefinition(string Id, string Name, IReadOnlyList<ModeRule> Rules);
public sealed record ModePlan(ModeDefinition Mode, IReadOnlyList<PlanItem> Items)
{
    public bool IsSatisfied => Items.All(item => item.Action is PlanAction.Ignore or PlanAction.AlreadySatisfied);
}
public sealed record ModeResult(ModeDefinition Mode, OperationOutcome Outcome, IReadOnlyList<OperationResult> Results,
    ModePlan? FinalPlan, string? HistoryWarning = null);

public sealed record HistoryEntry(DateTimeOffset StartedAt, string Source, string? Mode, string Application,
    DesiredState? Target, ApplicationState? Before, ApplicationState? After, string? Method,
    OperationOutcome Outcome, string? Detail, double ElapsedMs);

public sealed record UserConfiguration(int Version, RuntimeSettings Settings, IReadOnlyList<ModeDefinition> Modes,
    IReadOnlyList<ApplicationDefinition> Applications, IReadOnlyList<HistoryEntry> History, string? LastModeId,
    bool EnableAdministratorOnStartup = false)
{
    public static UserConfiguration Default { get; } = new(1, new(), [], [], [], null);
}

public sealed record ConfigurationRead(UserConfiguration Configuration, string? Notice = null);

public sealed class ConfigurationStore
{
    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public string DirectoryPath { get; }
    public string ConfigurationPath => Path.Combine(DirectoryPath, "configuration.json");

    public ConfigurationStore(string? directory = null)
    {
        DirectoryPath = Path.GetFullPath(directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EnvironmentManager"));
    }

    public ConfigurationRead Read()
    {
        try
        {
            return new(ReadFile(ConfigurationPath));
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FileNotFoundException or DirectoryNotFoundException)
        {
            var missing = ex is FileNotFoundException or DirectoryNotFoundException;
            try
            {
                return new(ReadFile(ConfigurationPath + ".bak"), "Using the last readable configuration backup.");
            }
            catch (Exception backupError) when (backupError is JsonException or InvalidDataException or FileNotFoundException or DirectoryNotFoundException)
            {
                if (missing && backupError is (FileNotFoundException or DirectoryNotFoundException))
                    return new(UserConfiguration.Default);
                return new(UserConfiguration.Default, "Configuration is unreadable. Defaults were loaded. Existing files are preserved.");
            }
        }
    }

    public async Task<ConfigurationRead> InitializeThemeAsync(ThemePreference systemTheme, CancellationToken ct)
    {
        if (systemTheme is not (ThemePreference.Dark or ThemePreference.Light))
            throw new ArgumentOutOfRangeException(nameof(systemTheme));
        var current = Read();
        if (current.Configuration.Settings.Theme != ThemePreference.System || current.Notice is not null)
            return current;

        await using var guard = await AcquireAsync(ct).ConfigureAwait(false);
        current = Read();
        if (current.Configuration.Settings.Theme != ThemePreference.System || current.Notice is not null)
            return current;

        var chosen = current.Configuration with { Settings = current.Configuration.Settings with { Theme = systemTheme } };
        Write(chosen);
        return new(chosen);
    }

    private static UserConfiguration ReadFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var config = JsonSerializer.Deserialize<UserConfiguration>(stream, Json);
        if (config?.Version > UserConfiguration.Default.Version)
            throw new NotSupportedException("Configuration was created by a newer version of EM.");
        if (config is null || config.Version != 1 || config.Settings is null ||
            config.Modes is null || config.Applications is null || config.History is null ||
            config.Modes.Any(mode => mode is null || mode.Rules is null || string.IsNullOrWhiteSpace(mode.Name) ||
                string.IsNullOrWhiteSpace(mode.Id) || mode.Rules.Any(rule => rule is null || string.IsNullOrWhiteSpace(rule.ApplicationId)) ||
                mode.Rules.DistinctBy(rule => rule.ApplicationId, StringComparer.OrdinalIgnoreCase).Count() != mode.Rules.Count) ||
            config.Modes.DistinctBy(mode => mode.Id, StringComparer.OrdinalIgnoreCase).Count() != config.Modes.Count ||
            config.Applications.Any(app => app is null || string.IsNullOrWhiteSpace(app.Id) || string.IsNullOrWhiteSpace(app.Name)) ||
            config.Applications.DistinctBy(app => app.Id, StringComparer.OrdinalIgnoreCase).Count() != config.Applications.Count ||
            config.History.Any(item => item is null))
            throw new InvalidDataException("Invalid EM configuration.");
        return config with { Settings = Normalize(config.Settings) };
    }

    internal static RuntimeSettings Normalize(RuntimeSettings settings) => settings with
    {
        RefreshSeconds = Math.Clamp(settings.RefreshSeconds, 2, 60),
        OperationTimeoutSeconds = Math.Clamp(settings.OperationTimeoutSeconds, 1, 120),
        HistoryLimit = Math.Clamp(settings.HistoryLimit, 20, 2000)
    };

    internal async Task<FileStream> AcquireAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(DirectoryPath);
        var lockPath = Path.Combine(DirectoryPath, "runtime.lock");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 or 11)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
    }

    internal void Write(UserConfiguration config)
    {
        var path = ConfigurationPath;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, config, Json);
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(path))
            {
                var backup = path + ".bak";
                try { _ = ReadFile(path); }
                catch (Exception ex) when (ex is JsonException or InvalidDataException)
                {
                    backup = path + ".invalid-" + Guid.NewGuid().ToString("N");
                }
                File.Replace(temporary, path, backup);
            }
            else
                File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }
}

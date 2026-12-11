using System.Globalization;
using System.Diagnostics;
using EM.Core;
using Microsoft.Win32;

namespace EM.Windows;

internal static class SteamCatalog
{
    internal static bool IsClient(string? executable)
    {
        if (!ApplicationIdentity.Same(Path.GetFileName(executable), "steam.exe") ||
            !WindowsCatalog.IsExe(executable) || !File.Exists(executable))
            return false;
        try
        {
            var version = FileVersionInfo.GetVersionInfo(executable!);
            return ApplicationIdentity.Same(version.CompanyName, "Valve Corporation") &&
                ApplicationIdentity.Same(version.ProductName, "Steam");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    internal static ApplicationDefinition EnrichClient(ApplicationDefinition app)
    {
        if (app.SteamAppId is not null || !IsClient(app.Executable))
            return app;

        var install = Path.GetDirectoryName(app.Executable)!;
        var cef = Path.Combine(install, "bin", "cef");
        var helpers = new List<string>();
        try
        {
            if (Directory.Exists(cef))
                foreach (var version in Directory.EnumerateDirectories(cef, "cef.win*"))
                {
                    var helper = Path.Combine(version, "steamwebhelper.exe");
                    if (File.Exists(helper))
                        helpers.Add(helper);
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return app with
        {
            Adapter = ApplicationAdapter.SteamClient,
            AdditionalExecutables = (app.AdditionalExecutables ?? []).Concat(helpers)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        };
    }

    internal static bool TryGetAppId(string? entry, out uint id)
    {
        id = 0;
        const string prefix = "steam://rungameid/";
        return entry?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true &&
            uint.TryParse(entry.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
    }

    internal static IReadOnlyList<string> GetLibraries(string? executable)
    {
        var root = Path.GetDirectoryName(executable);
        if (root is null)
        {
            try { root = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string; }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }
        if (root is null || !IsLocalPath(root))
            return [];

        var catalog = ReadSmallFile(Path.Combine(root, "steamapps", "libraryfolders.vdf"));
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.Combine(root, "steamapps") };
        foreach (var line in catalog)
        {
            if (ReadValue(line, "path") is { } location && IsLocalPath(location))
                libraries.Add(Path.Combine(location, "steamapps"));
        }
        return libraries.ToArray();
    }

    internal static ApplicationDefinition? FindApplication(string name, uint id, IReadOnlyList<string> libraries)
    {
        var appId = id.ToString(CultureInfo.InvariantCulture);
        foreach (var library in libraries)
        {
            var manifest = ReadSmallFile(Path.Combine(library, $"appmanifest_{appId}.acf"));
            if (Value(manifest, "appid") != appId || Value(manifest, "installdir") is not { Length: > 0 } folder ||
                folder is "." or ".." || folder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                folder.EndsWith('.') || folder.EndsWith(' '))
                continue;
            var installPath = Path.GetFullPath(Path.Combine(library, "common", folder));
            var executable = Path.Combine(installPath, folder + ".exe");
            if (File.Exists(executable) && !WindowsCatalog.IsSharedHost(executable))
                return ApplicationDefinition.Win32(name, executable, "Steam") with { SteamAppId = id, InstallPath = installPath };
        }
        return null;
    }

    private static bool IsLocalPath(string path) => Path.IsPathFullyQualified(path) && path.Length >= 3 && path[1] == ':';

    private static string[] ReadSmallFile(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (file.Exists && file.Length <= 2 * 1024 * 1024)
                return File.ReadAllLines(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return [];
    }

    private static string? Value(string[] lines, string name) =>
        lines.Select(line => ReadValue(line, name)).FirstOrDefault(value => value is not null);

    private static string? ReadValue(string line, string name)
    {
        var field = line.AsSpan().Trim();
        if (field.Length < name.Length + 5 || field[0] != '"' || field[name.Length + 1] != '"' ||
            !field.Slice(1, name.Length).Equals(name, StringComparison.OrdinalIgnoreCase))
            return null;
        var value = field[(name.Length + 2)..].Trim();
        return value.Length >= 2 && value[0] == '"' && value[^1] == '"'
            ? value[1..^1].ToString().Replace(@"\\", @"\", StringComparison.Ordinal) : null;
    }
}

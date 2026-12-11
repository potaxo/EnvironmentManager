using System.ComponentModel;
using System.Runtime.InteropServices;
using EM.Core;
using Microsoft.Win32;
using Microsoft.CSharp.RuntimeBinder;

namespace EM.Windows;

internal static class WindowsCatalog
{
    internal static IReadOnlyList<ApplicationDefinition> Discover(SystemObservation snapshot, CancellationToken ct)
    {
        var apps = new Dictionary<string, ApplicationDefinition>(StringComparer.OrdinalIgnoreCase);
        var steamEntries = new List<(string Name, uint Id)>();
        ReadStartMenu(apps, ct);
        foreach (var app in ReadAppsFolder(steamEntries, ct))
        {
            ct.ThrowIfCancellationRequested();
            apps.TryAdd(app.Id, PackageMetadata.Enhance(app));
        }
        if (steamEntries.Count > 0)
        {
            var steamClient = apps.Values.FirstOrDefault(app => ApplicationIdentity.Same(Path.GetFileName(app.Executable), "steam.exe"));
            var libraries = SteamCatalog.GetLibraries(steamClient?.Executable);
            foreach (var entry in steamEntries.DistinctBy(entry => entry.Id))
            {
                ct.ThrowIfCancellationRequested();
                if (SteamCatalog.FindApplication(entry.Name, entry.Id, libraries) is { } app)
                    apps.TryAdd(app.Id, app);
            }
        }
        AddInstalledMetadata(apps, ct);
        foreach (var administrative in AdministrativeTargets.Discover())
            apps[administrative.Id] = apps.TryGetValue(administrative.Id, out var discovered)
                ? discovered with { RequiresElevation = administrative.RequiresElevation } : administrative;

        var associatedPrograms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in apps.Values.ToArray())
        {
            var adapted = SteamCatalog.EnrichClient(RecognizeLeiGod(app));
            apps[app.Id] = adapted;
            associatedPrograms.UnionWith(adapted.AdditionalExecutables ?? []);
        }

        var visible = snapshot.Windows.Select(window => window.AppPid).ToHashSet();
        foreach (var process in snapshot.Processes)
        {
            ct.ThrowIfCancellationRequested();
            if (process.Aumid is { } aumid && process.PackageFamily is { } family &&
                aumid.StartsWith(family + "!", StringComparison.OrdinalIgnoreCase))
            {
                var id = ApplicationDefinition.StableId("package", aumid);
                if (!apps.ContainsKey(id) && visible.Contains(process.Pid))
                    apps.Add(id, PackageMetadata.Enhance(new(id, process.Name, ApplicationKind.Packaged, "Running window",
                        Aumid: aumid, PackageFamily: family, PackageFullName: process.PackageFullName)));
            }
            else if (process.PackageFamily is null && IsExe(process.Executable) && visible.Contains(process.Pid) &&
                !IsSharedHost(process.Executable!) && !associatedPrograms.Contains(process.Executable!))
            {
                var app = ApplicationDefinition.Win32(process.Name, process.Executable!, "Running window");
                apps.TryAdd(app.Id, app);
            }
        }
        return apps.Values.OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    internal static ApplicationDefinition RecognizeLeiGod(ApplicationDefinition app)
    {
        if (app.Executable is not { } launcher || !IsExe(launcher) ||
            !ApplicationIdentity.Same(Path.GetFileName(launcher), "leigod_launcher.exe"))
            return app;
        var client = Path.Combine(Path.GetDirectoryName(launcher)!, "leigod.exe");
        return File.Exists(client) ? app with
        {
            AdditionalExecutables = (app.AdditionalExecutables ?? []).Append(client)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            RequiresElevation = true
        } : app;
    }

    internal static bool IsExe(string? path) => path is not null && Path.IsPathFullyQualified(path) &&
        Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSharedHost(string path) => Path.GetFileNameWithoutExtension(path).ToUpperInvariant() is
        "APPLICATIONFRAMEHOST" or "RUNTIMEBROKER" or "MSEDGEWEBVIEW2" or "SVCHOST" or
        "SHELLEXPERIENCEHOST" or "STARTMENUEXPERIENCEHOST" or "DLLHOST" or "EXPLORER";

    private static IReadOnlyList<ApplicationDefinition> ReadAppsFolder(List<(string Name, uint Id)> steamEntries, CancellationToken ct)
    {
        var results = new List<ApplicationDefinition>();
        object? shell = null, folder = null, items = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!);
            folder = ((dynamic)shell!).NameSpace("shell:AppsFolder");
            if (folder is null)
                return results;
            items = ((dynamic)folder).Items();
            var count = (int)((dynamic)items!).Count;
            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                object? item = null;
                try
                {
                    item = ((dynamic)items!).Item(i);
                    if (item is null)
                        continue;
                    var entry = (dynamic)item;
                    string name = entry.Name;
                    string? aumid = entry.ExtendedProperty("System.AppUserModel.ID") as string;
                    string? family = aumid?.Contains('!') == true
                        ? entry.ExtendedProperty("System.AppUserModel.PackageFamilyName") as string : null;
                    if (!string.IsNullOrWhiteSpace(family) && aumid?.StartsWith(family + "!", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        results.Add(new(ApplicationDefinition.StableId("package", aumid), name, ApplicationKind.Packaged,
                            "Shell AppsFolder", Aumid: aumid, PackageFamily: family));
                        continue;
                    }

                    string? target = entry.ExtendedProperty("System.Link.TargetParsingPath") as string;
                    if (IsExe(target) && File.Exists(target) && !IsSharedHost(target!))
                        results.Add(ApplicationDefinition.Win32(name, Path.GetFullPath(target!), "Shell AppsFolder"));
                    else if (SteamCatalog.TryGetAppId(target ?? aumid, out var steamId))
                        steamEntries.Add((name, steamId));
                }
                catch (Exception ex) when (ex is COMException or RuntimeBinderException) { }
                finally { Release(item); }
            }
        }
        catch (Exception ex) when (ex is COMException or RuntimeBinderException) { }
        finally { Release(items); Release(folder); Release(shell); }
        return results;
    }

    private static void ReadStartMenu(Dictionary<string, ApplicationDefinition> apps, CancellationToken ct)
    {
        var folders = new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms };
        object? shell = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!);
            foreach (var specialFolder in folders)
            {
                var folder = Environment.GetFolderPath(specialFolder);
                if (!Directory.Exists(folder))
                    continue;
                foreach (var path in Directory.EnumerateFiles(folder, "*.lnk",
                    new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                {
                    ct.ThrowIfCancellationRequested();
                    var app = ResolveShortcut(shell!, path, Path.GetFileNameWithoutExtension(path), "Start Menu");
                    if (app is not null)
                        apps.TryAdd(app.Id, app);
                }
            }
        }
        catch (Exception ex) when (ex is COMException or RuntimeBinderException or IOException or UnauthorizedAccessException) { }
        finally { Release(shell); }
    }

    internal static ApplicationDefinition? ResolveShortcut(string path, string name, string source)
    {
        object? shell = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!);
            return ResolveShortcut(shell!, path, name, source);
        }
        finally { Release(shell); }
    }

    private static ApplicationDefinition? ResolveShortcut(object shell, string path, string name, string source)
    {
        object? link = null;
        try
        {
            link = ((dynamic)shell).CreateShortcut(path);
            string target = ((dynamic)link!).TargetPath;
            return IsExe(target) && File.Exists(target) && !IsSharedHost(target)
                ? ApplicationDefinition.Win32(name, Path.GetFullPath(target), source, path) : null;
        }
        catch (Exception ex) when (ex is COMException or RuntimeBinderException) { return null; }
        finally { Release(link); }
    }

    private static void AddInstalledMetadata(Dictionary<string, ApplicationDefinition> apps, CancellationToken ct)
    {
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var installed = OpenUninstall(hive, view);
            if (installed is null)
                continue;
            foreach (var name in installed.GetSubKeyNames())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var entry = installed.OpenSubKey(name);
                    if (entry?.GetValue("DisplayIcon") is not string icon)
                        continue;
                    var end = icon.LastIndexOf(',');
                    if (end > 0 && int.TryParse(icon[(end + 1)..], out _))
                        icon = icon[..end];
                    icon = icon.Trim().Trim('"');
                    var id = ApplicationDefinition.StableId("win32", icon);
                    if (apps.TryGetValue(id, out var app))
                        apps[id] = app with
                        {
                            Publisher = app.Publisher ?? entry.GetValue("Publisher") as string,
                            InstallPath = app.InstallPath ?? entry.GetValue("InstallLocation") as string
                        };
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
            }
        }
    }

    private static RegistryKey? OpenUninstall(RegistryHive hive, RegistryView view)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            return root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return null;
        }
    }

    internal static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
            Marshal.ReleaseComObject(value);
    }
}

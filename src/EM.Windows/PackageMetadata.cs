using System.Xml.Linq;
using EM.Core;

namespace EM.Windows;

internal static class PackageMetadata
{
    internal static ApplicationDefinition Enhance(ApplicationDefinition app)
    {
        if (app.PackageFamily is null || app.Aumid is null)
            return app;

        foreach (var fullName in RegisteredPackages(app.PackageFamily))
        {
            var folder = PackagePath(fullName);
            if (app.PackageFullName is null)
                app = app with { PackageFullName = fullName, InstallPath = folder };
            var entryId = app.Aumid[(app.PackageFamily.Length + 1)..];
            if (folder is null)
                continue;
            try
            {
                var manifest = XDocument.Load(Path.Combine(folder, "AppxManifest.xml"));
                var entry = manifest.Descendants().FirstOrDefault(node =>
                    node.Name.LocalName == "Application" && (string?)node.Attribute("Id") == entryId);
                if (entry is null)
                    continue;
                var behavior = Attribute(entry, "RuntimeBehavior");
                var trust = Attribute(entry, "TrustLevel");
                var entryPoint = Attribute(entry, "EntryPoint");
                var kind = behavior switch
                {
                    "packagedClassicApp" or "win32App" => ApplicationKind.PackagedDesktop,
                    "windowsApp" => ApplicationKind.Uwp,
                    _ when ApplicationIdentity.Same(entryPoint, "Windows.FullTrustApplication") ||
                        ApplicationIdentity.Same(entryPoint, "Windows.PartialTrustApplication") => ApplicationKind.PackagedDesktop,
                    _ when !string.IsNullOrWhiteSpace(entryPoint) && !entryPoint.StartsWith("Windows.", StringComparison.OrdinalIgnoreCase) =>
                        ApplicationKind.Uwp,
                    _ => ApplicationKind.Packaged
                };
                var executable = Attribute(entry, "Executable");
                var visual = entry.Elements().FirstOrDefault(node => node.Name.LocalName == "VisualElements");
                var logo = visual is null ? null : Attribute(visual, "Square44x44Logo");
                var publisher = manifest.Root?.Elements().FirstOrDefault(node => node.Name.LocalName == "Identity");
                return app with
                {
                    Kind = kind, PackageFullName = fullName, InstallPath = folder,
                    Executable = executable is null ? null : Path.GetFullPath(Path.Combine(folder, executable)),
                    Publisher = publisher is null ? null : Attribute(publisher, "Publisher"),
                    PackageRuntime = behavior ?? entryPoint, PackageTrust = trust,
                    IconPath = logo is null ? null : ResolveLogo(Path.Combine(folder, logo))
                };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException) { }
        }
        return app;
    }

    private static string? Attribute(XElement element, string name) =>
        element.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == name)?.Value;

    private static string? ResolveLogo(string path)
    {
        if (File.Exists(path))
            return path;
        var folder = Path.GetDirectoryName(path);
        try
        {
            return folder is null ? null : Directory.EnumerateFiles(folder,
                Path.GetFileNameWithoutExtension(path) + ".*" + Path.GetExtension(path))
                .OrderByDescending(candidate => candidate.Contains("targetsize-48", StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static unsafe string[] RegisteredPackages(string family)
    {
        uint count = 0;
        uint length = 0;
        if (Native.GetPackagesByPackageFamily(family, ref count, null, ref length, null) != Native.InsufficientBuffer ||
            count is 0 or > 1024 || length is 0 or > 65536)
            return [];
        var names = new nint[count];
        var buffer = new char[length];
        fixed (nint* pointers = names)
        fixed (char* chars = buffer)
        {
            if (Native.GetPackagesByPackageFamily(family, ref count, pointers, ref length, chars) != 0)
                return [];
            var result = new string[count];
            for (var i = 0; i < count; i++)
                result[i] = new string((char*)pointers[i]);
            return result.OrderByDescending(name => Version.TryParse(name.Split('_').ElementAtOrDefault(1), out var version) ? version : null).ToArray();
        }
    }

    private static unsafe string? PackagePath(string fullName)
    {
        uint length = 0;
        if (Native.GetPackagePathByFullName(fullName, ref length, null) != Native.InsufficientBuffer ||
            length is 0 or > 32768)
            return null;
        var buffer = new char[length];
        fixed (char* path = buffer)
            return Native.GetPackagePathByFullName(fullName, ref length, path) == 0
                ? new string(path, 0, (int)length - 1) : null;
    }
}

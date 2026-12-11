using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace EM.Windows;

public static class AdministratorInstallation
{
    private const string Launcher = "EM.ProtectedLauncher.exe";
    private const string Broker = "EM.AdminBroker.exe";
    private const int InteractiveToken = 3;
    private const int CreateOrUpdateWithoutPrincipalAce = 0x16;
    private const int UseSessionAndSid = 0xC;
    private const int NotFound = unchecked((int)0x80070002);
    private static readonly string[] Files =
        [Launcher, Broker, "EM.AdminBroker.dll", "EM.AdminBroker.deps.json", "EM.AdminBroker.runtimeconfig.json",
            "EM.Windows.dll", "EM.Core.dll"];
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static string DirectoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Environment Manager Administrator v1");
    internal static string BrokerPath => Path.Combine(DirectoryPath, Broker);

    public static bool PackageAvailable => File.Exists(Path.Combine(AppContext.BaseDirectory, Launcher));

    public static bool IsRegistered()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is not { } sid)
            return false;
        try
        {
            dynamic scheduler = Connect();
            dynamic folder = scheduler.GetFolder("\\");
            dynamic task = folder.GetTask(TaskName(sid));
            return task.Enabled;
        }
        catch (COMException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    public static async Task ChangeAsync(bool install, CancellationToken ct)
    {
        if (install && !PackageAvailable)
            throw new IOException("This release does not contain the administrator installation package.");
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User ?? throw new UnauthorizedAccessException("The signed-in user could not be verified.");
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, Broker))
        {
            UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.SystemDirectory,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        start.ArgumentList.Add(install ? "--install" : "--revoke");
        start.ArgumentList.Add(sid.Value);
        using var helper = await Task.Run(() => Process.Start(start), ct).ConfigureAwait(false)
            ?? throw new IOException("Windows did not start administrator setup.");
        await helper.WaitForExitAsync(ct).ConfigureAwait(false);
        if (helper.ExitCode != 0)
            throw new IOException(helper.ExitCode switch
            {
                2 => "Setup requires approval from the same Windows administrator account that is running EM.",
                4 => "The protected installation could not be verified. Reinstall from a trusted package.",
                _ => $"Windows administrator setup did not complete (0x{helper.ExitCode:X8})."
            });
    }

    public static int Configure(bool install, string requestedSid)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is not { } sid || sid.Value != requestedSid ||
                !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return 2;

            dynamic scheduler = Connect();
            dynamic folder = scheduler.GetFolder("\\");
            string task = TaskName(sid);
            if (!install)
            {
                try { folder.DeleteTask(task, 0); }
                catch (COMException ex) when (ex.HResult == NotFound) { }
                return 0;
            }

            if (!InstallFiles())
                return 4;
            dynamic definition = scheduler.NewTask(0);
            definition.RegistrationInfo.Description = "Environment Manager's on-demand administrator helper for supported Windows applications.";
            definition.Principal.UserId = sid.Value;
            definition.Principal.LogonType = InteractiveToken;
            definition.Principal.RunLevel = 1; // TASK_RUNLEVEL_HIGHEST
            definition.Settings.AllowDemandStart = true;
            definition.Settings.DisallowStartIfOnBatteries = false;
            definition.Settings.StopIfGoingOnBatteries = false;
            definition.Settings.ExecutionTimeLimit = "PT0S";
            definition.Settings.MultipleInstances = 0; // TASK_INSTANCES_PARALLEL
            dynamic action = definition.Actions.Create(0); // TASK_ACTION_EXEC
            action.Path = Path.Combine(DirectoryPath, Launcher);
            action.WorkingDirectory = DirectoryPath;
            action.Arguments = "$(Arg0) $(Arg1) $(Arg2)";
            string access = $"O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFX;;;{sid.Value})";
            folder.RegisterTaskDefinition(task, definition, CreateOrUpdateWithoutPrincipalAce,
                sid.Value, null, InteractiveToken, access);
            return 0;
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidOperationException or
            Win32Exception or ArgumentException)
        {
            return ex.HResult;
        }
    }

    internal static void Start(string pipeName, Process parent, SecurityIdentifier sid)
    {
        try
        {
            dynamic scheduler = Connect();
            dynamic folder = scheduler.GetFolder("\\");
            dynamic task = folder.GetTask(TaskName(sid));
            var parameters = new[] { pipeName, parent.Id.ToString(CultureInfo.InvariantCulture),
                parent.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture) };
            task.RunEx(parameters, UseSessionAndSid, parent.SessionId, sid.Value);
        }
        catch (COMException ex)
        {
            throw new IOException(ex.HResult == NotFound
                ? "Install administrator access once in Settings before enabling it."
                : $"Windows could not start the installed administrator helper (0x{ex.HResult:X8}).", ex);
        }
    }

    internal static bool IsInstalledBroker(uint pid)
    {
        using var process = Native.OpenProcess(0x1000, 0, checked((int)pid));
        if (process.IsInvalid)
            return false;
        unsafe
        {
            const int Capacity = 1024;
            var path = stackalloc char[Capacity];
            uint length = Capacity;
            return Native.QueryFullProcessImageName(process, 0, path, ref length) != 0 &&
                StringComparer.OrdinalIgnoreCase.Equals(new string(path, 0, checked((int)length)), BrokerPath);
        }
    }

    private static dynamic Connect()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service") ??
            throw new InvalidOperationException("Windows Task Scheduler is unavailable.");
        dynamic scheduler = Activator.CreateInstance(type) ??
            throw new InvalidOperationException("Windows Task Scheduler could not be opened.");
        scheduler.Connect();
        return scheduler;
    }

    private static string TaskName(SecurityIdentifier sid) => $"Environment Manager Administrator v1 ({sid.Value})";

    private static bool InstallFiles()
    {
        var directory = new DirectoryInfo(DirectoryPath);
        var security = new DirectorySecurity();
        security.SetOwner(Administrators);
        security.SetAccessRuleProtection(true, false);
        foreach (var principal in new[] { Administrators, System, Users })
            security.AddAccessRule(new(principal, principal.Equals(Users)
                ? FileSystemRights.ReadAndExecute : FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                AccessControlType.Allow));
        if (!directory.Exists)
        {
            directory.Create(security);
            directory.Refresh();
        }
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0 ||
            !IsProtected(directory.GetAccessControl()))
            return false;
        foreach (var name in Files)
        {
            var source = Path.Combine(AppContext.BaseDirectory, name);
            var destination = new FileInfo(Path.Combine(directory.FullName, name));
            if (!destination.Exists)
            {
                var fileAccess = new FileSecurity();
                fileAccess.SetOwner(Administrators);
                fileAccess.SetAccessRuleProtection(true, false);
                foreach (var principal in new[] { Administrators, System, Users })
                    fileAccess.AddAccessRule(new(principal, principal.Equals(Users)
                        ? FileSystemRights.ReadAndExecute : FileSystemRights.FullControl, AccessControlType.Allow));
                var staging = new FileInfo(Path.Combine(directory.FullName, Guid.NewGuid().ToString("N") + ".tmp"));
                try
                {
                    using (var input = File.OpenRead(source))
                    using (var output = staging.Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
                        4096, FileOptions.None, fileAccess))
                        input.CopyTo(output);
                    staging.MoveTo(destination.FullName, overwrite: false);
                }
                finally
                {
                    if (!StringComparer.OrdinalIgnoreCase.Equals(staging.FullName, destination.FullName))
                        staging.Delete();
                }
                continue;
            }
            if ((destination.Attributes & FileAttributes.ReparsePoint) != 0 ||
                !IsProtected(destination.GetAccessControl()) ||
                !File.ReadAllBytes(source).AsSpan().SequenceEqual(File.ReadAllBytes(destination.FullName)))
                return false;
        }
        return true;
    }

    private static bool IsProtected(FileSystemSecurity security)
    {
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner ||
            !owner.Equals(Administrators) && !owner.Equals(System))
            return false;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow && !rule.IdentityReference.Equals(Administrators) &&
                !rule.IdentityReference.Equals(System) &&
                (rule.FileSystemRights & ~(FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize)) != 0)
                return false;
        }
        return true;
    }
}

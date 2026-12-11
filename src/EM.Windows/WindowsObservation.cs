using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using EM.Core;
using Microsoft.Win32.SafeHandles;

namespace EM.Windows;

internal sealed class WindowsObservation
{
    private readonly int sessionId = GetCurrentSession();
    private readonly object cpuGate = new();
    private (long Idle, long Total)? previousCpu;

    public SystemObservation Capture(CancellationToken ct, string? directWindowProcess = null)
    {
        var timestamp = DateTimeOffset.UtcNow;
        var processes = new Dictionary<int, ProcessObservation>();
        var running = directWindowProcess is null ? Process.GetProcesses() : Process.GetProcessesByName(directWindowProcess);
        try
        {
            foreach (var process in running)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (process.SessionId != sessionId)
                        continue;
                    var identity = ReadProcess(process.Id, process.ProcessName);
                    if (identity.StartedAt is not null)
                    {
                        try
                        {
                            identity = identity with
                            {
                                WorkingSet = process.WorkingSet64,
                                PrivateMemory = process.PrivateMemorySize64
                            };
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
                    }
                    processes.Add(process.Id, identity);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            }
        }
        finally
        {
            foreach (var process in running)
                process.Dispose();
        }

        var foreground = Native.GetForegroundWindow();
        var windows = new List<WindowObservation>();
        var ok = Native.EnumWindows((hwnd, _) =>
        {
            if (ct.IsCancellationRequested)
                return 0;
            if (directWindowProcess is not null)
            {
                Native.GetWindowThreadProcessId(hwnd, out var owner);
                if (!processes.ContainsKey(owner))
                    return 1;
            }
            var window = ReadWindow(hwnd, foreground, processes);
            if (window is not null)
                windows.Add(window);
            return 1;
        }, 0) != 0;
        ct.ThrowIfCancellationRequested();
        if (directWindowProcess is not null)
            return new(timestamp, processes.Values.ToArray(), windows, ok);
        var memory = new Native.MemoryStatus { Length = (uint)Marshal.SizeOf<Native.MemoryStatus>() };
        var memoryAvailable = Native.GlobalMemoryStatusEx(ref memory) != 0;
        return new(timestamp, processes.Values.ToArray(), windows, ok, SampleCpu(),
            memoryAvailable ? (long)memory.TotalPhysical : null, memoryAvailable ? (long)memory.AvailablePhysical : null);
    }

    private static int GetCurrentSession()
    {
        using var current = Process.GetCurrentProcess();
        return current.SessionId;
    }

    internal static ProcessObservation ReadProcess(int pid, string name = "")
    {
        using var handle = Native.OpenProcess(0x1000, 0, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (handle.IsInvalid)
            return new(pid, null, name, null, null, null, null, null, null, false,
                AccessDenied: Marshal.GetLastPInvokeError() == Native.AccessDenied);
        return ReadProcess(handle, pid, name);
    }

    internal static unsafe ProcessObservation ReadProcess(SafeProcessHandle handle, int pid, string name = "")
    {
        var started = Native.GetProcessTimes(handle, out var created, out var exited, out var kernel, out var user) != 0
            && exited == 0 ? DateTimeOffset.FromFileTime(created).ToUniversalTime() : (DateTimeOffset?)null;
        uint length = 1024;
        var path = stackalloc char[(int)length];
        string? executable = Native.QueryFullProcessImageName(handle, 0, path, ref length) != 0
            ? new string(path, 0, (int)length) : null;
        var imageError = executable is null ? Marshal.GetLastPInvokeError() : 0;
        if (imageError == Native.InsufficientBuffer)
        {
            length = 32768;
            var longBuffer = new char[length];
            fixed (char* longPath = longBuffer)
                executable = Native.QueryFullProcessImageName(handle, 0, longPath, ref length) != 0
                    ? new string(longPath, 0, (int)length) : null;
            imageError = executable is null ? Marshal.GetLastPInvokeError() : 0;
        }
        var (family, familyResult) = ReadIdentity(handle, Native.GetPackageFamilyName);
        var (aumid, appResult) = family is null ? (null, familyResult) : ReadIdentity(handle, Native.GetApplicationUserModelId);
        var fullName = family is null ? null : ReadIdentity(handle, Native.GetPackageFullName).Text;
        return new(pid, started, name, executable, aumid, family, null, null,
            started is null ? null : TimeSpan.FromTicks(kernel + user),
            (familyResult is 0 or Native.NoPackage) && (appResult is 0 or Native.NoApplication or Native.NoPackage)
                && (executable is not null || aumid is not null || family is not null), fullName,
            imageError == Native.AccessDenied || familyResult == Native.AccessDenied || appResult == Native.AccessDenied);
    }

    private unsafe delegate int ReadIdentityValue(SafeProcessHandle handle, ref uint size, char* buffer);

    private static unsafe (string? Text, int Result) ReadIdentity(SafeProcessHandle handle, ReadIdentityValue read)
    {
        uint size = 0;
        var result = read(handle, ref size, null);
        if (result != Native.InsufficientBuffer || size is 0 or > 8192)
            return (null, result);
        var buffer = stackalloc char[(int)size];
        result = read(handle, ref size, buffer);
        return (result == 0 && size > 0 ? new string(buffer, 0, (int)size - 1) : null, result);
    }

    internal static WindowObservation? ReadWindow(nint hwnd, nint foreground,
        IReadOnlyDictionary<int, ProcessObservation>? processes = null)
    {
        const uint ownerRelation = 4;
        const uint cloakedAttribute = 14;
        if (Native.IsWindowVisible(hwnd) == 0 || Native.GetWindow(hwnd, ownerRelation) != 0 ||
            (Native.DwmGetWindowAttribute(hwnd, cloakedAttribute, out var cloaked, sizeof(int)) == 0 && cloaked != 0))
            return null;

        var thread = Native.GetWindowThreadProcessId(hwnd, out var owner);
        if (thread == 0)
            return null;
        var className = WindowClass(hwnd);
        var extendedStyle = Native.GetWindowLong(hwnd, -20);
        if ((extendedStyle & 0x80) != 0 && (extendedStyle & 0x40000) == 0)
            return null;
        var title = WindowTitle(hwnd);
        var ownerIdentity = processes is null ? ReadProcess(owner) : processes.GetValueOrDefault(owner);
        var appPid = owner;
        if (className == "ApplicationFrameWindow")
        {
            if (!ApplicationIdentity.Same(ownerIdentity?.Executable,
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "ApplicationFrameHost.exe")))
                return null;

            var children = new HashSet<int>();
            Native.EnumChildWindows(hwnd, (child, _) =>
            {
                Native.GetWindowThreadProcessId(child, out var pid);
                if (pid != 0 && pid != owner)
                {
                    var process = processes is null ? ReadProcess(pid) : processes.GetValueOrDefault(pid);
                    if (process?.PackageFamily is not null && process.StartedAt is not null)
                        children.Add(pid);
                }
                return 1;
            }, 0);
            if (children.Count != 1)
                return null;
            appPid = children.Single();
        }

        var popup = Native.GetLastActivePopup(hwnd);
        var modal = Native.IsWindowEnabled(hwnd) == 0;
        return new(hwnd, owner, appPid, thread, className, title,
            foreground == hwnd || modal && foreground == popup, modal, ownerIdentity?.StartedAt, Native.IsIconic(hwnd) != 0);
    }

    private static unsafe string WindowClass(nint hwnd)
    {
        const int size = 256;
        var buffer = stackalloc char[size];
        return new string(buffer, 0, Native.GetClassName(hwnd, buffer, size));
    }

    private static unsafe string WindowTitle(nint hwnd)
    {
        const int size = 1024;
        var buffer = stackalloc char[size];
        return new string(buffer, 0, Native.GetWindowText(hwnd, buffer, size));
    }

    private double? SampleCpu()
    {
        lock (cpuGate)
        {
            if (Native.GetSystemTimes(out var idle, out var kernel, out var user) == 0)
                return null;
            var total = kernel + user;
            var previous = previousCpu;
            previousCpu = (idle, total);
            if (previous is null || total <= previous.Value.Total)
                return null;
            return Math.Clamp(100.0 * (1 - (double)(idle - previous.Value.Idle) / (total - previous.Value.Total)), 0, 100);
        }
    }
}

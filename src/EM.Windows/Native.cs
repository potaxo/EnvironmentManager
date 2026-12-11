using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace EM.Windows;

internal static partial class Native
{
    [LibraryImport("kernel32", SetLastError = true)]
    internal static partial int GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    [LibraryImport("kernel32", SetLastError = true)]
    internal static partial int GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    [LibraryImport("advapi32", SetLastError = true)]
    internal static partial int OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    internal const int InsufficientBuffer = 122;
    internal const int AccessDenied = 5;
    internal const int NoPackage = 15700;
    internal const int NoApplication = 15703;

    [LibraryImport("kernel32", SetLastError = true)]
    internal static partial SafeProcessHandle OpenProcess(uint access, int inherit, int pid);

    [LibraryImport("kernel32", SetLastError = true)]
    internal static partial int GetProcessTimes(SafeProcessHandle process, out long creation, out long exit,
        out long kernel, out long user);

    [LibraryImport("kernel32", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    internal static unsafe partial int QueryFullProcessImageName(SafeProcessHandle process, int flags, char* path,
        ref uint length);

    [LibraryImport("kernel32")]
    internal static unsafe partial int GetApplicationUserModelId(SafeProcessHandle process, ref uint length, char* value);

    [LibraryImport("kernel32")]
    internal static unsafe partial int GetPackageFamilyName(SafeProcessHandle process, ref uint length, char* value);

    [LibraryImport("kernel32")]
    internal static unsafe partial int GetPackageFullName(SafeProcessHandle process, ref uint length, char* value);

    [LibraryImport("kernel32", StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial int GetPackagesByPackageFamily(string family, ref uint count, nint* names,
        ref uint length, char* buffer);

    [LibraryImport("kernel32", StringMarshalling = StringMarshalling.Utf16)]
    internal static unsafe partial int GetPackagePathByFullName(string name, ref uint length, char* path);

    [LibraryImport("kernel32")]
    internal static partial int GetSystemTimes(out long idle, out long kernel, out long user);

    [LibraryImport("kernel32")]
    internal static partial int GlobalMemoryStatusEx(ref MemoryStatus memory);

    [StructLayout(LayoutKind.Sequential)]
    internal struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPage, AvailablePage, TotalVirtual,
            AvailableVirtual, AvailableExtended;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate int WindowCallback(nint hwnd, nint data);

    [DllImport("user32", SetLastError = true)]
    internal static extern int EnumWindows(WindowCallback callback, nint data);

    [DllImport("user32")]
    internal static extern int EnumChildWindows(nint parent, WindowCallback callback, nint data);

    [LibraryImport("user32")]
    internal static partial nint GetForegroundWindow();

    [LibraryImport("user32")]
    internal static partial int SetForegroundWindow(nint hwnd);

    [LibraryImport("user32")]
    internal static partial int ShowWindowAsync(nint hwnd, int show);

    [LibraryImport("user32")]
    internal static partial int IsIconic(nint hwnd);

    [LibraryImport("user32")]
    internal static partial uint GetWindowThreadProcessId(nint hwnd, out int pid);

    [LibraryImport("user32")]
    internal static partial nint GetWindow(nint hwnd, uint relation);

    [LibraryImport("user32", EntryPoint = "GetWindowLongW")]
    internal static partial int GetWindowLong(nint hwnd, int index);

    [LibraryImport("user32")]
    internal static partial nint GetLastActivePopup(nint hwnd);

    [LibraryImport("user32")]
    internal static partial int IsWindowVisible(nint hwnd);

    [LibraryImport("user32")]
    internal static partial int IsWindowEnabled(nint hwnd);

    [LibraryImport("user32", EntryPoint = "GetClassNameW")]
    internal static unsafe partial int GetClassName(nint hwnd, char* text, int maxLength);

    [LibraryImport("user32", EntryPoint = "GetWindowTextW")]
    internal static unsafe partial int GetWindowText(nint hwnd, char* text, int maxLength);

    [LibraryImport("dwmapi")]
    internal static partial int DwmGetWindowAttribute(nint hwnd, uint attribute, out int value, int length);

    [LibraryImport("user32", EntryPoint = "PostMessageW", SetLastError = true)]
    internal static partial int PostMessage(nint hwnd, uint message, nint wParam, nint lParam);
}

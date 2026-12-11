#define _UNICODE
#include <windows.h>
#include <wchar.h>
#include <stdio.h>

/* The scheduled action starts here before the managed runtime can read user-controlled
   startup hooks or profiler settings. Only the interactive pipe handshake is passed in. */
static BOOL is_pipe(const wchar_t *value)
{
    if (wcslen(value) != 41 || wcsncmp(value, L"EM.Admin.", 9) != 0)
        return FALSE;
    return wcsspn(value + 9, L"0123456789abcdef") == 32;
}

static BOOL is_number(const wchar_t *value, size_t max)
{
    size_t length = wcslen(value);
    return length > 0 && length <= max && wcsspn(value, L"0123456789") == length;
}

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE previous, PWSTR line, int show)
{
    int count = 0;
    PWSTR *args = CommandLineToArgvW(GetCommandLineW(), &count);
    wchar_t executable[MAX_PATH], directory[MAX_PATH], root[MAX_PATH], system[MAX_PATH];
    wchar_t command[512], environment[4 * MAX_PATH + 100];
    DWORD length = GetModuleFileNameW(NULL, directory, MAX_PATH);
    UINT root_length = GetSystemWindowsDirectoryW(root, MAX_PATH);
    UINT system_length = GetSystemDirectoryW(system, MAX_PATH);
    int result = 1;
    if (!args || count != 4 || !is_pipe(args[1]) || !is_number(args[2], 10) ||
        !is_number(args[3], 19) || length == 0 || length >= MAX_PATH ||
        root_length == 0 || root_length >= MAX_PATH || system_length == 0 || system_length >= MAX_PATH)
        goto finish;
    wchar_t *last_separator = wcsrchr(directory, L'\\');
    if (!last_separator)
        goto finish;

    *last_separator = 0;
    if (swprintf(executable, MAX_PATH, L"%ls\\EM.AdminBroker.exe", directory) < 0 ||
        swprintf(command, ARRAYSIZE(command), L"\"%ls\" %ls %ls %ls", executable, args[1], args[2], args[3]) < 0)
        goto finish;

    wchar_t *entry = environment;
    entry += swprintf(entry, MAX_PATH + 16, L"PATH=%ls", system) + 1;
    entry += swprintf(entry, MAX_PATH + 16, L"SystemRoot=%ls", root) + 1;
    entry += swprintf(entry, MAX_PATH + 16, L"windir=%ls", root) + 1;
    *entry = 0;

    STARTUPINFOW startup = { 0 };
    startup.cb = sizeof(startup);
    PROCESS_INFORMATION child;
    if (CreateProcessW(executable, command, NULL, NULL, FALSE, CREATE_UNICODE_ENVIRONMENT,
        environment, directory, &startup, &child))
    {
        DWORD exit_code;
        CloseHandle(child.hThread);
        if (WaitForSingleObject(child.hProcess, INFINITE) == WAIT_OBJECT_0 &&
            GetExitCodeProcess(child.hProcess, &exit_code))
            result = (int)exit_code;
        CloseHandle(child.hProcess);
    }
finish:
    LocalFree(args);
    return result;
}

using System.Buffers.Binary;
using System.Text.Json;
using EM.Core;

namespace EM.Windows;

internal enum AdministrativeApp { TaskManager = 1, WindowsFeatures = 2 }
internal enum AdministrativeAction { Inspect = 1, Start = 2, Close = 3 }

internal sealed record AdminRequest(AdministrativeApp App, AdministrativeAction Action);
internal sealed record AdminReply(bool Ready = false, ApplicationObservation? Observation = null,
    DispatchResult? Dispatch = null, string? Error = null);

internal static class AdministrativeTargets
{
    internal static IEnumerable<ApplicationDefinition> Discover() =>
        Enum.GetValues<AdministrativeApp>().Select(Resolve).OfType<ApplicationDefinition>();

    internal static ApplicationDefinition? Resolve(AdministrativeApp id)
    {
        var entry = id switch
        {
            AdministrativeApp.TaskManager => (Name: "Task Manager", File: "Taskmgr.exe", RequiresAdmin: false),
            AdministrativeApp.WindowsFeatures => (Name: "Windows Features", File: "OptionalFeatures.exe", RequiresAdmin: true),
            _ => default
        };
        if (entry.File is null || !Environment.Is64BitProcess)
            return null;
        var path = Path.Combine(Environment.SystemDirectory, entry.File);
        return File.Exists(path) ? ApplicationDefinition.Win32(entry.Name, path, "Windows") with
            { RequiresElevation = entry.RequiresAdmin } : null;
    }

    internal static AdministrativeApp? Match(ApplicationDefinition app)
    {
        if (app.Aumid is not null || app.Executable is null)
            return null;
        foreach (var id in Enum.GetValues<AdministrativeApp>())
            if (Resolve(id) is { } supported && ApplicationIdentity.Same(supported.Executable, app.Executable) &&
                ApplicationIdentity.Same(supported.Id, app.Id))
                return id;
        return null;
    }
}

internal static class AdminFrames
{
    private const int MaxFrame = 48 * 1024;

    internal static async Task WriteAsync<T>(Stream stream, T value, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value);
        if (payload.Length > MaxFrame)
            throw new InvalidDataException("Administrator session message is too large.");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<T> ReadAsync<T>(Stream stream, CancellationToken ct)
    {
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size <= 0 || size > MaxFrame)
            throw new InvalidDataException("Administrator session message size is invalid.");
        var payload = new byte[size];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        try
        {
            return JsonSerializer.Deserialize<T>(payload) ?? throw new InvalidDataException("Administrator message is empty.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Administrator message is invalid.", ex);
        }
    }
}

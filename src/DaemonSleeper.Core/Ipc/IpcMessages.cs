using System.Buffers;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using DaemonSleeper.Core.Serialization;

namespace DaemonSleeper.Core.Ipc;

public static class IpcConstants
{
    // Corresponds to Win32 named pipe path: \\.\pipe\DaemonSleeper.Ipc
    public const string PipeName = "DaemonSleeper.Ipc";
    public const int MaxRequestLineBytes = 4096;
    public const int MaxResponseLineBytes = 65536;
    public const int MaxConcurrentServerInstances = 4;
    public static readonly TimeSpan ServerIoTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ClientConnectTimeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan ClientDefaultIoTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ClientExtendedReadTimeout = TimeSpan.FromSeconds(30);
}

[JsonConverter(typeof(JsonStringEnumConverter<IpcCommand>))]
public enum IpcCommand
{
    Unknown = 0,
    GetStatus = 1,
    SetProfileEnabled = 2,
    WakeProfile = 3,
    SleepProfile = 4,
    RestoreAll = 5,
    ReportWindowTriggers = 6
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record IpcRequest
{
    public IpcCommand Command { get; init; }
    public string? ProfileId { get; init; }
    public bool? Enabled { get; init; }
    public IReadOnlyList<string>? ActiveWindowExes { get; init; }
}

public sealed record IpcResponse
{
    public bool Ok { get; init; }
    public string? Error { get; init; }
    public ServiceStatusSnapshot? Status { get; init; }
    public RestoreAllResult? RestoreResult { get; init; }
}

public sealed record ServiceStatusSnapshot
{
    private readonly IReadOnlyList<string> _windowTriggerExes = [];

    public bool DryRun { get; init; }
    public DateTimeOffset ServerTimestampUtc { get; init; }
    public ulong TotalRamSavedBytes { get; init; }
    public IReadOnlyList<ProfileStatusDto> Profiles { get; init; } = [];
    public IReadOnlyList<string> WindowTriggerExes
    {
        get => _windowTriggerExes;
        init => _windowTriggerExes = value ?? [];
    }
}

public sealed record ProfileStatusDto
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public bool DefaultEnabled { get; init; } = true;
    public bool Enabled { get; init; }
    public bool IsInstalled { get; init; }
    public string? UiWarning { get; init; }
    public required string State { get; init; }
    public int ActiveTriggerCount { get; init; }
    public int CooldownRemainingSeconds { get; init; }
    public ulong RamSavedBytes { get; init; }
}

public sealed record RestoreAllResult
{
    public int RestoredServices { get; init; }
    public int SkippedServices { get; init; }
    public int FailedServices { get; init; }
    public string? Summary { get; init; }
}

public static class IpcRequestValidator
{
    private const int MaxProfileIdLength = 128;
    private const int MaxWindowTriggerExes = 64;
    private const int MaxExecutableNameLength = 260;

    public static bool TryValidate(IpcRequest? request, out string? error)
    {
        if (request is null)
        {
            error = "Request payload was empty.";
            return false;
        }

        if (!Enum.IsDefined(request.Command) || request.Command == IpcCommand.Unknown)
        {
            error = "Unsupported IPC command.";
            return false;
        }

        switch (request.Command)
        {
            case IpcCommand.GetStatus:
            case IpcCommand.RestoreAll:
                if (request.ProfileId is not null || request.Enabled.HasValue || request.ActiveWindowExes is not null)
                {
                    error = $"Command '{request.Command}' does not accept profile parameters.";
                    return false;
                }

                error = null;
                return true;

            case IpcCommand.SetProfileEnabled:
                if (!IsValidProfileId(request.ProfileId))
                {
                    error = "Invalid or missing profileId.";
                    return false;
                }

                if (!request.Enabled.HasValue)
                {
                    error = "SetProfileEnabled requires an 'enabled' boolean.";
                    return false;
                }

                if (request.ActiveWindowExes is not null)
                {
                    error = "SetProfileEnabled does not accept 'activeWindowExes'.";
                    return false;
                }

                error = null;
                return true;

            case IpcCommand.WakeProfile:
            case IpcCommand.SleepProfile:
                if (!IsValidProfileId(request.ProfileId))
                {
                    error = "Invalid or missing profileId.";
                    return false;
                }

                if (request.Enabled.HasValue || request.ActiveWindowExes is not null)
                {
                    error = $"Command '{request.Command}' does not accept 'enabled' or 'activeWindowExes'.";
                    return false;
                }

                error = null;
                return true;

            case IpcCommand.ReportWindowTriggers:
                if (request.ProfileId is not null || request.Enabled.HasValue)
                {
                    error = "ReportWindowTriggers does not accept profileId or enabled.";
                    return false;
                }

                if (request.ActiveWindowExes is null)
                {
                    error = "ReportWindowTriggers requires 'activeWindowExes'.";
                    return false;
                }

                if (request.ActiveWindowExes.Count > MaxWindowTriggerExes)
                {
                    error = $"ReportWindowTriggers accepts at most {MaxWindowTriggerExes} executable names.";
                    return false;
                }

                foreach (string exe in request.ActiveWindowExes)
                {
                    if (!IsValidExecutableName(exe))
                    {
                        error = "Invalid executable name in 'activeWindowExes'.";
                        return false;
                    }
                }

                error = null;
                return true;

            default:
                error = "Unsupported IPC command.";
                return false;
        }
    }

    public static bool IsValidExecutableName(string? executableName)
    {
        if (string.IsNullOrWhiteSpace(executableName) || executableName.Length > MaxExecutableNameLength)
        {
            return false;
        }

        if (executableName.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (char c in executableName)
        {
            if (c is '\\' or '/' or '\0' || char.IsControl(c))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsValidProfileId(string? profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId) || profileId.Length > MaxProfileIdLength)
        {
            return false;
        }

        if (profileId.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (char c in profileId)
        {
            bool allowed =
                (c >= 'a' && c <= 'z') ||
                (c >= 'A' && c <= 'Z') ||
                (c >= '0' && c <= '9') ||
                c is '-' or '_' or '.';
            if (!allowed)
            {
                return false;
            }
        }

        return true;
    }
}

public enum IpcLineReadStatus
{
    Ok,
    EndOfStream,
    IncompleteLine,
    Oversized
}

public readonly record struct IpcLineReadResult(IpcLineReadStatus Status, byte[]? LineBytes);

public static class IpcFraming
{
    public static async Task<IpcLineReadResult> ReadLineUtf8Async(
        Stream stream,
        int maxLineBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLineBytes, 2);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(maxLineBytes);
        try
        {
            int totalRead = 0;

            while (totalRead < maxLineBytes)
            {
                int bytesRead = await stream
                    .ReadAsync(buffer.AsMemory(totalRead, maxLineBytes - totalRead), cancellationToken)
                    .ConfigureAwait(false);

                if (bytesRead == 0)
                {
                    return totalRead == 0
                        ? new IpcLineReadResult(IpcLineReadStatus.EndOfStream, null)
                        : new IpcLineReadResult(IpcLineReadStatus.IncompleteLine, null);
                }

                int newlineOffset = buffer.AsSpan(totalRead, bytesRead).IndexOf((byte)'\n');
                if (newlineOffset >= 0)
                {
                    int lineLength = totalRead + newlineOffset;
                    if (lineLength > 0 && buffer[lineLength - 1] == (byte)'\r')
                    {
                        lineLength--;
                    }

                    byte[] result = lineLength == 0 ? [] : buffer.AsSpan(0, lineLength).ToArray();
                    return new IpcLineReadResult(IpcLineReadStatus.Ok, result);
                }

                totalRead += bytesRead;
            }

            // Read maxLineBytes without encountering '\n': line including '\n' strictly exceeds maxLineBytes.
            return new IpcLineReadResult(IpcLineReadStatus.Oversized, null);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static async Task<(IpcLineReadStatus Status, T? Value)> ReadLineUtf8AndDeserializeAsync<T>(
        Stream stream,
        int maxLineBytes,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLineBytes, 2);
        ArgumentNullException.ThrowIfNull(typeInfo);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(maxLineBytes);
        try
        {
            int totalRead = 0;

            while (totalRead < maxLineBytes)
            {
                int bytesRead = await stream
                    .ReadAsync(buffer.AsMemory(totalRead, maxLineBytes - totalRead), cancellationToken)
                    .ConfigureAwait(false);

                if (bytesRead == 0)
                {
                    return totalRead == 0
                        ? (IpcLineReadStatus.EndOfStream, default)
                        : (IpcLineReadStatus.IncompleteLine, default);
                }

                int newlineOffset = buffer.AsSpan(totalRead, bytesRead).IndexOf((byte)'\n');
                if (newlineOffset >= 0)
                {
                    int lineLength = totalRead + newlineOffset;
                    if (lineLength > 0 && buffer[lineLength - 1] == (byte)'\r')
                    {
                        lineLength--;
                    }

                    if (lineLength == 0)
                    {
                        return (IpcLineReadStatus.Ok, default);
                    }

                    T? decoded = DaemonJsonContext.DeserializeUtf8(buffer.AsSpan(0, lineLength), typeInfo);
                    return (IpcLineReadStatus.Ok, decoded);
                }

                totalRead += bytesRead;
            }

            return (IpcLineReadStatus.Oversized, default);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static async Task WriteLineUtf8Async(
        Stream stream,
        ReadOnlyMemory<byte> jsonPayload,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        int framedLength = jsonPayload.Length + 1;
        byte[] framed = ArrayPool<byte>.Shared.Rent(framedLength);
        try
        {
            jsonPayload.Span.CopyTo(framed);
            framed[jsonPayload.Length] = (byte)'\n';

            await stream.WriteAsync(framed.AsMemory(0, framedLength), cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(framed);
        }
    }
}

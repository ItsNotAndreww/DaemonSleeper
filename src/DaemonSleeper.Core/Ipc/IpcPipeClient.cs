using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using DaemonSleeper.Core.Serialization;

namespace DaemonSleeper.Core.Ipc;

public readonly record struct IpcClientResult(
    bool ServiceOnline,
    IpcResponse? Response,
    string? TransportError);

public sealed class IpcPipeClient
{
    private static readonly IpcRequest GetStatusRequest = new() { Command = IpcCommand.GetStatus };
    private static readonly ReadOnlyMemory<byte> GetStatusPayloadUtf8 = """{"command":"GetStatus"}"""u8.ToArray();

    private readonly string _pipeName;
    private readonly TimeSpan _connectTimeout;
    private readonly TimeSpan _defaultIoTimeout;
    private readonly TimeSpan _extendedReadTimeout;

    public IpcPipeClient(
        string pipeName = IpcConstants.PipeName,
        TimeSpan? connectTimeout = null,
        TimeSpan? defaultIoTimeout = null,
        TimeSpan? extendedReadTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        _pipeName = pipeName;
        _connectTimeout = connectTimeout ?? IpcConstants.ClientConnectTimeout;
        _defaultIoTimeout = defaultIoTimeout ?? IpcConstants.ClientDefaultIoTimeout;
        _extendedReadTimeout = extendedReadTimeout ?? IpcConstants.ClientExtendedReadTimeout;
    }

    public Task<IpcClientResult> GetStatusAsync(CancellationToken cancellationToken = default) =>
        SendAsync(GetStatusRequest, readTimeoutOverride: null, cancellationToken);

    public Task<IpcClientResult> SetProfileEnabledAsync(
        string profileId,
        bool enabled,
        CancellationToken cancellationToken = default) =>
        SendAsync(
            new IpcRequest { Command = IpcCommand.SetProfileEnabled, ProfileId = profileId, Enabled = enabled },
            readTimeoutOverride: _extendedReadTimeout,
            cancellationToken);

    public Task<IpcClientResult> WakeProfileAsync(
        string profileId,
        CancellationToken cancellationToken = default) =>
        SendAsync(
            new IpcRequest { Command = IpcCommand.WakeProfile, ProfileId = profileId },
            readTimeoutOverride: _extendedReadTimeout,
            cancellationToken);

    public Task<IpcClientResult> SleepProfileAsync(
        string profileId,
        CancellationToken cancellationToken = default) =>
        SendAsync(
            new IpcRequest { Command = IpcCommand.SleepProfile, ProfileId = profileId },
            readTimeoutOverride: _extendedReadTimeout,
            cancellationToken);

    public Task<IpcClientResult> RestoreAllAsync(CancellationToken cancellationToken = default) =>
        SendAsync(
            new IpcRequest { Command = IpcCommand.RestoreAll },
            readTimeoutOverride: _extendedReadTimeout,
            cancellationToken);

    public Task<IpcClientResult> ReportWindowTriggersAsync(
        IReadOnlyList<string> activeWindowExes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(activeWindowExes);
        return SendAsync(
            new IpcRequest
            {
                Command = IpcCommand.ReportWindowTriggers,
                ActiveWindowExes = activeWindowExes
            },
            readTimeoutOverride: null,
            cancellationToken);
    }

    public async Task<IpcClientResult> SendAsync(
        IpcRequest request,
        TimeSpan? readTimeoutOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            await using var pipe = new NamedPipeClientStream(
                serverName: ".",
                pipeName: _pipeName,
                direction: PipeDirection.InOut,
                options: PipeOptions.Asynchronous,
                impersonationLevel: TokenImpersonationLevel.Anonymous);

            using CancellationTokenSource ioCts = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : new CancellationTokenSource();

            ioCts.CancelAfter(_connectTimeout);
            await pipe.ConnectAsync(ioCts.Token).ConfigureAwait(false);

            ReadOnlyMemory<byte> payload = ReferenceEquals(request, GetStatusRequest)
                ? GetStatusPayloadUtf8
                : JsonSerializer.SerializeToUtf8Bytes(request, DaemonJsonContext.Compact.IpcRequest);

            ioCts.CancelAfter(_defaultIoTimeout);
            await IpcFraming.WriteLineUtf8Async(pipe, payload, ioCts.Token).ConfigureAwait(false);

            ioCts.CancelAfter(readTimeoutOverride ?? _defaultIoTimeout);
            (IpcLineReadStatus readStatus, IpcResponse? response) = await IpcFraming
                .ReadLineUtf8AndDeserializeAsync(
                    pipe,
                    IpcConstants.MaxResponseLineBytes,
                    DaemonJsonContext.Compact.IpcResponse,
                    ioCts.Token)
                .ConfigureAwait(false);

            if (readStatus != IpcLineReadStatus.Ok)
            {
                return new IpcClientResult(
                    ServiceOnline: false,
                    Response: null,
                    TransportError: $"Service closed connection ({readStatus}).");
            }

            if (response is null)
            {
                return new IpcClientResult(
                    ServiceOnline: false,
                    Response: null,
                    TransportError: "Received empty response from service.");
            }

            return new IpcClientResult(ServiceOnline: true, Response: response, TransportError: null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new IpcClientResult(ServiceOnline: false, Response: null, TransportError: "Request cancelled.");
        }
        catch (OperationCanceledException)
        {
            return new IpcClientResult(ServiceOnline: false, Response: null, TransportError: "Service offline or timed out.");
        }
        catch (TimeoutException)
        {
            return new IpcClientResult(ServiceOnline: false, Response: null, TransportError: "Service offline or timed out.");
        }
        catch (UnauthorizedAccessException)
        {
            return new IpcClientResult(ServiceOnline: false, Response: null, TransportError: "Access denied connecting to service.");
        }
        catch (IOException)
        {
            return new IpcClientResult(ServiceOnline: false, Response: null, TransportError: "Service offline.");
        }
        catch (JsonException)
        {
            return new IpcClientResult(ServiceOnline: false, Response: null, TransportError: "Invalid response from service.");
        }
    }
}

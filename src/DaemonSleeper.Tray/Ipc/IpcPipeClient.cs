using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using DaemonSleeper.Core.Ipc;
using DaemonSleeper.Core.Serialization;

namespace DaemonSleeper.Tray.Ipc;

public readonly record struct IpcClientResult(
    bool ServiceOnline,
    IpcResponse? Response,
    string? TransportError);

public sealed class IpcPipeClient
{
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
        SendAsync(new IpcRequest { Command = IpcCommand.GetStatus }, readTimeoutOverride: null, cancellationToken);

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

            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connectCts.CancelAfter(_connectTimeout);
                await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);
            }

            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(request, DaemonJsonContext.Compact.IpcRequest);
            using (var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                writeCts.CancelAfter(_defaultIoTimeout);
                await IpcFraming.WriteLineUtf8Async(pipe, payload, writeCts.Token).ConfigureAwait(false);
            }

            IpcLineReadResult readResult;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                readCts.CancelAfter(readTimeoutOverride ?? _defaultIoTimeout);
                readResult = await IpcFraming
                    .ReadLineUtf8Async(pipe, IpcConstants.MaxResponseLineBytes, readCts.Token)
                    .ConfigureAwait(false);
            }

            if (readResult.Status != IpcLineReadStatus.Ok || readResult.LineBytes is null)
            {
                return new IpcClientResult(
                    ServiceOnline: false,
                    Response: null,
                    TransportError: $"Service closed connection ({readResult.Status}).");
            }

            IpcResponse? response = DaemonJsonContext.DeserializeUtf8(
                readResult.LineBytes,
                DaemonJsonContext.Compact.IpcResponse);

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

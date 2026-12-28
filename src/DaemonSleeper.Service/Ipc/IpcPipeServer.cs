using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using DaemonSleeper.Core.Ipc;
using DaemonSleeper.Core.Serialization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DaemonSleeper.Service.Ipc;

public sealed class IpcPipeServer : BackgroundService
{
    private readonly ISleeperController _controller;
    private readonly ILogger<IpcPipeServer> _logger;
    private readonly string _pipeName;
    private readonly Func<PipeSecurity> _pipeSecurityFactory;
    private readonly int _maxConcurrentInstances;
    private readonly TimeSpan _ioTimeout;
    private readonly int _maxRequestLineBytes;
    private readonly TaskCompletionSource _listeningReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IpcPipeServer(
        ISleeperController controller,
        ILogger<IpcPipeServer> logger)
        : this(
            controller,
            logger,
            IpcConstants.PipeName,
            CreateProductionPipeSecurity,
            IpcConstants.MaxConcurrentServerInstances,
            IpcConstants.ServerIoTimeout,
            IpcConstants.MaxRequestLineBytes)
    {
    }

    internal IpcPipeServer(
        ISleeperController controller,
        ILogger<IpcPipeServer> logger,
        string pipeName,
        Func<PipeSecurity> pipeSecurityFactory,
        int maxConcurrentInstances = IpcConstants.MaxConcurrentServerInstances,
        TimeSpan? ioTimeout = null,
        int maxRequestLineBytes = IpcConstants.MaxRequestLineBytes)
    {
        ArgumentNullException.ThrowIfNull(controller);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentNullException.ThrowIfNull(pipeSecurityFactory);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrentInstances, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxConcurrentInstances, 127);

        _controller = controller;
        _logger = logger;
        _pipeName = pipeName;
        _pipeSecurityFactory = pipeSecurityFactory;
        _maxConcurrentInstances = maxConcurrentInstances;
        _ioTimeout = ioTimeout ?? IpcConstants.ServerIoTimeout;
        _maxRequestLineBytes = maxRequestLineBytes;
    }

    internal Task WaitUntilListeningAsync(CancellationToken cancellationToken = default) =>
        _listeningReady.Task.WaitAsync(cancellationToken);

    internal static PipeSecurity CreateProductionPipeSecurity()
    {
        var security = new PipeSecurity();
        // Explicitly deny remote SMB/network clients because .NET NamedPipeServerStreamAcl.Create
        // does not pass PIPE_REJECT_REMOTE_CLIENTS to CreateNamedPipeW.
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        // InteractiveSid (S-1-5-4) covers local console and RDP desktop users (standard-user Tray)
        // without granting access to remote network or non-interactive accounts, and ReadWrite
        // deliberately omits CreateNewInstance so non-admins cannot create additional pipe instances.
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));
        return security;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Starting IPC Named Pipe server on \\\\.\\pipe\\{PipeName} (MaxInstances={MaxInstances}, MaxRequestBytes={MaxBytes}).",
            _pipeName,
            _maxConcurrentInstances,
            _maxRequestLineBytes);

        stoppingToken.ThrowIfCancellationRequested();

        NamedPipeServerStream firstPipe;
        try
        {
            // Enforce FILE_FLAG_FIRST_PIPE_INSTANCE on the initial handle so we fail loudly
            // instead of silently attaching to a pre-created/squatted pipe with attacker ACLs.
            firstPipe = CreateServerPipe(firstInstance: true);
        }
        catch (Exception ex)
        {
            _logger.LogCritical(
                ex,
                "Failed to claim first instance of named pipe \\\\.\\pipe\\{PipeName} (possible pipe squatting or permission failure).",
                _pipeName);
            _listeningReady.TrySetException(ex);
            throw;
        }

        _listeningReady.TrySetResult();

        Task[] slots = new Task[_maxConcurrentInstances];
        slots[0] = RunListenerSlotAsync(0, firstPipe, stoppingToken);
        for (int i = 1; i < _maxConcurrentInstances; i++)
        {
            int slotId = i;
            slots[i] = RunListenerSlotAsync(slotId, initialPipe: null, stoppingToken);
        }

        try
        {
            await Task.WhenAll(slots).ConfigureAwait(false);
        }
        finally
        {
            _listeningReady.TrySetCanceled(stoppingToken);
            _logger.LogInformation("IPC Named Pipe server stopped cleanly.");
        }
    }

    private NamedPipeServerStream CreateServerPipe(bool firstInstance)
    {
        // CRITICAL: Do NOT set PipeOptions.CurrentUserOnly; it breaks LocalSystem/elevated <-> standard user Tray IPC.
        PipeOptions options = PipeOptions.Asynchronous;
        if (firstInstance)
        {
            options |= PipeOptions.FirstPipeInstance;
        }

        // Allow 2x slots so each slot can create its replacement handle BEFORE disposing its finished handle,
        // preventing kernel pipe handle count from ever dropping to 0 mid-lifetime.
        int pipeInstanceLimit = Math.Min(254, _maxConcurrentInstances * 2);
        return NamedPipeServerStreamAcl.Create(
            pipeName: _pipeName,
            direction: PipeDirection.InOut,
            maxNumberOfServerInstances: pipeInstanceLimit,
            transmissionMode: PipeTransmissionMode.Byte,
            options: options,
            inBufferSize: _maxRequestLineBytes,
            outBufferSize: 16384,
            pipeSecurity: _pipeSecurityFactory());
    }

    private async Task RunListenerSlotAsync(
        int slotId,
        NamedPipeServerStream? initialPipe,
        CancellationToken stoppingToken)
    {
        NamedPipeServerStream? pipe = initialPipe;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    pipe ??= CreateServerPipe(firstInstance: false);

                    await pipe.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                    await HandleConnectionAsync(pipe, stoppingToken).ConfigureAwait(false);

                    NamedPipeServerStream? nextPipe = null;
                    if (!stoppingToken.IsCancellationRequested)
                    {
                        try
                        {
                            nextPipe = CreateServerPipe(firstInstance: false);
                        }
                        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                        {
                            _logger.LogWarning(
                                ex,
                                "IPC pipe listener slot {Slot} failed to pre-create replacement pipe instance.",
                                slotId);
                        }
                    }

                    NamedPipeServerStream finishedPipe = pipe;
                    pipe = nextPipe;
                    await finishedPipe.DisposeAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "IPC pipe listener slot {Slot} encountered an error.", slotId);
                    if (pipe is not null)
                    {
                        NamedPipeServerStream brokenPipe = pipe;
                        pipe = null;
                        if (!stoppingToken.IsCancellationRequested)
                        {
                            try
                            {
                                pipe = CreateServerPipe(firstInstance: false);
                            }
                            catch
                            {
                                // Retry after backoff below.
                            }
                        }

                        await brokenPipe.DisposeAsync().ConfigureAwait(false);
                    }

                    try
                    {
                        await Task.Delay(250, stoppingToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            if (pipe is not null)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream pipe, CancellationToken stoppingToken)
    {
        IpcLineReadResult readResult;
        using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
        {
            readCts.CancelAfter(_ioTimeout);
            try
            {
                readResult = await IpcFraming
                    .ReadLineUtf8Async(pipe, _maxRequestLineBytes, readCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning("IPC client timed out while sending request.");
                return;
            }
            catch (IOException)
            {
                return;
            }
        }

        if (readResult.Status is IpcLineReadStatus.EndOfStream or IpcLineReadStatus.IncompleteLine)
        {
            return;
        }

        if (readResult.Status == IpcLineReadStatus.Oversized)
        {
            _logger.LogWarning(
                "Rejected oversized IPC request exceeding {MaxBytes} bytes; disconnecting client.",
                _maxRequestLineBytes);
            await TryWriteResponseAsync(
                pipe,
                new IpcResponse
                {
                    Ok = false,
                    Error = $"Request exceeds maximum size of {_maxRequestLineBytes} bytes."
                },
                stoppingToken,
                overrideTimeout: TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            return;
        }

        IpcResponse response = await ProcessPayloadAsync(readResult.LineBytes!, stoppingToken).ConfigureAwait(false);
        await TryWriteResponseAsync(pipe, response, stoppingToken).ConfigureAwait(false);
    }

    private async Task<IpcResponse> ProcessPayloadAsync(byte[] lineBytes, CancellationToken stoppingToken)
    {
        IpcRequest? request;
        try
        {
            request = DaemonJsonContext.DeserializeUtf8(lineBytes, DaemonJsonContext.Compact.IpcRequest);
        }
        catch (JsonException)
        {
            return new IpcResponse { Ok = false, Error = "Invalid IPC request JSON." };
        }

        if (!IpcRequestValidator.TryValidate(request, out string? validationError))
        {
            return new IpcResponse { Ok = false, Error = validationError };
        }

        try
        {
            return request!.Command switch
            {
                IpcCommand.GetStatus => new IpcResponse
                {
                    Ok = true,
                    Status = _controller.GetStatusSnapshot()
                },
                IpcCommand.SetProfileEnabled => await _controller
                    .SetProfileEnabledAsync(request.ProfileId!, request.Enabled!.Value, stoppingToken)
                    .ConfigureAwait(false),
                IpcCommand.WakeProfile => await _controller
                    .ManualWakeAsync(request.ProfileId!, stoppingToken)
                    .ConfigureAwait(false),
                IpcCommand.SleepProfile => await _controller
                    .ManualSleepAsync(request.ProfileId!, stoppingToken)
                    .ConfigureAwait(false),
                IpcCommand.RestoreAll => await _controller
                    .RestoreAllInPlaceAsync(stoppingToken)
                    .ConfigureAwait(false),
                IpcCommand.ReportWindowTriggers => _controller.ReportWindowTriggers(request.ActiveWindowExes!),
                _ => new IpcResponse { Ok = false, Error = "Unsupported IPC command." }
            };
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error executing IPC command '{Command}'.", request!.Command);
            return new IpcResponse { Ok = false, Error = "Internal service error." };
        }
    }

    private async Task TryWriteResponseAsync(
        NamedPipeServerStream pipe,
        IpcResponse response,
        CancellationToken stoppingToken,
        TimeSpan? overrideTimeout = null)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(response, DaemonJsonContext.Compact.IpcResponse);

        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        writeCts.CancelAfter(overrideTimeout ?? _ioTimeout);
        try
        {
            await IpcFraming.WriteLineUtf8Async(pipe, payload, writeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogWarning("IPC client timed out while receiving response.");
        }
        catch (IOException)
        {
            // Client disconnected before reading the response.
        }
    }
}

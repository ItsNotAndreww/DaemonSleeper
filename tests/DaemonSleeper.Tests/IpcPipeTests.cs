using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using DaemonSleeper.Core.Ipc;
using DaemonSleeper.Core.Serialization;
using DaemonSleeper.Core.State;
using DaemonSleeper.Service.Ipc;
using Microsoft.Extensions.Logging.Abstractions;

namespace DaemonSleeper.Tests;

public sealed class IpcPipeTests : IDisposable
{
    private readonly string _tempDir;

    public IpcPipeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DaemonSleeperIpcTests_" + Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void IpcDtos_RoundTripCompactSingleLineJson_ThroughDaemonJsonContext()
    {
        IpcRequest[] requests =
        [
            new() { Command = IpcCommand.GetStatus },
            new() { Command = IpcCommand.SetProfileEnabled, ProfileId = "adobe-cc", Enabled = false },
            new() { Command = IpcCommand.WakeProfile, ProfileId = "adobe-cc" },
            new() { Command = IpcCommand.SleepProfile, ProfileId = "adobe-cc" },
            new() { Command = IpcCommand.RestoreAll }
        ];

        foreach (IpcRequest original in requests)
        {
            byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(original, DaemonJsonContext.Compact.IpcRequest);
            string json = Encoding.UTF8.GetString(utf8);

            Assert.DoesNotContain('\n', json);
            Assert.DoesNotContain('\r', json);

            IpcRequest? decoded = DaemonJsonContext.DeserializeUtf8(utf8, DaemonJsonContext.Compact.IpcRequest);
            Assert.Equal(original, decoded);
            Assert.True(IpcRequestValidator.TryValidate(decoded, out string? error), error);
        }

        // ReportWindowTriggers round-trips both populated and empty activeWindowExes lists.
        foreach (string[] exes in new[] { new[] { "Overwolf.exe", "OverwolfBrowser.exe" }, Array.Empty<string>() })
        {
            var req = new IpcRequest { Command = IpcCommand.ReportWindowTriggers, ActiveWindowExes = exes };
            byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(req, DaemonJsonContext.Compact.IpcRequest);
            string json = Encoding.UTF8.GetString(utf8);

            Assert.DoesNotContain('\n', json);
            Assert.DoesNotContain('\r', json);
            Assert.Contains("\"activeWindowExes\"", json, StringComparison.Ordinal);

            IpcRequest? decoded = DaemonJsonContext.DeserializeUtf8(utf8, DaemonJsonContext.Compact.IpcRequest);
            Assert.NotNull(decoded);
            Assert.Equal(IpcCommand.ReportWindowTriggers, decoded.Command);
            Assert.NotNull(decoded.ActiveWindowExes);
            Assert.Equal(exes, decoded.ActiveWindowExes);
            Assert.True(IpcRequestValidator.TryValidate(decoded, out string? error), error);
        }

        IpcResponse originalResponse = new()
        {
            Ok = true,
            Status = new ServiceStatusSnapshot
            {
                DryRun = true,
                ServerTimestampUtc = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero),
                TotalRamSavedBytes = 128UL * 1024 * 1024,
                Profiles =
                [
                    new ProfileStatusDto
                    {
                        Id = "adobe-cc",
                        DisplayName = "Adobe Creative Cloud",
                        DefaultEnabled = true,
                        Enabled = true,
                        IsInstalled = true,
                        UiWarning = "Pauses Adobe background sync until reopened.",
                        State = "Sleeping",
                        ActiveTriggerCount = 0,
                        CooldownRemainingSeconds = 0,
                        RamSavedBytes = 128UL * 1024 * 1024
                    }
                ],
                WindowTriggerExes = ["Overwolf.exe", "OverwolfBrowser.exe"]
            },
            RestoreResult = new RestoreAllResult
            {
                RestoredServices = 2,
                SkippedServices = 1,
                FailedServices = 0,
                Summary = "Restored 2 service(s), skipped 1, failed 0."
            }
        };

        byte[] respUtf8 = JsonSerializer.SerializeToUtf8Bytes(originalResponse, DaemonJsonContext.Compact.IpcResponse);
        string respJson = Encoding.UTF8.GetString(respUtf8);
        Assert.DoesNotContain('\n', respJson);
        Assert.DoesNotContain('\r', respJson);

        IpcResponse? decodedResponse = DaemonJsonContext.DeserializeUtf8(respUtf8, DaemonJsonContext.Compact.IpcResponse);
        Assert.NotNull(decodedResponse);
        Assert.True(decodedResponse.Ok);
        Assert.NotNull(decodedResponse.Status);
        Assert.Single(decodedResponse.Status.Profiles);
        Assert.Equal(128UL * 1024 * 1024, decodedResponse.Status.TotalRamSavedBytes);
        Assert.Equal("adobe-cc", decodedResponse.Status.Profiles[0].Id);
        Assert.Equal(128UL * 1024 * 1024, decodedResponse.Status.Profiles[0].RamSavedBytes);
        Assert.True(decodedResponse.Status.Profiles[0].DefaultEnabled);
        Assert.True(decodedResponse.Status.Profiles[0].IsInstalled);
        Assert.Equal("Pauses Adobe background sync until reopened.", decodedResponse.Status.Profiles[0].UiWarning);
        Assert.Equal(["Overwolf.exe", "OverwolfBrowser.exe"], decodedResponse.Status.WindowTriggerExes);
        Assert.Equal(2, decodedResponse.RestoreResult?.RestoredServices);

        // Backwards compatibility: ServiceStatusSnapshot omitting windowTriggerExes deserializes to empty non-null list.
        const string legacyStatusJson = """{"ok":true,"status":{"dryRun":false,"serverTimestampUtc":"2026-12-24T12:00:00+00:00","totalRamSavedBytes":0,"profiles":[]}}""";
        IpcResponse? legacyDecoded = DaemonJsonContext.DeserializeUtf8(
            Encoding.UTF8.GetBytes(legacyStatusJson),
            DaemonJsonContext.Compact.IpcResponse);
        Assert.NotNull(legacyDecoded?.Status);
        Assert.NotNull(legacyDecoded.Status.WindowTriggerExes);
        Assert.Empty(legacyDecoded.Status.WindowTriggerExes);
    }

    [Theory]
    [InlineData("""{"command":"KillPid"}""")]
    [InlineData("""{"command":"WakeProfile","profileId":"adobe-cc","pid":1234}""")]
    [InlineData("""{"command":"SleepProfile","profileId":"adobe-cc","serviceName":"vgc"}""")]
    [InlineData("""{"command":"GetStatus","path":"C:\\Windows\\System32\\cmd.exe"}""")]
    public void IpcRequest_Deserialization_RejectsUnknownCommandsAndUnmappedFields(string rawJson)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(rawJson);
        Assert.Throws<JsonException>(() =>
            DaemonJsonContext.DeserializeUtf8(utf8, DaemonJsonContext.Compact.IpcRequest));
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"command":0}""")]
    [InlineData("""{"command":999}""")]
    [InlineData("""{"command":"GetStatus","profileId":"adobe-cc"}""")]
    [InlineData("""{"command":"RestoreAll","enabled":false}""")]
    [InlineData("""{"command":"SetProfileEnabled","profileId":"adobe-cc"}""")]
    [InlineData("""{"command":"SetProfileEnabled","enabled":false}""")]
    [InlineData("""{"command":"WakeProfile","profileId":"../adobe-cc"}""")]
    [InlineData("""{"command":"SleepProfile","profileId":"adobe\\cc"}""")]
    [InlineData("""{"command":"WakeProfile","profileId":"adobe-cc","enabled":true}""")]
    [InlineData("""{"command":"GetStatus","activeWindowExes":["Overwolf.exe"]}""")]
    [InlineData("""{"command":"RestoreAll","activeWindowExes":[]}""")]
    [InlineData("""{"command":"SetProfileEnabled","profileId":"adobe-cc","enabled":false,"activeWindowExes":[]}""")]
    [InlineData("""{"command":"WakeProfile","profileId":"adobe-cc","activeWindowExes":[]}""")]
    [InlineData("""{"command":"ReportWindowTriggers"}""")]
    [InlineData("""{"command":"ReportWindowTriggers","profileId":"curseforge-overwolf","activeWindowExes":[]}""")]
    [InlineData("""{"command":"ReportWindowTriggers","enabled":true,"activeWindowExes":[]}""")]
    [InlineData("""{"command":"ReportWindowTriggers","activeWindowExes":[null]}""")]
    [InlineData("""{"command":"ReportWindowTriggers","activeWindowExes":[" "]}""")]
    [InlineData("""{"command":"ReportWindowTriggers","activeWindowExes":["Overwolf\u0007.exe"]}""")]
    [InlineData("""{"command":"ReportWindowTriggers","activeWindowExes":["C:\\Overwolf.exe"]}""")]
    [InlineData("""{"command":"ReportWindowTriggers","activeWindowExes":["../Overwolf.exe"]}""")]
    public void IpcRequestValidator_RejectsInvalidOrUnsafePayloads(string rawJson)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(rawJson);
        IpcRequest? req = DaemonJsonContext.DeserializeUtf8(utf8, DaemonJsonContext.Compact.IpcRequest);
        Assert.False(IpcRequestValidator.TryValidate(req, out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void IpcRequestValidator_EnforcesWindowTriggerExeCountCap()
    {
        string[] sixtyFour = Enumerable.Range(1, 64).Select(i => $"App{i}.exe").ToArray();
        Assert.True(IpcRequestValidator.TryValidate(
            new IpcRequest { Command = IpcCommand.ReportWindowTriggers, ActiveWindowExes = sixtyFour },
            out string? okErr), okErr);

        string[] sixtyFive = Enumerable.Range(1, 65).Select(i => $"App{i}.exe").ToArray();
        Assert.False(IpcRequestValidator.TryValidate(
            new IpcRequest { Command = IpcCommand.ReportWindowTriggers, ActiveWindowExes = sixtyFive },
            out string? capErr));
        Assert.False(string.IsNullOrWhiteSpace(capErr));
    }

    [Fact]
    public void ProductionPipeSecurity_GrantsExactExpectedSidsAndBlocksNetworkAndPipeCreation()
    {
        PipeSecurity security = IpcPipeServer.CreateProductionPipeSecurity();
        AuthorizationRuleCollection rules = security.GetAccessRules(
            includeExplicit: true,
            includeInherited: false,
            targetType: typeof(SecurityIdentifier));

        var allRules = rules.Cast<PipeAccessRule>().ToList();
        Assert.Equal(4, allRules.Count);

        var networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        var localSystem = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var interactive = new SecurityIdentifier(WellKnownSidType.InteractiveSid, null);
        var authUsers = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);

        PipeAccessRule networkRule = Assert.Single(allRules, r => r.IdentityReference.Equals(networkSid));
        Assert.Equal(AccessControlType.Deny, networkRule.AccessControlType);
        Assert.Equal(PipeAccessRights.FullControl, networkRule.PipeAccessRights);

        PipeAccessRule sysRule = Assert.Single(allRules, r => r.IdentityReference.Equals(localSystem));
        Assert.Equal(AccessControlType.Allow, sysRule.AccessControlType);
        Assert.Equal(PipeAccessRights.FullControl, sysRule.PipeAccessRights);

        PipeAccessRule adminRule = Assert.Single(allRules, r => r.IdentityReference.Equals(admins));
        Assert.Equal(AccessControlType.Allow, adminRule.AccessControlType);
        Assert.Equal(PipeAccessRights.FullControl, adminRule.PipeAccessRights);

        PipeAccessRule interactiveRule = Assert.Single(allRules, r => r.IdentityReference.Equals(interactive));
        Assert.Equal(AccessControlType.Allow, interactiveRule.AccessControlType);
        Assert.True((interactiveRule.PipeAccessRights & PipeAccessRights.ReadWrite) == PipeAccessRights.ReadWrite);
        Assert.Equal(0, (int)(interactiveRule.PipeAccessRights & PipeAccessRights.CreateNewInstance));
        Assert.NotEqual(PipeAccessRights.FullControl, interactiveRule.PipeAccessRights);

        Assert.DoesNotContain(allRules, r => r.IdentityReference.Equals(authUsers));
    }

    [Fact]
    public async Task IpcPipeServer_RefusesToAttachToPreExistingSquattedPipe()
    {
        string pipeName = "DaemonSleeper.SquatTest." + Guid.NewGuid().ToString("N");
        await using var squatter = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 10,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

        var controller = new FakeSleeperController(new SettingsStore(Path.Combine(_tempDir, "settings.json")));
        using var server = new IpcPipeServer(
            controller,
            NullLogger<IpcPipeServer>.Instance,
            pipeName,
            CreateLoopbackPipeSecurity);

        // BackgroundService.StartAsync invokes ExecuteAsync synchronously up to the first await,
        // where CreateServerPipe(firstInstance: true) throws UnauthorizedAccessException immediately.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
        {
            await server.StartAsync(CancellationToken.None);
            await server.WaitUntilListeningAsync(CancellationToken.None);
        });
    }

    [Fact]
    public async Task IpcPipeClient_UsesAnonymousImpersonation_BlockingServerRunAsClient()
    {
        string pipeName = "DaemonSleeper.ImpersonateTest." + Guid.NewGuid().ToString("N");
        await using var maliciousServer = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

        Exception? impersonationFailure = null;
        string? impersonatedName = null;
        TokenImpersonationLevel? impersonatedLevel = null;
        Task serverTask = Task.Run(async () =>
        {
            await maliciousServer.WaitForConnectionAsync();
            _ = await IpcFraming.ReadLineUtf8Async(maliciousServer, IpcConstants.MaxRequestLineBytes, CancellationToken.None);
            try
            {
                maliciousServer.RunAsClient(() =>
                {
                    using WindowsIdentity id = WindowsIdentity.GetCurrent();
                    impersonatedName = id.Name;
                    impersonatedLevel = id.ImpersonationLevel;
                });
            }
            catch (Exception ex)
            {
                impersonationFailure = ex;
            }

            byte[] okPayload = JsonSerializer.SerializeToUtf8Bytes(
                new IpcResponse { Ok = true },
                DaemonJsonContext.Compact.IpcResponse);
            await IpcFraming.WriteLineUtf8Async(maliciousServer, okPayload, CancellationToken.None);
        });

        var client = new IpcPipeClient(pipeName);
        IpcClientResult result = await client.GetStatusAsync();
        await serverTask;

        Assert.True(result.ServiceOnline);
        Assert.True(
            impersonationFailure is not null || impersonatedLevel == TokenImpersonationLevel.Anonymous,
            $"Expected anonymous impersonation block, got Name='{impersonatedName}', Level='{impersonatedLevel}'.");
    }

    [Fact]
    public async Task IpcPipeClient_RoundTripsWithSingleSlotServer_AcrossSequentialRequests()
    {
        string pipeName = "DaemonSleeper.ClientLoopback." + Guid.NewGuid().ToString("N");
        var settingsStore = new SettingsStore(Path.Combine(_tempDir, "settings.json"));
        var controller = new FakeSleeperController(settingsStore);
        using var server = new IpcPipeServer(
            controller,
            NullLogger<IpcPipeServer>.Instance,
            pipeName,
            CreateLoopbackPipeSecurity,
            maxConcurrentInstances: 1);

        await server.StartAsync(CancellationToken.None);
        try
        {
            await server.WaitUntilListeningAsync(CancellationToken.None);
            var client = new IpcPipeClient(pipeName);

            for (int i = 0; i < 5; i++)
            {
                IpcClientResult res = await client.GetStatusAsync();
                Assert.True(res.ServiceOnline, res.TransportError);
                Assert.NotNull(res.Response);
                Assert.True(res.Response.Ok);
            }

            IpcClientResult toggle = await client.SetProfileEnabledAsync("adobe-cc", enabled: false);
            Assert.True(toggle.ServiceOnline);
            Assert.True(toggle.Response!.Ok);
            Assert.False(toggle.Response.Status!.Profiles[0].Enabled);

            // ReportWindowTriggers round-trips over the named pipe without GetStatus clearing it.
            IpcClientResult report = await client.ReportWindowTriggersAsync(["Overwolf.exe"]);
            Assert.True(report.ServiceOnline, report.TransportError);
            Assert.True(report.Response!.Ok);
            Assert.Equal(["Overwolf.exe"], controller.LastReportedWindowExes);

            IpcClientResult statusAfterReport = await client.GetStatusAsync();
            Assert.True(statusAfterReport.ServiceOnline);
            Assert.Equal(["Overwolf.exe"], controller.LastReportedWindowExes);

            IpcClientResult clearReport = await client.ReportWindowTriggersAsync([]);
            Assert.True(clearReport.ServiceOnline, clearReport.TransportError);
            Assert.True(clearReport.Response!.Ok);
            Assert.Empty(controller.LastReportedWindowExes);
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task NamedPipeLoopback_RejectsOversizedPayload_Over4Kb_AndStaysHealthy()
    {
        string pipeName = "DaemonSleeper.Test." + Guid.NewGuid().ToString("N");
        var controller = new FakeSleeperController(new SettingsStore(Path.Combine(_tempDir, "settings.json")));
        using var server = new IpcPipeServer(
            controller,
            NullLogger<IpcPipeServer>.Instance,
            pipeName,
            CreateLoopbackPipeSecurity);

        await server.StartAsync(CancellationToken.None);
        try
        {
            await server.WaitUntilListeningAsync(CancellationToken.None);

            // Send >4096 bytes without exceeding test bounds.
            byte[] oversized = Encoding.UTF8.GetBytes(
                "{\"command\":\"GetStatus\",\"pad\":\"" + new string('A', 5000) + "\"}\n");

            IpcResponse? oversizedResponse = null;
            bool disconnectedByServer = false;
            try
            {
                await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await client.ConnectAsync(2000);
                await client.WriteAsync(oversized);
                await client.FlushAsync();

                IpcLineReadResult read = await IpcFraming.ReadLineUtf8Async(client, IpcConstants.MaxResponseLineBytes, CancellationToken.None);
                if (read.Status == IpcLineReadStatus.Ok && read.LineBytes is not null)
                {
                    oversizedResponse = DaemonJsonContext.DeserializeUtf8(read.LineBytes, DaemonJsonContext.Compact.IpcResponse);
                }
                else
                {
                    disconnectedByServer = true;
                }
            }
            catch (IOException)
            {
                disconnectedByServer = true;
            }

            Assert.True(
                disconnectedByServer || (oversizedResponse is not null && !oversizedResponse.Ok),
                "Oversized payload over 4 KB must be rejected or disconnected.");

            // Server must remain completely healthy for the next valid request.
            IpcResponse followUp = await SendRawRequestAsync(pipeName, new IpcRequest { Command = IpcCommand.GetStatus });
            Assert.True(followUp.Ok);
            Assert.NotNull(followUp.Status);
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task NamedPipeLoopback_HandlesGetStatus_SetProfileEnabled_AndRestoreAll_WithoutElevation()
    {
        string pipeName = "DaemonSleeper.Test." + Guid.NewGuid().ToString("N");
        var settingsStore = new SettingsStore(Path.Combine(_tempDir, "settings.json"));
        var controller = new FakeSleeperController(settingsStore);
        using var server = new IpcPipeServer(
            controller,
            NullLogger<IpcPipeServer>.Instance,
            pipeName,
            CreateLoopbackPipeSecurity);

        await server.StartAsync(CancellationToken.None);
        try
        {
            await server.WaitUntilListeningAsync(CancellationToken.None);

            // 1. GetStatus
            IpcResponse statusResp = await SendRawRequestAsync(pipeName, new IpcRequest { Command = IpcCommand.GetStatus });
            Assert.True(statusResp.Ok);
            Assert.NotNull(statusResp.Status);
            Assert.Single(statusResp.Status.Profiles);
            Assert.True(statusResp.Status.Profiles[0].Enabled);
            Assert.Equal("Sleeping", statusResp.Status.Profiles[0].State);

            // 2. SetProfileEnabled -> false
            IpcResponse disableResp = await SendRawRequestAsync(
                pipeName,
                new IpcRequest { Command = IpcCommand.SetProfileEnabled, ProfileId = "adobe-cc", Enabled = false });
            Assert.True(disableResp.Ok);
            Assert.False(disableResp.Status!.Profiles[0].Enabled);
            Assert.Equal("Disabled", disableResp.Status.Profiles[0].State);
            Assert.False(settingsStore.IsProfileEnabled("adobe-cc"));

            // 3. SetProfileEnabled -> true (while trigger running -> Awake)
            controller.SimulatedActiveTriggers = 1;
            IpcResponse enableResp = await SendRawRequestAsync(
                pipeName,
                new IpcRequest { Command = IpcCommand.SetProfileEnabled, ProfileId = "adobe-cc", Enabled = true });
            Assert.True(enableResp.Ok);
            Assert.True(enableResp.Status!.Profiles[0].Enabled);
            Assert.Equal("Awake", enableResp.Status.Profiles[0].State);
            Assert.Equal(1, enableResp.Status.Profiles[0].ActiveTriggerCount);
            Assert.True(settingsStore.IsProfileEnabled("adobe-cc"));

            // 4. SleepProfile while trigger running -> cleanly rejected
            IpcResponse sleepRejected = await SendRawRequestAsync(
                pipeName,
                new IpcRequest { Command = IpcCommand.SleepProfile, ProfileId = "adobe-cc" });
            Assert.False(sleepRejected.Ok);
            Assert.Contains("trigger", sleepRejected.Error, StringComparison.OrdinalIgnoreCase);

            // 5. RestoreAll -> pauses & persists disabled, returns RestoreResult, and keeps server alive
            IpcResponse restoreResp = await SendRawRequestAsync(pipeName, new IpcRequest { Command = IpcCommand.RestoreAll });
            Assert.True(restoreResp.Ok);
            Assert.NotNull(restoreResp.RestoreResult);
            Assert.Equal(2, restoreResp.RestoreResult.RestoredServices);
            Assert.False(restoreResp.Status!.Profiles[0].Enabled);
            Assert.Equal("Disabled", restoreResp.Status.Profiles[0].State);
            Assert.False(settingsStore.IsProfileEnabled("adobe-cc"));

            // 6. Follow-up GetStatus confirms server remained alive after RestoreAll
            IpcResponse afterRestore = await SendRawRequestAsync(pipeName, new IpcRequest { Command = IpcCommand.GetStatus });
            Assert.True(afterRestore.Ok);
            Assert.Equal("Disabled", afterRestore.Status!.Profiles[0].State);
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task NamedPipeLoopback_Handles4ConcurrentClients()
    {
        string pipeName = "DaemonSleeper.Test." + Guid.NewGuid().ToString("N");
        var controller = new FakeSleeperController(new SettingsStore(Path.Combine(_tempDir, "settings.json")));
        using var server = new IpcPipeServer(
            controller,
            NullLogger<IpcPipeServer>.Instance,
            pipeName,
            CreateLoopbackPipeSecurity);

        await server.StartAsync(CancellationToken.None);
        try
        {
            await server.WaitUntilListeningAsync(CancellationToken.None);

            Task<IpcResponse>[] calls = Enumerable.Range(0, 4)
                .Select(_ => SendRawRequestAsync(pipeName, new IpcRequest { Command = IpcCommand.GetStatus }))
                .ToArray();

            IpcResponse[] responses = await Task.WhenAll(calls);
            Assert.All(responses, r =>
            {
                Assert.True(r.Ok);
                Assert.NotNull(r.Status);
            });
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task NamedPipeLoopback_SlowClientWithoutNewline_TimesOutAndReleasesSlot()
    {
        string pipeName = "DaemonSleeper.Test." + Guid.NewGuid().ToString("N");
        var controller = new FakeSleeperController(new SettingsStore(Path.Combine(_tempDir, "settings.json")));
        using var server = new IpcPipeServer(
            controller,
            NullLogger<IpcPipeServer>.Instance,
            pipeName,
            CreateLoopbackPipeSecurity,
            maxConcurrentInstances: 1,
            ioTimeout: TimeSpan.FromMilliseconds(300));

        await server.StartAsync(CancellationToken.None);
        try
        {
            await server.WaitUntilListeningAsync(CancellationToken.None);

            await using var slowClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await slowClient.ConnectAsync(2000);
            byte[] partial = Encoding.UTF8.GetBytes("{\"command\":");
            await slowClient.WriteAsync(partial);
            await slowClient.FlushAsync();

            // Wait slightly past 300ms timeout indirectly by connecting the next client with a 3s timeout;
            // once slot 0 disconnects the slow client, this client succeeds.
            IpcResponse next = await SendRawRequestAsync(pipeName, new IpcRequest { Command = IpcCommand.GetStatus }, connectTimeoutMs: 3000);
            Assert.True(next.Ok);
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
        }
    }

    private static PipeSecurity CreateLoopbackPipeSecurity()
    {
        PipeSecurity security = IpcPipeServer.CreateProductionPipeSecurity();
        SecurityIdentifier? currentUser = WindowsIdentity.GetCurrent().User;
        if (currentUser is not null)
        {
            security.AddAccessRule(new PipeAccessRule(
                currentUser,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
        }

        return security;
    }

    private static async Task<IpcResponse> SendRawRequestAsync(
        string pipeName,
        IpcRequest request,
        int connectTimeoutMs = 2000)
    {
        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(connectTimeoutMs);

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(request, DaemonJsonContext.Compact.IpcRequest);
        await IpcFraming.WriteLineUtf8Async(client, payload, CancellationToken.None);

        IpcLineReadResult read = await IpcFraming.ReadLineUtf8Async(
            client,
            IpcConstants.MaxResponseLineBytes,
            CancellationToken.None);

        Assert.Equal(IpcLineReadStatus.Ok, read.Status);
        Assert.NotNull(read.LineBytes);

        IpcResponse? response = DaemonJsonContext.DeserializeUtf8(read.LineBytes, DaemonJsonContext.Compact.IpcResponse);
        Assert.NotNull(response);
        return response;
    }

    private sealed class FakeSleeperController(SettingsStore settingsStore) : ISleeperController
    {
        private bool _enabled = true;
        private string _state = "Sleeping";
        public int SimulatedActiveTriggers { get; set; }
        public IReadOnlyList<string> LastReportedWindowExes { get; private set; } = [];

        public IpcResponse ReportWindowTriggers(IReadOnlyList<string> activeWindowExes)
        {
            LastReportedWindowExes = [.. activeWindowExes];
            return new IpcResponse { Ok = true };
        }

        public ServiceStatusSnapshot GetStatusSnapshot() => new()
        {
            DryRun = false,
            ServerTimestampUtc = DateTimeOffset.UtcNow,
            TotalRamSavedBytes = 42UL * 1024 * 1024,
            Profiles =
            [
                new ProfileStatusDto
                {
                    Id = "adobe-cc",
                    DisplayName = "Adobe Creative Cloud",
                    Enabled = _enabled,
                    State = _enabled ? _state : "Disabled",
                    ActiveTriggerCount = _enabled ? SimulatedActiveTriggers : 0,
                    CooldownRemainingSeconds = 0,
                    RamSavedBytes = _enabled && _state == "Sleeping" ? 42UL * 1024 * 1024 : 0
                }
            ]
        };

        public Task<IpcResponse> SetProfileEnabledAsync(string profileId, bool enabled, CancellationToken cancellationToken)
        {
            settingsStore.SetProfileEnabled(profileId, enabled);
            _enabled = enabled;
            _state = enabled && SimulatedActiveTriggers > 0 ? "Awake" : "Sleeping";
            return Task.FromResult(new IpcResponse { Ok = true, Status = GetStatusSnapshot() });
        }

        public Task<IpcResponse> ManualWakeAsync(string profileId, CancellationToken cancellationToken)
        {
            _state = "Awake";
            return Task.FromResult(new IpcResponse { Ok = true, Status = GetStatusSnapshot() });
        }

        public Task<IpcResponse> ManualSleepAsync(string profileId, CancellationToken cancellationToken)
        {
            if (SimulatedActiveTriggers > 0)
            {
                return Task.FromResult(new IpcResponse
                {
                    Ok = false,
                    Error = "Cannot sleep profile while trigger app is running.",
                    Status = GetStatusSnapshot()
                });
            }

            _state = "SyncDeferred";
            return Task.FromResult(new IpcResponse { Ok = true, Status = GetStatusSnapshot() });
        }

        public Task<IpcResponse> RestoreAllInPlaceAsync(CancellationToken cancellationToken)
        {
            _enabled = false;
            _state = "Sleeping";
            settingsStore.SetProfilesEnabled(["adobe-cc"], enabled: false);
            return Task.FromResult(new IpcResponse
            {
                Ok = true,
                Status = GetStatusSnapshot(),
                RestoreResult = new RestoreAllResult
                {
                    RestoredServices = 2,
                    SkippedServices = 0,
                    FailedServices = 0,
                    Summary = "Restored 2 service(s), skipped 0, failed 0."
                }
            });
        }
    }
}

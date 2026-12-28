using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using DaemonSleeper.Core.Ipc;
using DaemonSleeper.Core.Models;
using DaemonSleeper.Core.Native;
using DaemonSleeper.Core.State;

namespace DaemonSleeper.Tests;

public sealed class BaselineStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _baselinePath;

    public BaselineStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DaemonSleeperTests_" + Guid.NewGuid().ToString("N"));
        _baselinePath = Path.Combine(_tempDir, "baseline.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void RecordIfAbsent_WritesAtomicallyWithNoLeftoverTempFile()
    {
        var store = new BaselineStore(_baselinePath);
        DateTimeOffset captured = new(2026, 12, 23, 18, 0, 0, TimeSpan.Zero);

        bool recorded = store.RecordIfAbsent(
            "AdobeUpdateService",
            ServiceStartMode.AutomaticDelayedStart,
            originalDelayedAutostart: true,
            capturedUtc: captured);

        Assert.True(recorded);
        Assert.True(File.Exists(_baselinePath));
        Assert.False(File.Exists(_baselinePath + ".tmp"));

        BaselineSnapshot loaded = store.Load();
        Assert.Equal(1, loaded.SchemaVersion);
        Assert.True(loaded.Services.TryGetValue("adobeupdateservice", out ServiceBaselineEntry? entry));
        Assert.NotNull(entry);
        Assert.Equal("AdobeUpdateService", entry.ServiceName);
        Assert.Equal(ServiceStartMode.AutomaticDelayedStart, entry.OriginalStartType);
        Assert.True(entry.OriginalDelayedAutostart);
        Assert.Equal(captured, entry.CapturedUtc);
    }

    [Fact]
    public void RecordIfAbsent_EnforcesStrictFirstWriteWins_CaseInsensitively()
    {
        var store = new BaselineStore(_baselinePath);

        bool first = store.RecordIfAbsent("ARMsvc", ServiceStartMode.Automatic, originalDelayedAutostart: false);
        bool secondSameCase = store.RecordIfAbsent("ARMsvc", ServiceStartMode.Manual, originalDelayedAutostart: false);
        bool thirdDiffCase = store.RecordIfAbsent("armsvc", ServiceStartMode.Disabled, originalDelayedAutostart: true);

        Assert.True(first);
        Assert.False(secondSameCase);
        Assert.False(thirdDiffCase);

        // Reload via fresh store instance to verify persisted integrity.
        var reloadedStore = new BaselineStore(_baselinePath);
        BaselineSnapshot snapshot = reloadedStore.Load();
        Assert.Single(snapshot.Services);
        ServiceBaselineEntry entry = snapshot.Services["ARMsvc"];
        Assert.Equal(ServiceStartMode.Automatic, entry.OriginalStartType);
        Assert.False(entry.OriginalDelayedAutostart);
    }

    [Fact]
    public void MultipleServices_PersistAndReloadCleanlyForRestore()
    {
        var store = new BaselineStore(_baselinePath);
        Assert.True(store.RecordIfAbsent("AdobeUpdateService", ServiceStartMode.AutomaticDelayedStart, true));
        Assert.True(store.RecordIfAbsent("ARMsvc", ServiceStartMode.Automatic, false));

        BaselineSnapshot snapshot = new BaselineStore(_baselinePath).Load();
        Assert.Equal(2, snapshot.Services.Count);
        Assert.Equal(ServiceStartMode.AutomaticDelayedStart, snapshot.Services["AdobeUpdateService"].OriginalStartType);
        Assert.True(snapshot.Services["AdobeUpdateService"].OriginalDelayedAutostart);
        Assert.Equal(ServiceStartMode.Automatic, snapshot.Services["ARMsvc"].OriginalStartType);
        Assert.False(snapshot.Services["ARMsvc"].OriginalDelayedAutostart);
    }

    [Fact]
    public void Load_WithUtf8BomPrefixedJson_ParsesCleanly()
    {
        Directory.CreateDirectory(_tempDir);
        const string json = """
            {
              "schemaVersion": 1,
              "createdUtc": "2026-12-23T18:00:00Z",
              "services": {
                "AdobeUpdateService": {
                  "serviceName": "AdobeUpdateService",
                  "originalStartType": "AutomaticDelayedStart",
                  "originalDelayedAutostart": true,
                  "capturedUtc": "2026-12-23T18:00:00Z"
                }
              }
            }
            """;

        byte[] utf8WithBom = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(json)];
        File.WriteAllBytes(_baselinePath, utf8WithBom);

        var store = new BaselineStore(_baselinePath);
        BaselineSnapshot loaded = store.Load();

        Assert.Single(loaded.Services);
        Assert.Equal(ServiceStartMode.AutomaticDelayedStart, loaded.Services["adobeupdateservice"].OriginalStartType);
        Assert.True(loaded.Services["adobeupdateservice"].OriginalDelayedAutostart);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    public void StorageSecurity_AdminOnlyDirectoryAcl_DisablesInheritanceAndBlocksUsersWrite()
    {
        DirectorySecurity security = StorageSecurity.CreateAdminOnlyDirectorySecurity();
        Assert.True(security.AreAccessRulesProtected);

        var rules = security
            .GetAccessRules(includeExplicit: true, includeInherited: false, targetType: typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToList();

        Assert.Equal(3, rules.Count);

        var localSystem = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var creatorOwner = new SecurityIdentifier(WellKnownSidType.CreatorOwnerSid, null);

        FileSystemAccessRule sysRule = Assert.Single(rules, r => r.IdentityReference.Equals(localSystem));
        Assert.Equal(FileSystemRights.FullControl, sysRule.FileSystemRights);

        FileSystemAccessRule adminRule = Assert.Single(rules, r => r.IdentityReference.Equals(admins));
        Assert.Equal(FileSystemRights.FullControl, adminRule.FileSystemRights);

        FileSystemAccessRule usersRule = Assert.Single(rules, r => r.IdentityReference.Equals(users));
        Assert.Equal(AccessControlType.Allow, usersRule.AccessControlType);
        FileSystemRights forbiddenUserRights =
            FileSystemRights.Write |
            FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions |
            FileSystemRights.TakeOwnership |
            FileSystemRights.CreateFiles |
            FileSystemRights.CreateDirectories;
        Assert.Equal(0, (int)(usersRule.FileSystemRights & forbiddenUserRights));
        Assert.True((usersRule.FileSystemRights & FileSystemRights.ReadAndExecute) == FileSystemRights.ReadAndExecute);

        Assert.DoesNotContain(rules, r => r.IdentityReference.Equals(creatorOwner));
    }

    [Fact]
    public void StorageSecurity_IsPrivilegedOwnerSid_AcceptsOnlySystemAndAdministrators()
    {
        Assert.True(StorageSecurity.IsPrivilegedOwnerSid(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)));
        Assert.True(StorageSecurity.IsPrivilegedOwnerSid(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)));
        Assert.False(StorageSecurity.IsPrivilegedOwnerSid(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null)));
        Assert.False(StorageSecurity.IsPrivilegedOwnerSid(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null)));
        Assert.False(StorageSecurity.IsPrivilegedOwnerSid(null));
    }

    [Fact]
    public async Task BaselineRestorer_WithAllowedServiceNames_SkipsUnmanagedServicesBeforeTouchingScm()
    {
        var store = new BaselineStore(_baselinePath);
        store.RecordIfAbsent("mpssvc", ServiceStartMode.Disabled, originalDelayedAutostart: false);
        store.RecordIfAbsent("EventLog", ServiceStartMode.Disabled, originalDelayedAutostart: false);

        var logs = new List<string>();
        var scm = new ServiceControlManager();
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "AdobeUpdateService" };

        RestoreAllResult result = await BaselineRestorer.RestoreAllAsync(
            store,
            scm,
            log: logs.Add,
            allowedServiceNames: allowed);

        Assert.Equal(0, result.RestoredServices);
        Assert.Equal(0, result.FailedServices);
        Assert.Equal(2, result.SkippedServices);
        Assert.All(logs, line => Assert.Contains("not managed by any loaded profile", line, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BaselineStore_EnforcePrivilegedSecurity_RejectsUnprivilegedOwnerFileAndDirectory()
    {
        var unprivilegedWriter = new BaselineStore(_baselinePath, enforcePrivilegedSecurity: false);
        unprivilegedWriter.RecordIfAbsent("AdobeUpdateService", ServiceStartMode.Automatic, originalDelayedAutostart: false);

        // If this test runs elevated (owner == Administrators), skip owner-mismatch assertion gracefully;
        // under standard user, VerifyPrivilegedFile MUST reject the unprivileged directory/file owner.
        IdentityReference? owner = new FileInfo(_baselinePath)
            .GetAccessControl(AccessControlSections.Owner)
            .GetOwner(typeof(SecurityIdentifier));
        if (!StorageSecurity.IsPrivilegedOwnerSid(owner))
        {
            var strictStore = new BaselineStore(_baselinePath, enforcePrivilegedSecurity: true);
            Assert.Throws<UnauthorizedAccessException>(() => strictStore.Load());
        }
    }
}

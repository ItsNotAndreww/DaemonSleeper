using DaemonSleeper.Core.Models;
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
}

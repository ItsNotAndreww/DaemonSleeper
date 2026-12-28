using System.Text;
using DaemonSleeper.Core.Models;
using DaemonSleeper.Core.State;

namespace DaemonSleeper.Tests;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _settingsPath;

    public SettingsStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DaemonSleeperSettingsTests_" + Guid.NewGuid().ToString("N"));
        _settingsPath = Path.Combine(_tempDir, "settings.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void IsProfileEnabled_DefaultsToTrue_WhenFileOrProfileMissing()
    {
        var store = new SettingsStore(_settingsPath);

        Assert.False(store.Exists);
        Assert.True(store.IsProfileEnabled("adobe-cc"));
        Assert.True(store.IsProfileEnabled("unknown-profile"));
    }

    [Fact]
    public void IsProfileEnabled_RespectsDefaultEnabledFalse_UntilUserOverrideSet()
    {
        var store = new SettingsStore(_settingsPath);

        Assert.False(store.Exists);
        Assert.False(store.IsProfileEnabled("curseforge-overwolf", defaultEnabled: false));

        // Unrelated override in settings.json must not flip curseforge-overwolf on.
        store.SetProfileEnabled("adobe-cc", enabled: true);
        Assert.False(store.IsProfileEnabled("curseforge-overwolf", defaultEnabled: false));

        // Explicit user override takes precedence over defaultEnabled: false.
        store.SetProfileEnabled("curseforge-overwolf", enabled: true);
        Assert.True(store.IsProfileEnabled("curseforge-overwolf", defaultEnabled: false));

        store.SetProfileEnabled("curseforge-overwolf", enabled: false);
        Assert.False(store.IsProfileEnabled("curseforge-overwolf", defaultEnabled: false));
    }

    [Fact]
    public void SetProfileEnabled_WritesAtomicallyWithNoLeftoverTempFile_AndReloads()
    {
        var store = new SettingsStore(_settingsPath);

        store.SetProfileEnabled("adobe-cc", enabled: false);

        Assert.True(File.Exists(_settingsPath));
        Assert.False(File.Exists(_settingsPath + ".tmp"));
        Assert.False(store.IsProfileEnabled("adobe-cc"));
        Assert.False(store.IsProfileEnabled("ADOBE-CC"));

        var reloaded = new SettingsStore(_settingsPath);
        Assert.False(reloaded.IsProfileEnabled("adobe-cc"));
        Assert.True(reloaded.IsProfileEnabled("other-profile"));

        reloaded.SetProfileEnabled("ADOBE-CC", enabled: true);
        Assert.True(new SettingsStore(_settingsPath).IsProfileEnabled("adobe-cc"));
        Assert.False(File.Exists(_settingsPath + ".tmp"));
    }

    [Fact]
    public void SetProfilesEnabled_UpdatesMultipleProfilesInSingleAtomicWrite()
    {
        var store = new SettingsStore(_settingsPath);

        store.SetProfilesEnabled(["adobe-cc", "razer-synapse"], enabled: false);

        Assert.True(File.Exists(_settingsPath));
        Assert.False(File.Exists(_settingsPath + ".tmp"));

        DaemonSettings loaded = new SettingsStore(_settingsPath).Load();
        Assert.Equal(2, loaded.ProfileEnabledOverrides.Count);
        Assert.False(loaded.ProfileEnabledOverrides["adobe-cc"]);
        Assert.False(loaded.ProfileEnabledOverrides["razer-synapse"]);
    }

    [Fact]
    public void Load_WithUtf8BomPrefixedJson_ParsesCleanly()
    {
        Directory.CreateDirectory(_tempDir);
        const string json = """
            {
              "schemaVersion": 1,
              "profileEnabledOverrides": {
                "adobe-cc": false
              }
            }
            """;

        byte[] utf8WithBom = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(json)];
        File.WriteAllBytes(_settingsPath, utf8WithBom);

        var store = new SettingsStore(_settingsPath);
        Assert.False(store.IsProfileEnabled("adobe-cc"));
        Assert.True(store.IsProfileEnabled("other"));
    }

    [Fact]
    public void SetProfileEnabled_WithCorruptSettingsJson_QuarantinesAndRecoversCleanly()
    {
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(_settingsPath, "{ \"schemaVersion\": 1, \"profileEnabledOverrides\": ");

        var store = new SettingsStore(_settingsPath);
        Assert.ThrowsAny<Exception>(() => store.Load());

        store.SetProfileEnabled("adobe-cc", enabled: false);

        Assert.True(File.Exists(_settingsPath));
        Assert.True(File.Exists(_settingsPath + ".corrupt"));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
        Assert.False(new SettingsStore(_settingsPath).IsProfileEnabled("adobe-cc"));
    }

    [Fact]
    public void Load_WithNullOverridesOrCaseVariantDuplicates_HandlesGracefully()
    {
        Directory.CreateDirectory(_tempDir);

        File.WriteAllText(_settingsPath, """{"schemaVersion":1,"profileEnabledOverrides":null}""");
        var store = new SettingsStore(_settingsPath);
        Assert.Empty(store.Load().ProfileEnabledOverrides);

        File.WriteAllText(_settingsPath, """{"schemaVersion":1,"profileEnabledOverrides":{"adobe-cc":true,"ADOBE-CC":false}}""");
        Assert.False(store.IsProfileEnabled("adobe-cc"));
    }
}

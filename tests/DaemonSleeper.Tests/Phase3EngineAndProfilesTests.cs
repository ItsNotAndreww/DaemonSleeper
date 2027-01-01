using System.Text;
using System.Text.Json;
using DaemonSleeper.Core.Ipc;
using DaemonSleeper.Core.Models;
using DaemonSleeper.Core.Native;
using DaemonSleeper.Core.Safety;
using DaemonSleeper.Core.Serialization;
using DaemonSleeper.Core.State;
using DaemonSleeper.Service;
using DaemonSleeper.UI;

namespace DaemonSleeper.Tests;

public sealed class Phase3EngineAndProfilesTests : IDisposable
{
    private static readonly string ProfilesDirectory = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "DaemonSleeper.Service", "profiles"));

    private static readonly string[] ExpectedProfileFiles =
    [
        "adobe-cc.json",
        "battle-net.json",
        "curseforge.json",
        "ea-app.json",
        "epic-games.json",
        "gog-galaxy.json",
        "overwolf.json",
        "rockstar-launcher.json",
        "ubisoft-connect.json"
    ];

    private readonly string _tempDir;
    private readonly string _baselinePath;

    public Phase3EngineAndProfilesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DaemonSleeperPhase3Tests_" + Guid.NewGuid().ToString("N"));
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
    public void BundledProfiles_All9DeserializeCleanly_AreDisjoint_HaveNoDeniedEntries_AndHaveWarnings()
    {
        Assert.True(Directory.Exists(ProfilesDirectory), $"Profiles directory missing: {ProfilesDirectory}");

        string[] actualFiles = Directory
            .GetFiles(ProfilesDirectory, "*.json")
            .Select(Path.GetFileName)
            .Where(name => name is not null)
            .Select(name => name!)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.Equal(ExpectedProfileFiles, actualFiles);

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string fileName in ExpectedProfileFiles)
        {
            string fullPath = Path.Combine(ProfilesDirectory, fileName);
            byte[] utf8 = File.ReadAllBytes(fullPath);

            SuiteProfile? profile = DaemonJsonContext.DeserializeUtf8(utf8, DaemonJsonContext.Default.SuiteProfile);
            Assert.NotNull(profile);
            Assert.True(seenIds.Add(profile.Id), $"Duplicate profile id '{profile.Id}' in '{fileName}'.");
            Assert.False(string.IsNullOrWhiteSpace(profile.DisplayName), $"Missing displayName in '{fileName}'.");
            Assert.False(string.IsNullOrWhiteSpace(profile.UiWarning), $"Missing uiWarning in '{fileName}'.");
            int minCooldown = profile.Id.Equals("curseforge", StringComparison.OrdinalIgnoreCase)
                ? 15
                : profile.Id.Equals("overwolf", StringComparison.OrdinalIgnoreCase)
                    ? 45
                    : 60;
            Assert.True(profile.CooldownSeconds >= minCooldown, $"Profile '{profile.Id}' cooldown must be >= {minCooldown}s.");
            Assert.True(
                profile.TriggerProcesses.Count > 0 || profile.WindowTriggerProcesses.Count > 0,
                $"Profile '{profile.Id}' must declare at least one triggerProcesses or windowTriggerProcesses entry.");
            if (profile.Id.Equals("curseforge", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Empty(profile.ManagedServices);
            }
            else
            {
                Assert.NotEmpty(profile.ManagedServices);
            }

            Assert.NotEmpty(profile.ManagedProcesses);

            // Disjointness invariant: zero overlap between triggerProcesses and managedProcesses.
            var triggerSet = new HashSet<string>(
                profile.TriggerProcesses.Select(t => t.ExecutableName),
                StringComparer.OrdinalIgnoreCase);
            foreach (ManagedProcessSpec managed in profile.ManagedProcesses)
            {
                Assert.False(
                    triggerSet.Contains(managed.ExecutableName),
                    $"Profile '{profile.Id}' has overlapping trigger/managed process '{managed.ExecutableName}'.");
                Assert.False(
                    ImmutableDenyList.IsDenied(managed.ExecutableName),
                    $"Profile '{profile.Id}' contains deny-listed managed process '{managed.ExecutableName}'.");
            }

            foreach (ManagedServiceSpec svc in profile.ManagedServices)
            {
                Assert.False(
                    ImmutableDenyList.IsDenied(svc.Name),
                    $"Profile '{profile.Id}' contains deny-listed managed service '{svc.Name}'.");
            }

            foreach (string detectSvc in profile.DetectServices)
            {
                Assert.False(
                    ImmutableDenyList.IsDenied(detectSvc),
                    $"Profile '{profile.Id}' contains deny-listed detectService '{detectSvc}'.");
            }

            ProfileValidationResult validation = ProfileValidator.ValidateAndSanitize(profile);
            Assert.True(validation.IsValid, $"Validation failed for '{fileName}': {validation.Error}");
            Assert.Empty(validation.BlockedDeniedServices);
            Assert.Empty(validation.BlockedDeniedProcesses);
        }

        Assert.Equal(9, seenIds.Count);
    }

    [Fact]
    public void ServiceProfilesDirectory_ResolvesFromAppContextBaseDirectory_RegardlessOfWorkingDirectory()
    {
        string originalCwd = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = Path.GetTempPath();

            string resolved = SleeperWorker.GetProfilesDirectory();
            string expected = Path.Combine(AppContext.BaseDirectory, "profiles");

            Assert.Equal(expected, resolved);
            Assert.True(Directory.Exists(resolved), $"Expected profiles directory next to binary: {resolved}");

            string[] files = Directory
                .GetFiles(resolved, "*.json")
                .Select(Path.GetFileName)
                .Where(name => name is not null)
                .Select(name => name!)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            Assert.Equal(ExpectedProfileFiles, files);
        }
        finally
        {
            Environment.CurrentDirectory = originalCwd;
        }
    }

    [Fact]
    public void BundledProfiles_MatchAuditedOrderingPathFiltersAndDefaultEnabledRules()
    {
        SuiteProfile Load(string fileName)
        {
            byte[] bytes = File.ReadAllBytes(Path.Combine(ProfilesDirectory, fileName));
            SuiteProfile? p = DaemonJsonContext.DeserializeUtf8(bytes, DaemonJsonContext.Default.SuiteProfile);
            Assert.NotNull(p);
            return p;
        }

        // Adobe CC: 12 process triggers (Creative Cloud.exe moved to windowTriggerProcesses),
        // 2 services, 16 ordered processes (including IoGuard-protected Creative Cloud.exe) ending with path-filtered node.exe
        SuiteProfile adobe = Load("adobe-cc.json");
        Assert.True(adobe.DefaultEnabled);
        Assert.Equal(60, adobe.CooldownSeconds);
        Assert.Equal(12, adobe.TriggerProcesses.Count);
        Assert.DoesNotContain(adobe.TriggerProcesses, t =>
            t.ExecutableName.Equals("Creative Cloud.exe", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(["Creative Cloud.exe"], adobe.WindowTriggerProcesses.ToArray());
        Assert.Equal(
            [
                "Adobe Desktop Service.exe",
                "CoreSync.exe",
                "CCLibrary.exe",
                "AdobeCollabSync.exe",
                "Creative Cloud.exe",
                "Creative Cloud UI Helper.exe",
                "Creative Cloud Helper.exe",
                "Adobe CEF Helper.exe",
                "CCXProcess.exe",
                "AdobeIPCBroker.exe",
                "AdobeNotificationClient.exe",
                "AcrobatNotificationClient.exe",
                "AcroTray.exe",
                "Adobe Crash Processor.exe",
                "LogTransport2.exe",
                "node.exe"
            ],
            adobe.ManagedProcesses.Select(p => p.ExecutableName).ToArray());
        ManagedProcessSpec ccManaged = Assert.Single(
            adobe.ManagedProcesses,
            p => p.ExecutableName.Equals("Creative Cloud.exe", StringComparison.OrdinalIgnoreCase));
        Assert.True(ccManaged.RequireIoIdle);
        Assert.Equal(@"\Adobe\", adobe.ManagedProcesses[^1].PathContains);

        // Standalone CurseForge: defaultEnabled MUST be true, 15s cooldown, no Windows services,
        // window-trigger-only CurseForge.exe + IoGuard-protected CurseForge.exe managed process.
        SuiteProfile curseforge = Load("curseforge.json");
        Assert.Equal("curseforge", curseforge.Id);
        Assert.Equal("CurseForge", curseforge.DisplayName);
        Assert.True(curseforge.DefaultEnabled);
        Assert.Equal(15, curseforge.CooldownSeconds);
        Assert.Empty(curseforge.DetectServices);
        Assert.Equal([@"%LocalAppData%\Programs\CurseForge Windows"], curseforge.DetectPaths.ToArray());
        Assert.Empty(curseforge.TriggerProcesses);
        Assert.Equal(["CurseForge.exe"], curseforge.WindowTriggerProcesses.ToArray());
        Assert.Empty(curseforge.ManagedServices);
        ManagedProcessSpec cfManaged = Assert.Single(curseforge.ManagedProcesses);
        Assert.Equal("CurseForge.exe", cfManaged.ExecutableName);
        Assert.True(cfManaged.RequireIoIdle);
        Assert.Contains("CurseForge", curseforge.UiWarning!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("15s", curseforge.UiWarning!, StringComparison.OrdinalIgnoreCase);

        // Overwolf / Outplayed: defaultEnabled MUST be false, parent Overwolf.exe first,
        // 45s cooldown and 45s respawn grace, window-trigger-only (Overwolf.exe + OverwolfBrowser.exe, NO CurseForge.exe),
        // OverwolfHelper64.exe included, and requireIoIdle=false (no cloud save sync; ad helpers constantly emit >8 KB/s I/O).
        SuiteProfile overwolf = Load("overwolf.json");
        Assert.Equal("overwolf", overwolf.Id);
        Assert.Equal("Overwolf / Outplayed", overwolf.DisplayName);
        Assert.False(overwolf.DefaultEnabled);
        Assert.Equal(45, overwolf.CooldownSeconds);
        Assert.Equal(45, overwolf.RespawnGraceSeconds);
        Assert.Equal(["OverwolfUpdater"], overwolf.DetectServices.ToArray());
        Assert.Equal([@"%ProgramFiles(x86)%\Overwolf", @"%ProgramData%\Overwolf"], overwolf.DetectPaths.ToArray());
        Assert.Empty(overwolf.TriggerProcesses);
        Assert.Equal(["Overwolf.exe", "OverwolfBrowser.exe"], overwolf.WindowTriggerProcesses.ToArray());
        Assert.Equal(
            ["Overwolf.exe", "OverwolfBrowser.exe", "OverwolfHelper.exe", "OverwolfHelper64.exe", "OverwolfLauncher.exe"],
            overwolf.ManagedProcesses.Select(p => p.ExecutableName).ToArray());
        Assert.DoesNotContain(overwolf.WindowTriggerProcesses, w =>
            w.Equals("CurseForge.exe", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(overwolf.ManagedProcesses, p =>
            p.ExecutableName.Equals("CurseForge.exe", StringComparison.OrdinalIgnoreCase));
        Assert.All(overwolf.ManagedProcesses, p => Assert.False(p.RequireIoIdle));

        // Battle.net: Agent.exe (IoGuard) and AgentHelper.exe (no IoGuard) both pathContains "\Battle.net\Agent\"
        SuiteProfile bnet = Load("battle-net.json");
        Assert.True(bnet.DefaultEnabled);
        Assert.Equal(
            ["Agent.exe", "AgentHelper.exe", "Battle.net Helper.exe"],
            bnet.ManagedProcesses.Select(p => p.ExecutableName).ToArray());
        Assert.True(bnet.ManagedProcesses[0].RequireIoIdle);
        Assert.Equal(@"\Battle.net\Agent\", bnet.ManagedProcesses[0].PathContains);
        Assert.False(bnet.ManagedProcesses[1].RequireIoIdle);
        Assert.Equal(@"\Battle.net\Agent\", bnet.ManagedProcesses[1].PathContains);

        // Rockstar: triggers Launcher.exe and LauncherPatcher.exe both pathContains "\Rockstar Games\Launcher\"
        SuiteProfile rockstar = Load("rockstar-launcher.json");
        Assert.True(rockstar.DefaultEnabled);
        Assert.Equal(2, rockstar.TriggerProcesses.Count);
        Assert.Contains(rockstar.TriggerProcesses, t =>
            t.ExecutableName.Equals("Launcher.exe", StringComparison.OrdinalIgnoreCase) &&
            t.PathContains == @"\Rockstar Games\Launcher\");
        Assert.Contains(rockstar.TriggerProcesses, t =>
            t.ExecutableName.Equals("LauncherPatcher.exe", StringComparison.OrdinalIgnoreCase) &&
            t.PathContains == @"\Rockstar Games\Launcher\");
        Assert.DoesNotContain(rockstar.ManagedProcesses, p =>
            p.ExecutableName.Equals("LauncherPatcher.exe", StringComparison.OrdinalIgnoreCase));

        // EA App: cooldown >= 60s, EAUpdater.exe & Link2EA.exe in triggers (Link2EA.exe removed from managedProcesses)
        SuiteProfile ea = Load("ea-app.json");
        Assert.True(ea.DefaultEnabled);
        Assert.True(ea.CooldownSeconds >= 60);
        Assert.Contains(ea.TriggerProcesses, t => t.ExecutableName.Equals("EAUpdater.exe", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(ea.TriggerProcesses, t => t.ExecutableName.Equals("Link2EA.exe", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(ea.ManagedProcesses, p => p.ExecutableName.Equals("Link2EA.exe", StringComparison.OrdinalIgnoreCase));

        // Battle.net: Battle.net Launcher.exe in triggers
        Assert.Contains(bnet.TriggerProcesses, t => t.ExecutableName.Equals("Battle.net Launcher.exe", StringComparison.OrdinalIgnoreCase));

        // Ubisoft Connect: UbisoftConnectUpdater.exe in triggers
        SuiteProfile ubisoft = Load("ubisoft-connect.json");
        Assert.Contains(ubisoft.TriggerProcesses, t => t.ExecutableName.Equals("UbisoftConnectUpdater.exe", StringComparison.OrdinalIgnoreCase));

        // Overwolf / Outplayed: uiWarning explains visible-window awareness, 45s sleep, Outplayed, and overlays
        Assert.Contains("Overwolf", overwolf.UiWarning!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sleeps 45s after closing to tray", overwolf.UiWarning!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Outplayed", overwolf.UiWarning!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("overlays", overwolf.UiWarning!, StringComparison.OrdinalIgnoreCase);

        // Hard invariant: ONLY overwolf specifies custom respawnGraceSeconds (45); all other 8 profiles omit it (default 15s).
        foreach (string fileName in ExpectedProfileFiles)
        {
            SuiteProfile p = Load(fileName);
            if (p.Id.Equals("overwolf", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal(45, p.RespawnGraceSeconds);
            }
            else
            {
                Assert.Null(p.RespawnGraceSeconds);
            }
        }

        // Hard invariant: ONLY adobe-cc, curseforge, and overwolf opt into windowTriggerProcesses; all other 6 profiles remain pure process triggers.
        foreach (string fileName in ExpectedProfileFiles)
        {
            SuiteProfile p = Load(fileName);
            if (p.Id.Equals("adobe-cc", StringComparison.OrdinalIgnoreCase) ||
                p.Id.Equals("curseforge", StringComparison.OrdinalIgnoreCase) ||
                p.Id.Equals("overwolf", StringComparison.OrdinalIgnoreCase))
            {
                Assert.NotEmpty(p.WindowTriggerProcesses);
            }
            else
            {
                Assert.Empty(p.WindowTriggerProcesses);
            }
        }

        // Regression: all 9 required companion services across the 9 profiles have startOnWake == true (GalaxyCommunication stays false: Win32=1053 on SCM start)
        var expectedStartOnWake = new (string File, string Service)[]
        {
            ("ea-app.json", "EABackgroundService"),
            ("rockstar-launcher.json", "Rockstar Service"),
            ("ubisoft-connect.json", "UpcElevationService"),
            ("overwolf.json", "OverwolfUpdater"),
            ("epic-games.json", "EpicOnlineServices"),
            ("gog-galaxy.json", "GalaxyClientService"),
            ("battle-net.json", "battlenet_helpersvc"),
            ("adobe-cc.json", "AdobeUpdateService"),
            ("adobe-cc.json", "AdobeARMservice")
        };

        foreach ((string file, string serviceName) in expectedStartOnWake)
        {
            SuiteProfile p = Load(file);
            ManagedServiceSpec svc = Assert.Single(p.ManagedServices, s => s.Name.Equals(serviceName, StringComparison.OrdinalIgnoreCase));
            Assert.True(svc.StartOnWake, $"Expected StartOnWake=true on '{serviceName}' in '{file}'.");
        }

        SuiteProfile gog = Load("gog-galaxy.json");
        ManagedServiceSpec galaxyComm = Assert.Single(
            gog.ManagedServices,
            s => s.Name.Equals("GalaxyCommunication", StringComparison.OrdinalIgnoreCase));
        Assert.False(galaxyComm.StartOnWake, "GalaxyCommunication must stay StartOnWake=false (GOG Galaxy starts it on-demand).");
    }

    [Fact]
    public void ProfileValidator_RejectsOverlappingTriggerAndManagedProcesses()
    {
        var invalidProfile = new SuiteProfile
        {
            Id = "overlap-test",
            DisplayName = "Overlap Test",
            TriggerProcesses = [new TriggerProcessSpec { ExecutableName = "Creative Cloud.exe" }],
            ManagedServices = [],
            ManagedProcesses = [new ManagedProcessSpec { ExecutableName = "creative cloud.exe", RequireIoIdle = false }]
        };

        ProfileValidationResult result = ProfileValidator.ValidateAndSanitize(invalidProfile);

        Assert.False(result.IsValid);
        Assert.Null(result.SanitizedProfile);
        Assert.Contains("disjointness", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProfileValidator_AllowsWindowTriggerOverlapWithManagedProcesses_DefaultsEmpty_AndRejectsBlankEntries()
    {
        // Backwards compatibility: omitting windowTriggerProcesses deserializes to empty list and validates cleanly.
        const string legacyJson = """
            {
              "id": "legacy-app",
              "displayName": "Legacy App",
              "triggerProcesses": ["Legacy.exe"],
              "managedServices": [],
              "managedProcesses": [{ "executableName": "LegacyHelper.exe", "requireIoIdle": false }]
            }
            """;

        SuiteProfile? legacy = DaemonJsonContext.DeserializeUtf8(
            Encoding.UTF8.GetBytes(legacyJson),
            DaemonJsonContext.Default.SuiteProfile);
        Assert.NotNull(legacy);
        Assert.Empty(legacy.WindowTriggerProcesses);
        ProfileValidationResult legacyVal = ProfileValidator.ValidateAndSanitize(legacy);
        Assert.True(legacyVal.IsValid, legacyVal.Error);
        Assert.Empty(legacyVal.SanitizedProfile!.WindowTriggerProcesses);

        // Opt-in windowTriggerProcesses intentionally overlaps managedProcesses (e.g. Overwolf.exe).
        var optInProfile = new SuiteProfile
        {
            Id = "window-optin",
            DisplayName = "Window Opt-In",
            TriggerProcesses = [new TriggerProcessSpec { ExecutableName = "Main.exe" }],
            WindowTriggerProcesses = ["Helper.exe"],
            ManagedServices = [],
            ManagedProcesses = [new ManagedProcessSpec { ExecutableName = "Helper.exe", RequireIoIdle = false }]
        };
        ProfileValidationResult optInVal = ProfileValidator.ValidateAndSanitize(optInProfile);
        Assert.True(optInVal.IsValid, optInVal.Error);
        Assert.Equal(["Helper.exe"], optInVal.SanitizedProfile!.WindowTriggerProcesses.ToArray());

        // Blank entry in windowTriggerProcesses must be rejected.
        var badProfile = optInProfile with { WindowTriggerProcesses = ["Helper.exe", "   "] };
        ProfileValidationResult badVal = ProfileValidator.ValidateAndSanitize(badProfile);
        Assert.False(badVal.IsValid);
        Assert.Null(badVal.SanitizedProfile);
    }

    [Fact]
    public void ProfileValidator_ValidatesOptionalRespawnGraceSecondsBounds_AndDefaultsOmittedTo15()
    {
        const string omittedJson = """
            {
              "id": "default-grace",
              "displayName": "Default Grace",
              "cooldownSeconds": 60,
              "triggerProcesses": ["App.exe"],
              "managedServices": [],
              "managedProcesses": [{ "executableName": "Helper.exe", "requireIoIdle": false }]
            }
            """;

        SuiteProfile? omitted = DaemonJsonContext.DeserializeUtf8(
            Encoding.UTF8.GetBytes(omittedJson),
            DaemonJsonContext.Default.SuiteProfile);
        Assert.NotNull(omitted);
        Assert.Null(omitted.RespawnGraceSeconds);
        ProfileValidationResult omittedVal = ProfileValidator.ValidateAndSanitize(omitted);
        Assert.True(omittedVal.IsValid, omittedVal.Error);
        SuiteProfile sanitizedOmitted = omittedVal.SanitizedProfile!;
        Assert.Null(sanitizedOmitted.RespawnGraceSeconds);

        var defaultSm = new ProfileStateMachine(
            sanitizedOmitted.Id,
            TimeSpan.FromSeconds(sanitizedOmitted.CooldownSeconds),
            respawnGraceDuration: sanitizedOmitted.RespawnGraceSeconds is int omittedGrace
                ? TimeSpan.FromSeconds(omittedGrace)
                : null);
        Assert.Equal(TimeSpan.FromSeconds(15), defaultSm.RespawnGraceDuration);

        const string customJson = """
            {
              "id": "custom-grace",
              "displayName": "Custom Grace",
              "cooldownSeconds": 45,
              "respawnGraceSeconds": 45,
              "triggerProcesses": ["App.exe"],
              "managedServices": [],
              "managedProcesses": [{ "executableName": "Helper.exe", "requireIoIdle": false }]
            }
            """;

        SuiteProfile? custom = DaemonJsonContext.DeserializeUtf8(
            Encoding.UTF8.GetBytes(customJson),
            DaemonJsonContext.Default.SuiteProfile);
        Assert.NotNull(custom);
        Assert.Equal(45, custom.RespawnGraceSeconds);
        ProfileValidationResult customVal = ProfileValidator.ValidateAndSanitize(custom);
        Assert.True(customVal.IsValid, customVal.Error);
        Assert.Equal(45, customVal.SanitizedProfile!.RespawnGraceSeconds);

        // Inclusive bounds: 5 and 300 are valid.
        Assert.True(ProfileValidator.ValidateAndSanitize(custom with { RespawnGraceSeconds = 5 }).IsValid);
        Assert.True(ProfileValidator.ValidateAndSanitize(custom with { RespawnGraceSeconds = 300 }).IsValid);

        // Out-of-range values (< 5 or > 300) MUST be rejected.
        foreach (int invalidGrace in new[] { -1, 0, 4, 301, 600 })
        {
            ProfileValidationResult invalidVal = ProfileValidator.ValidateAndSanitize(
                custom with { RespawnGraceSeconds = invalidGrace });
            Assert.False(invalidVal.IsValid, $"Expected respawnGraceSeconds={invalidGrace} to be rejected.");
            Assert.Null(invalidVal.SanitizedProfile);
            Assert.Contains("respawnGraceSeconds", invalidVal.Error, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ProfileValidator_AcceptsWindowTriggerOnlyProfile_AndRejectsZeroTriggersInBothLists()
    {
        var windowOnlyProfile = new SuiteProfile
        {
            Id = "window-only-app",
            DisplayName = "Window Only App",
            TriggerProcesses = [],
            WindowTriggerProcesses = ["CurseForge.exe", "Overwolf.exe"],
            ManagedServices = [new ManagedServiceSpec { Name = "OverwolfUpdater", StartOnWake = true }],
            ManagedProcesses = [new ManagedProcessSpec { ExecutableName = "Overwolf.exe", RequireIoIdle = false }]
        };

        ProfileValidationResult windowOnlyResult = ProfileValidator.ValidateAndSanitize(windowOnlyProfile);
        Assert.True(windowOnlyResult.IsValid, windowOnlyResult.Error);
        Assert.NotNull(windowOnlyResult.SanitizedProfile);
        Assert.Empty(windowOnlyResult.SanitizedProfile.TriggerProcesses);
        Assert.Equal(["CurseForge.exe", "Overwolf.exe"], windowOnlyResult.SanitizedProfile.WindowTriggerProcesses.ToArray());

        // Null triggerProcesses with non-empty windowTriggerProcesses is also sanitized cleanly.
        var nullTriggersWindowOnly = windowOnlyProfile with { TriggerProcesses = null! };
        ProfileValidationResult nullTriggersResult = ProfileValidator.ValidateAndSanitize(nullTriggersWindowOnly);
        Assert.True(nullTriggersResult.IsValid, nullTriggersResult.Error);
        Assert.NotNull(nullTriggersResult.SanitizedProfile);
        Assert.Empty(nullTriggersResult.SanitizedProfile.TriggerProcesses);

        // Zero triggers across BOTH triggerProcesses and windowTriggerProcesses MUST still be rejected.
        var emptyBoth = windowOnlyProfile with { TriggerProcesses = [], WindowTriggerProcesses = [] };
        ProfileValidationResult emptyBothResult = ProfileValidator.ValidateAndSanitize(emptyBoth);
        Assert.False(emptyBothResult.IsValid);
        Assert.Null(emptyBothResult.SanitizedProfile);

        var nullBoth = windowOnlyProfile with { TriggerProcesses = null!, WindowTriggerProcesses = [] };
        ProfileValidationResult nullBothResult = ProfileValidator.ValidateAndSanitize(nullBoth);
        Assert.False(nullBothResult.IsValid);
        Assert.Null(nullBothResult.SanitizedProfile);

        // Deny-listed managed services/processes are still blocked on window-trigger-only profiles.
        var withDenied = windowOnlyProfile with
        {
            ManagedServices = [new ManagedServiceSpec { Name = "vgc", StartOnWake = true }],
            ManagedProcesses = [new ManagedProcessSpec { ExecutableName = "BEService.exe", RequireIoIdle = false }]
        };
        ProfileValidationResult deniedResult = ProfileValidator.ValidateAndSanitize(withDenied);
        Assert.True(deniedResult.IsValid, deniedResult.Error);
        Assert.Equal(["vgc"], deniedResult.BlockedDeniedServices);
        Assert.Equal(["BEService.exe"], deniedResult.BlockedDeniedProcesses);
        Assert.Empty(deniedResult.SanitizedProfile!.ManagedServices);
        Assert.Empty(deniedResult.SanitizedProfile.ManagedProcesses);
    }

    [Fact]
    public void ProcessMatcher_PathContains_HandlesMatchMismatchAndInaccessibleFailSafe()
    {
        // Match (case-insensitive)
        Assert.True(ProcessMatcher.Matches(
            "node.exe",
            @"\Adobe\",
            "NODE.EXE",
            () => @"C:\Program Files (x86)\Common Files\adobe\Creative Cloud Libraries\libs\node.exe"));

        // Mismatch (unrelated node.exe)
        Assert.False(ProcessMatcher.Matches(
            "node.exe",
            @"\Adobe\",
            "node.exe",
            () => @"C:\Program Files\nodejs\node.exe"));

        // Inaccessible full path (null or empty) -> fail-safe skip
        Assert.False(ProcessMatcher.Matches(
            "Launcher.exe",
            @"\Rockstar Games\Launcher\",
            "Launcher.exe",
            () => null));

        Assert.False(ProcessMatcher.Matches(
            "Launcher.exe",
            @"\Rockstar Games\Launcher\",
            "Launcher.exe",
            () => string.Empty));

        // No pathContains -> does not even need to query full image path
        bool queried = false;
        Assert.True(ProcessMatcher.Matches(
            "EpicWebHelper.exe",
            null,
            "EpicWebHelper.exe",
            () =>
            {
                queried = true;
                return null;
            }));
        Assert.False(queried);
    }

    [Fact]
    public void ProcessSpecConverters_SupportBothStringAndObjectEntries_AndRejectMalformedJson()
    {
        const string mixedJson = """
            {
              "id": "mixed-spec",
              "displayName": "Mixed Spec",
              "defaultEnabled": false,
              "triggerProcesses": [
                "SimpleTrigger.exe",
                { "executableName": "Launcher.exe", "pathContains": "\\Rockstar Games\\Launcher\\" }
              ],
              "managedServices": [],
              "managedProcesses": [
                "SimpleHelper.exe",
                { "executableName": "node.exe", "requireIoIdle": true, "pathContains": "\\Adobe\\" }
              ]
            }
            """;

        SuiteProfile? parsed = DaemonJsonContext.DeserializeUtf8(
            Encoding.UTF8.GetBytes(mixedJson),
            DaemonJsonContext.Default.SuiteProfile);

        Assert.NotNull(parsed);
        Assert.False(parsed.DefaultEnabled);
        Assert.Equal(2, parsed.TriggerProcesses.Count);
        Assert.Equal("SimpleTrigger.exe", parsed.TriggerProcesses[0].ExecutableName);
        Assert.Null(parsed.TriggerProcesses[0].PathContains);
        Assert.Equal("Launcher.exe", parsed.TriggerProcesses[1].ExecutableName);
        Assert.Equal(@"\Rockstar Games\Launcher\", parsed.TriggerProcesses[1].PathContains);

        Assert.Equal(2, parsed.ManagedProcesses.Count);
        Assert.Equal("SimpleHelper.exe", parsed.ManagedProcesses[0].ExecutableName);
        Assert.False(parsed.ManagedProcesses[0].RequireIoIdle);
        Assert.Equal("node.exe", parsed.ManagedProcesses[1].ExecutableName);
        Assert.True(parsed.ManagedProcesses[1].RequireIoIdle);
        Assert.Equal(@"\Adobe\", parsed.ManagedProcesses[1].PathContains);

        const string badBoolJson = """
            {
              "id": "bad",
              "displayName": "Bad",
              "triggerProcesses": ["A.exe"],
              "managedServices": [],
              "managedProcesses": [{ "executableName": "B.exe", "requireIoIdle": "yes" }]
            }
            """;

        Assert.Throws<JsonException>(() =>
            DaemonJsonContext.DeserializeUtf8(Encoding.UTF8.GetBytes(badBoolJson), DaemonJsonContext.Default.SuiteProfile));
    }

    [Fact]
    public async Task SleepExecutor_StopsScmServicesFirst_ThenTerminatesProcessesInExactJsonOrder_WithPathFilter()
    {
        var profile = new SuiteProfile
        {
            Id = "ordering-test",
            DisplayName = "Ordering Test",
            TriggerProcesses = [new TriggerProcessSpec { ExecutableName = "MainApp.exe" }],
            ManagedServices =
            [
                new ManagedServiceSpec { Name = "SvcFirst", StartOnWake = true },
                new ManagedServiceSpec { Name = "SvcSecond", StartOnWake = false }
            ],
            ManagedProcesses =
            [
                new ManagedProcessSpec { ExecutableName = "Parent.exe", RequireIoIdle = true },
                new ManagedProcessSpec { ExecutableName = "ChildA.exe", RequireIoIdle = false },
                new ManagedProcessSpec { ExecutableName = "ChildB.exe", RequireIoIdle = false },
                new ManagedProcessSpec { ExecutableName = "node.exe", RequireIoIdle = false, PathContains = @"\Adobe\" }
            ]
        };

        var events = new List<string>();
        var fakeScm = new FakeServiceControlManager(events);
        fakeScm.Services["SvcFirst"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Automatic,
            DelayedAutostart: false,
            CurrentState: ServiceControlManager.ServiceRunning);
        fakeScm.Services["SvcSecond"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Manual,
            DelayedAutostart: false,
            CurrentState: ServiceControlManager.ServiceRunning);

        var baselineStore = new BaselineStore(_baselinePath);

        // Deliberately supply running processes in REVERSE order of JSON declaration
        // plus three node.exe instances: Adobe (match), user dev (mismatch), and inaccessible (null).
        var running = new Dictionary<uint, string>
        {
            [500] = "node.exe",
            [501] = "node.exe",
            [502] = "node.exe",
            [400] = "ChildB.exe",
            [300] = "ChildA.exe",
            [200] = "Parent.exe"
        };

        var paths = new Dictionary<uint, string?>
        {
            [500] = @"C:\Users\Dev\nodejs\node.exe",
            [501] = null,
            [502] = @"C:\Program Files\Common Files\Adobe\Creative Cloud\node.exe"
        };

        SleepExecutionResult result = await SleepExecutor.ExecuteAsync(
            profile: profile,
            dryRun: false,
            scm: fakeScm,
            baselineStore: baselineStore,
            getRunningProcesses: () => running,
            queryFullImagePath: pid => paths.GetValueOrDefault(pid),
            terminateProcess: (pid, exe, pathContains) =>
            {
                events.Add($"KILL:{exe}:{pid}");
                return new ProcessTerminationOutcome(Terminated: true, FreedBytes: 10UL * 1024 * 1024);
            },
            shouldContinue: () => true);

        Assert.Equal(4, result.TerminatedCount);
        Assert.Equal(40UL * 1024 * 1024, result.FreedBytes);

        // Verify strict SCM-before-process ordering AND exact parent-before-child JSON order
        Assert.Equal(
            [
                "SET:SvcFirst:Manual",
                "STOP:SvcFirst",
                "STOP:SvcSecond",
                "KILL:Parent.exe:200",
                "KILL:ChildA.exe:300",
                "KILL:ChildB.exe:400",
                "KILL:node.exe:502"
            ],
            events);

        // Unrelated node.exe (500) and inaccessible node.exe (501) must never be killed.
        Assert.DoesNotContain(events, e => e.EndsWith(":500", StringComparison.Ordinal));
        Assert.DoesNotContain(events, e => e.EndsWith(":501", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SleepExecutor_NeverModifiesDisabledServicesInScmOrBaseline_AndProtectsActiveServiceHostPid()
    {
        var baselineStore = new BaselineStore(_baselinePath);
        baselineStore.RecordIfAbsent("AlreadyDisabledInBaseline", ServiceStartMode.Disabled, originalDelayedAutostart: false);

        var profile = new SuiteProfile
        {
            Id = "safety-test",
            DisplayName = "Safety Test",
            TriggerProcesses = [new TriggerProcessSpec { ExecutableName = "App.exe" }],
            ManagedServices =
            [
                new ManagedServiceSpec { Name = "AlreadyDisabledInBaseline", StartOnWake = true },
                new ManagedServiceSpec { Name = "DisabledInScm", StartOnWake = true },
                new ManagedServiceSpec { Name = "StuckService", StartOnWake = true },
                new ManagedServiceSpec { Name = "StoppingLagService", StartOnWake = true }
            ],
            ManagedProcesses =
            [
                new ManagedProcessSpec { ExecutableName = "StuckHost.exe", RequireIoIdle = false },
                new ManagedProcessSpec { ExecutableName = "LaggingHost.exe", RequireIoIdle = false },
                new ManagedProcessSpec { ExecutableName = "NormalHelper.exe", RequireIoIdle = false }
            ]
        };

        var events = new List<string>();
        var fakeScm = new FakeServiceControlManager(events);
        fakeScm.Services["AlreadyDisabledInBaseline"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Automatic, // Even if SCM reports Automatic, baseline.json Disabled MUST prevent modification
            false,
            ServiceControlManager.ServiceRunning);
        fakeScm.Services["DisabledInScm"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Disabled,
            false,
            ServiceControlManager.ServiceStopped);
        fakeScm.Services["StuckService"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Manual,
            false,
            ServiceControlManager.ServiceRunning,
            ProcessId: 9001);
        fakeScm.StopOverride["StuckService"] = new ServiceOperationResult(ServiceOperationStatus.TimedOut);
        fakeScm.Services["StoppingLagService"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Manual,
            false,
            ServiceControlManager.ServiceRunning,
            ProcessId: 9003);

        var running = new Dictionary<uint, string>
        {
            [9001] = "StuckHost.exe",
            [9002] = "NormalHelper.exe",
            [9003] = "LaggingHost.exe"
        };

        SleepExecutionResult result = await SleepExecutor.ExecuteAsync(
            profile: profile,
            dryRun: false,
            scm: fakeScm,
            baselineStore: baselineStore,
            getRunningProcesses: () => running,
            queryFullImagePath: _ => null,
            terminateProcess: (pid, exe, _) =>
            {
                events.Add($"KILL:{exe}:{pid}");
                return new ProcessTerminationOutcome(Terminated: true, FreedBytes: 1024);
            },
            shouldContinue: () => true);

        Assert.Equal(1, result.TerminatedCount);
        Assert.Equal(["STOP:StuckService", "STOP:StoppingLagService", "KILL:NormalHelper.exe:9002"], events);
        Assert.DoesNotContain(events, e => e.Contains("AlreadyDisabledInBaseline", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(events, e => e.Contains("DisabledInScm", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(events, e => e.Contains("9001", StringComparison.Ordinal));
        Assert.DoesNotContain(events, e => e.Contains("9003", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BaselineRestorer_NeverModifiesServicesRecordedAsDisabledInBaseline()
    {
        var baselineStore = new BaselineStore(_baselinePath);
        baselineStore.RecordIfAbsent("UserDisabledSvc", ServiceStartMode.Disabled, originalDelayedAutostart: false);
        baselineStore.RecordIfAbsent("NormalAutoSvc", ServiceStartMode.Automatic, originalDelayedAutostart: false);

        var events = new List<string>();
        var fakeScm = new FakeServiceControlManager(events);
        fakeScm.Services["UserDisabledSvc"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Disabled,
            false,
            ServiceControlManager.ServiceStopped);
        fakeScm.Services["NormalAutoSvc"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Manual,
            false,
            ServiceControlManager.ServiceStopped);

        RestoreAllResult result = await BaselineRestorer.RestoreAllAsync(
            baselineStore,
            fakeScm,
            allowedServiceNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "UserDisabledSvc", "NormalAutoSvc" });

        Assert.Equal(1, result.RestoredServices);
        Assert.Equal(1, result.SkippedServices);
        Assert.Equal(0, result.FailedServices);
        Assert.Equal(["SET:NormalAutoSvc:Automatic", "START:NormalAutoSvc"], events);
    }

    [Fact]
    public void ProfileInstallationDetector_DetectsViaTriggerScmOrPaths_IncludingLocalSystemUserProfileFallback()
    {
        var profile = new SuiteProfile
        {
            Id = "curseforge-overwolf",
            DisplayName = "CurseForge / Overwolf",
            DefaultEnabled = false,
            DetectServices = ["OverwolfUpdater"],
            DetectPaths = [@"%LocalAppData%\Programs\CurseForge Windows"],
            TriggerProcesses = [new TriggerProcessSpec { ExecutableName = "CurseForge.exe" }],
            ManagedServices = [new ManagedServiceSpec { Name = "OverwolfUpdater", StartOnWake = false }],
            ManagedProcesses = [new ManagedProcessSpec { ExecutableName = "Overwolf.exe", RequireIoIdle = true }]
        };

        var emptyScm = new FakeServiceControlManager([]);

        // 1. Not installed when nothing matches
        Assert.False(ProfileInstallationDetector.IsInstalled(
            profile,
            emptyScm,
            hasRunningTriggerProcess: false,
            pathExists: _ => false,
            enumerateUserProfileDirectories: () => [@"C:\Users\Alice"]));

        // 2. Installed when running trigger exists
        Assert.True(ProfileInstallationDetector.IsInstalled(
            profile,
            emptyScm,
            hasRunningTriggerProcess: true,
            pathExists: _ => false,
            enumerateUserProfileDirectories: () => []));

        // 3. Installed when service exists in SCM (even if AccessDenied)
        var scmWithSvc = new FakeServiceControlManager([]);
        scmWithSvc.Services["OverwolfUpdater"] = new ServiceConfigInfo(
            ServiceOperationStatus.AccessDenied,
            ServiceStartMode.Unknown,
            false,
            0);
        Assert.True(ProfileInstallationDetector.IsInstalled(
            profile,
            scmWithSvc,
            hasRunningTriggerProcess: false,
            pathExists: _ => false,
            enumerateUserProfileDirectories: () => []));

        // 4. Installed via %LocalAppData% user profile directory fallback (LocalSystem scenario)
        Assert.True(ProfileInstallationDetector.IsInstalled(
            profile,
            emptyScm,
            hasRunningTriggerProcess: false,
            pathExists: p => p.Equals(@"C:\Users\Alice\AppData\Local\Programs\CurseForge Windows", StringComparison.OrdinalIgnoreCase),
            enumerateUserProfileDirectories: () => [@"C:\Users\Alice"]));
    }

    [Fact]
    public void StatusForm_HidesUninstalledProfilesByDefault_AndRevealsThemWhenChecked()
    {
        Exception? threadEx = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var form = new StatusForm(
                    onRefresh: () => { },
                    onSetEnabled: (_, _) => { },
                    onWake: _ => { },
                    onSleep: _ => { },
                    onRestoreAll: () => { });

                var snapshot = new ServiceStatusSnapshot
                {
                    DryRun = false,
                    ServerTimestampUtc = DateTimeOffset.UtcNow,
                    TotalRamSavedBytes = 96UL * 1024 * 1024,
                    Profiles =
                    [
                        new ProfileStatusDto
                        {
                            Id = "adobe-cc",
                            DisplayName = "Adobe Creative Cloud",
                            DefaultEnabled = true,
                            Enabled = true,
                            IsInstalled = true,
                            UiWarning = "Pauses Adobe background sync.",
                            State = "Sleeping",
                            RamSavedBytes = 96UL * 1024 * 1024
                        },
                        new ProfileStatusDto
                        {
                            Id = "gog-galaxy",
                            DisplayName = "GOG Galaxy",
                            DefaultEnabled = true,
                            Enabled = true,
                            IsInstalled = false,
                            UiWarning = "Cleanly stops GOG Galaxy services.",
                            State = "Sleeping"
                        }
                    ]
                };

                Assert.False(form.ShowUninstalledProfiles);

                form.UpdateView(serviceOnline: true, snapshot, "Connected.", busy: false);
                Assert.Equal(["adobe-cc"], form.GetVisibleProfileIds());
                Assert.Equal((true, true), form.GetActionButtonStates());

                form.ShowUninstalledProfiles = true;
                Assert.Equal(["adobe-cc", "gog-galaxy"], form.GetVisibleProfileIds());
                Assert.Equal((true, true), form.GetActionButtonStates());
                Assert.False(form.IsHorizontalScrollBarVisible);

                form.ShowUninstalledProfiles = false;
                Assert.Equal(["adobe-cc"], form.GetVisibleProfileIds());
                Assert.False(form.IsHorizontalScrollBarVisible);

                // Verify toggling ShowUninstalledProfiles refreshes Wake/Sleep buttons when 0 apps are installed.
                var onlyUninstalled = snapshot with
                {
                    Profiles = [snapshot.Profiles[1]]
                };
                form.UpdateView(serviceOnline: true, onlyUninstalled, "Connected.", busy: false);
                Assert.Empty(form.GetVisibleProfileIds());
                Assert.Equal((false, false), form.GetActionButtonStates());

                form.ShowUninstalledProfiles = true;
                Assert.Equal(["gog-galaxy"], form.GetVisibleProfileIds());
                Assert.Equal((true, true), form.GetActionButtonStates());

                form.ShowUninstalledProfiles = false;
                Assert.Empty(form.GetVisibleProfileIds());
                Assert.Equal((false, false), form.GetActionButtonStates());
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(threadEx);
    }

    [Fact]
    public async Task SleepExecutor_SkipsAutoSleep_WhenProfileIsNotInstalled_ButAllowsExplicitManualSleep()
    {
        var profile = new SuiteProfile
        {
            Id = "uninstalled-test",
            DisplayName = "Uninstalled Test",
            TriggerProcesses = [new TriggerProcessSpec { ExecutableName = "GhostApp.exe" }],
            ManagedServices = [new ManagedServiceSpec { Name = "GhostSvc", StartOnWake = true }],
            ManagedProcesses = [new ManagedProcessSpec { ExecutableName = "GhostHelper.exe", RequireIoIdle = false }]
        };

        var events = new List<string>();
        var fakeScm = new FakeServiceControlManager(events);
        fakeScm.Services["GhostSvc"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Automatic,
            false,
            ServiceControlManager.ServiceRunning);

        var baselineStore = new BaselineStore(_baselinePath);
        var running = new Dictionary<uint, string> { [700] = "GhostHelper.exe" };

        // Auto-sleep when isInstalled == false MUST skip without touching SCM or terminating any process.
        SleepExecutionResult autoResult = await SleepExecutor.ExecuteAsync(
            profile: profile,
            dryRun: false,
            scm: fakeScm,
            baselineStore: baselineStore,
            getRunningProcesses: () => running,
            queryFullImagePath: _ => null,
            terminateProcess: (pid, exe, _) =>
            {
                events.Add($"KILL:{exe}:{pid}");
                return new ProcessTerminationOutcome(Terminated: true, FreedBytes: 50UL * 1024 * 1024);
            },
            shouldContinue: () => true,
            isInstalled: false,
            isManual: false);

        Assert.Equal(0, autoResult.TerminatedCount);
        Assert.Equal(0UL, autoResult.FreedBytes);
        Assert.Empty(events);

        // Explicit manual sleep (isManual: true) is still permitted when user explicitly triggers it.
        SleepExecutionResult manualResult = await SleepExecutor.ExecuteAsync(
            profile: profile,
            dryRun: false,
            scm: fakeScm,
            baselineStore: baselineStore,
            getRunningProcesses: () => running,
            queryFullImagePath: _ => null,
            terminateProcess: (pid, exe, _) =>
            {
                events.Add($"KILL:{exe}:{pid}");
                return new ProcessTerminationOutcome(Terminated: true, FreedBytes: 50UL * 1024 * 1024);
            },
            shouldContinue: () => true,
            isInstalled: false,
            isManual: true);

        Assert.Equal(1, manualResult.TerminatedCount);
        Assert.Equal(50UL * 1024 * 1024, manualResult.FreedBytes);
        Assert.Contains("KILL:GhostHelper.exe:700", events);
    }

    [Fact]
    public async Task SleepExecutor_CountsDedicatedStoppedServiceWorkingSet_ExcludesSvchostSharedAndUnstoppedServices()
    {
        const ulong mb = 1024UL * 1024UL;
        var profile = new SuiteProfile
        {
            Id = "svc-ram-test",
            DisplayName = "Service RAM Test",
            TriggerProcesses = [new TriggerProcessSpec { ExecutableName = "MainApp.exe" }],
            ManagedServices =
            [
                new ManagedServiceSpec { Name = "DedicatedRunningSvc", StartOnWake = true },
                new ManagedServiceSpec { Name = "SharedFlagSvc", StartOnWake = true },
                new ManagedServiceSpec { Name = "SvchostPathSvc", StartOnWake = true },
                new ManagedServiceSpec { Name = "TimedOutSvc", StartOnWake = true },
                new ManagedServiceSpec { Name = "AlreadyStoppedSvc", StartOnWake = true },
                new ManagedServiceSpec { Name = "UnknownPathSvc", StartOnWake = true }
            ],
            ManagedProcesses =
            [
                new ManagedProcessSpec { ExecutableName = "Helper.exe", RequireIoIdle = false }
            ]
        };

        var events = new List<string>();
        var fakeScm = new FakeServiceControlManager(events);
        fakeScm.Services["DedicatedRunningSvc"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Automatic,
            DelayedAutostart: false,
            CurrentState: ServiceControlManager.ServiceRunning,
            ProcessId: 8100,
            IsSharedServiceProcess: false);
        fakeScm.Services["SharedFlagSvc"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Automatic,
            DelayedAutostart: false,
            CurrentState: ServiceControlManager.ServiceRunning,
            ProcessId: 8200,
            IsSharedServiceProcess: true);
        fakeScm.Services["SvchostPathSvc"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Automatic,
            DelayedAutostart: false,
            CurrentState: ServiceControlManager.ServiceRunning,
            ProcessId: 8300,
            IsSharedServiceProcess: false);
        fakeScm.Services["TimedOutSvc"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Manual,
            DelayedAutostart: false,
            CurrentState: ServiceControlManager.ServiceRunning,
            ProcessId: 8400,
            IsSharedServiceProcess: false);
        fakeScm.StopOverride["TimedOutSvc"] = new ServiceOperationResult(ServiceOperationStatus.TimedOut);
        fakeScm.Services["AlreadyStoppedSvc"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Manual,
            DelayedAutostart: false,
            CurrentState: ServiceControlManager.ServiceRunning,
            ProcessId: 8500,
            IsSharedServiceProcess: false);
        fakeScm.StopOverride["AlreadyStoppedSvc"] = new ServiceOperationResult(ServiceOperationStatus.AlreadyInDesiredState);
        fakeScm.Services["UnknownPathSvc"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Manual,
            DelayedAutostart: false,
            CurrentState: ServiceControlManager.ServiceRunning,
            ProcessId: 8600,
            IsSharedServiceProcess: false);

        var paths = new Dictionary<uint, string?>
        {
            [8100] = @"C:\Program Files\EA\EABackgroundService.exe",
            [8200] = @"C:\Program Files\SharedHost\CustomHost.exe",
            [8300] = @"C:\Windows\System32\svchost.exe",
            [8400] = @"C:\Program Files\Vendor\StuckSvc.exe",
            [8500] = @"C:\Program Files\Vendor\AlreadyStopped.exe",
            [8600] = null
        };

        var workingSets = new Dictionary<uint, ulong>
        {
            [8100] = 64UL * mb,
            [8200] = 90UL * mb,
            [8300] = 110UL * mb,
            [8400] = 80UL * mb,
            [8500] = 45UL * mb,
            [8600] = 30UL * mb
        };

        var running = new Dictionary<uint, string>
        {
            [9100] = "Helper.exe"
        };

        var baselineStore = new BaselineStore(_baselinePath);

        SleepExecutionResult result = await SleepExecutor.ExecuteAsync(
            profile: profile,
            dryRun: false,
            scm: fakeScm,
            baselineStore: baselineStore,
            getRunningProcesses: () => running,
            queryFullImagePath: pid => paths.GetValueOrDefault(pid),
            terminateProcess: (pid, exe, _) =>
            {
                events.Add($"KILL:{exe}:{pid}");
                return new ProcessTerminationOutcome(Terminated: true, FreedBytes: 36UL * mb);
            },
            shouldContinue: () => true,
            queryServiceWorkingSetBytes: pid =>
            {
                events.Add($"QUERY_WS:{pid}");
                return workingSets.GetValueOrDefault(pid);
            });

        // Only DedicatedRunningSvc (64 MB) + Helper.exe (36 MB) = 100 MB.
        // SharedFlagSvc, SvchostPathSvc, TimedOutSvc, AlreadyStoppedSvc, and UnknownPathSvc MUST NOT be counted.
        Assert.Equal(1, result.TerminatedCount);
        Assert.Equal(100UL * mb, result.FreedBytes);

        // Working set of DedicatedRunningSvc (8100) MUST be sampled strictly BEFORE StopServiceAsync runs.
        int queryIdx = events.IndexOf("QUERY_WS:8100");
        int stopIdx = events.IndexOf("STOP:DedicatedRunningSvc");
        Assert.True(queryIdx >= 0 && stopIdx > queryIdx, $"Expected QUERY_WS:8100 before STOP:DedicatedRunningSvc; events={string.Join(", ", events)}");
        Assert.DoesNotContain("QUERY_WS:8200", events);
        Assert.DoesNotContain("QUERY_WS:8300", events);
        Assert.DoesNotContain("QUERY_WS:8600", events);
    }

    [Fact]
    public async Task SleepExecutor_DefaultServiceMemoryQuery_ReportsPrivateWorkingSetAndLogsPrivateWsLabel()
    {
        var profile = new SuiteProfile
        {
            Id = "svc-private-ws-default",
            DisplayName = "Service Private WS Test",
            TriggerProcesses = [new TriggerProcessSpec { ExecutableName = "MainApp.exe" }],
            ManagedServices = [new ManagedServiceSpec { Name = "DedicatedSvc", StartOnWake = true }],
            ManagedProcesses = []
        };

        var events = new List<string>();
        var logs = new List<string>();
        var fakeScm = new FakeServiceControlManager(events);
        uint currentPid = (uint)Environment.ProcessId;
        fakeScm.Services["DedicatedSvc"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Manual,
            DelayedAutostart: false,
            CurrentState: ServiceControlManager.ServiceRunning,
            ProcessId: currentPid,
            IsSharedServiceProcess: false);

        var baselineStore = new BaselineStore(_baselinePath);

        SleepExecutionResult result = await SleepExecutor.ExecuteAsync(
            profile: profile,
            dryRun: false,
            scm: fakeScm,
            baselineStore: baselineStore,
            getRunningProcesses: () => new Dictionary<uint, string>(),
            queryFullImagePath: _ => @"C:\Program Files\Vendor\DedicatedSvc.exe",
            terminateProcess: (_, _, _) => new ProcessTerminationOutcome(false, 0),
            shouldContinue: () => true,
            logInfo: msg => logs.Add(msg));

        using System.Diagnostics.Process current = System.Diagnostics.Process.GetCurrentProcess();
        current.Refresh();
        ulong totalWorkingSet = (ulong)current.WorkingSet64;

        Assert.True(result.FreedBytes > 0, "Expected default service memory query to return non-zero PrivateWS.");
        Assert.True(
            result.FreedBytes < totalWorkingSet,
            $"Expected service PrivateWS ({result.FreedBytes}) to be strictly less than total WorkingSet ({totalWorkingSet}).");
        Assert.Contains(logs, l => l.Contains("PrivateWS=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SleeperWorker_NotInstalledProfileSkippedOnAutoSleep_AndRamTotalsCountOnlySleepingProfiles()
    {
        string profilesDir = Path.Combine(_tempDir, "profiles");
        Directory.CreateDirectory(profilesDir);

        File.WriteAllText(
            Path.Combine(profilesDir, "installed-app.json"),
            """
            {
              "id": "installed-app",
              "displayName": "Installed App",
              "defaultEnabled": true,
              "cooldownSeconds": 60,
              "uiWarning": "Test installed profile.",
              "detectServices": ["InstalledSvc"],
              "detectPaths": [],
              "triggerProcesses": ["InstalledMain.exe"],
              "managedServices": [{ "name": "InstalledSvc", "startOnWake": true }],
              "managedProcesses": [{ "executableName": "InstalledHelper.exe", "requireIoIdle": false }]
            }
            """);

        File.WriteAllText(
            Path.Combine(profilesDir, "uninstalled-app.json"),
            """
            {
              "id": "uninstalled-app",
              "displayName": "Uninstalled App",
              "defaultEnabled": true,
              "cooldownSeconds": 60,
              "uiWarning": "Test uninstalled profile.",
              "detectServices": ["MissingSvc"],
              "detectPaths": ["Z:\\NonExistent\\DaemonSleeperTestPath"],
              "triggerProcesses": ["MissingMain.exe"],
              "managedServices": [{ "name": "MissingSvc", "startOnWake": false }],
              "managedProcesses": [{ "executableName": "MissingHelper.exe", "requireIoIdle": false }]
            }
            """);

        var events = new List<string>();
        var fakeScm = new FakeServiceControlManager(events);
        fakeScm.Services["InstalledSvc"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Automatic,
            false,
            ServiceControlManager.ServiceRunning);

        var baselineStore = new BaselineStore(_baselinePath);
        var settingsStore = new SettingsStore(Path.Combine(_tempDir, "settings.json"));
        using var etw = new EtwProcessWatcher();
        using var lifetime = new FakeHostApplicationLifetime();

        var runningProcesses = new Dictionary<uint, string>
        {
            [101] = "InstalledHelper.exe",
            [202] = "MissingHelper.exe"
        };
        ulong nextTerminatedBytes = 128UL * 1024 * 1024;

        using var worker = new SleeperWorker(
            new SleeperOptions(DryRun: false, ConsoleMode: true, ProfilesDirectory: profilesDir),
            baselineStore,
            settingsStore,
            fakeScm,
            new IoGuard(),
            etw,
            lifetime,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SleeperWorker>.Instance,
            getRunningProcesses: () => new Dictionary<uint, string>(runningProcesses),
            terminateProcess: (pid, exe, _) =>
            {
                events.Add($"KILL:{exe}:{pid}");
                return new ProcessTerminationOutcome(Terminated: true, FreedBytes: nextTerminatedBytes);
            });

        worker.LoadProfiles();

        // Startup snapshot has background helper processes for BOTH profiles (no triggers running).
        worker.InitializeProfilesFromSnapshot(runningProcesses);

        ServiceStatusSnapshot initial = worker.GetStatusSnapshot();
        ProfileStatusDto installedDto = Assert.Single(initial.Profiles, p => p.Id == "installed-app");
        ProfileStatusDto uninstalledDto = Assert.Single(initial.Profiles, p => p.Id == "uninstalled-app");

        Assert.True(installedDto.IsInstalled);
        Assert.Equal("Cooldown", installedDto.State);
        Assert.Equal(0UL, installedDto.RamSavedBytes);

        // Uninstalled profile MUST NOT enter Cooldown or schedule auto-sleep on startup!
        Assert.False(uninstalledDto.IsInstalled);
        Assert.Equal("Sleeping", uninstalledDto.State);
        Assert.Equal(0UL, uninstalledDto.RamSavedBytes);

        // ETW managed-process events for the uninstalled profile must be ignored (no Cooldown, no LoopBroken, no kills).
        for (uint pid = 300; pid < 305; pid++)
        {
            worker.OnProcessStarted(pid, "MissingHelper.exe");
        }

        ServiceStatusSnapshot afterUninstalledEtw = worker.GetStatusSnapshot();
        ProfileStatusDto uninstalledAfter = Assert.Single(afterUninstalledEtw.Profiles, p => p.Id == "uninstalled-app");
        Assert.Equal("Sleeping", uninstalledAfter.State);
        Assert.Equal(0UL, uninstalledAfter.RamSavedBytes);
        Assert.DoesNotContain(events, e => e.Contains("Missing", StringComparison.OrdinalIgnoreCase));

        // Cooldown expires for installed-app -> real auto-sleep pass frees 128 MB while Sleeping.
        DateTimeOffset afterCooldown1 = DateTimeOffset.UtcNow.AddSeconds(65);
        worker.TickProfiles(afterCooldown1, CancellationToken.None);
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(5));

        ServiceStatusSnapshot whileSleeping = worker.GetStatusSnapshot();
        Assert.Equal("Sleeping", Assert.Single(whileSleeping.Profiles, p => p.Id == "installed-app").State);
        Assert.Equal(128UL * 1024 * 1024, whileSleeping.TotalRamSavedBytes);
        Assert.Equal(128UL * 1024 * 1024, Assert.Single(whileSleeping.Profiles, p => p.Id == "installed-app").RamSavedBytes);
        Assert.DoesNotContain(events, e => e.Contains("Missing", StringComparison.OrdinalIgnoreCase));

        // Respawn of InstalledHelper.exe -> transitions Sleeping -> Cooldown -> RamSavedBytes MUST immediately reset to 0!
        worker.OnProcessStarted(401, "InstalledHelper.exe");
        ServiceStatusSnapshot duringCooldown = worker.GetStatusSnapshot();
        Assert.Equal("Cooldown", Assert.Single(duringCooldown.Profiles, p => p.Id == "installed-app").State);
        Assert.Equal(0UL, Assert.Single(duringCooldown.Profiles, p => p.Id == "installed-app").RamSavedBytes);
        Assert.Equal(0UL, duringCooldown.TotalRamSavedBytes);

        // Second sleep pass frees 64 MB -> must replace (64 MB), NOT accumulate (192 MB).
        nextTerminatedBytes = 64UL * 1024 * 1024;
        worker.TickProfiles(DateTimeOffset.UtcNow.AddSeconds(65), CancellationToken.None);
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(5));
        ServiceStatusSnapshot afterSecondSleep = worker.GetStatusSnapshot();
        Assert.Equal(64UL * 1024 * 1024, afterSecondSleep.TotalRamSavedBytes);
        Assert.Equal(64UL * 1024 * 1024, Assert.Single(afterSecondSleep.Profiles, p => p.Id == "installed-app").RamSavedBytes);

        // Manual Wake -> resets RamSavedBytes to 0 immediately.
        IpcResponse wakeResp = await worker.ManualWakeAsync("installed-app", CancellationToken.None);
        Assert.True(wakeResp.Ok);
        Assert.Equal("Awake", Assert.Single(wakeResp.Status!.Profiles, p => p.Id == "installed-app").State);
        Assert.Equal(0UL, Assert.Single(wakeResp.Status.Profiles, p => p.Id == "installed-app").RamSavedBytes);
        Assert.Equal(0UL, wakeResp.Status.TotalRamSavedBytes);

        // Manual Sleep (90 MB) followed by SetProfileEnabled(false) -> resets RamSavedBytes to 0.
        nextTerminatedBytes = 90UL * 1024 * 1024;
        IpcResponse sleepResp = await worker.ManualSleepAsync("installed-app", CancellationToken.None);
        Assert.True(sleepResp.Ok);
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(5));
        Assert.Equal(90UL * 1024 * 1024, worker.GetStatusSnapshot().TotalRamSavedBytes);

        IpcResponse disableResp = await worker.SetProfileEnabledAsync("installed-app", enabled: false, CancellationToken.None);
        Assert.True(disableResp.Ok);
        Assert.Equal("Disabled", Assert.Single(disableResp.Status!.Profiles, p => p.Id == "installed-app").State);
        Assert.Equal(0UL, Assert.Single(disableResp.Status.Profiles, p => p.Id == "installed-app").RamSavedBytes);
        Assert.Equal(0UL, disableResp.Status.TotalRamSavedBytes);

        // Re-enable, sleep again (75 MB), then Restore All -> disables all profiles and resets RamSavedBytes to 0.
        IpcResponse reEnableResp = await worker.SetProfileEnabledAsync("installed-app", enabled: true, CancellationToken.None);
        Assert.True(reEnableResp.Ok);
        nextTerminatedBytes = 75UL * 1024 * 1024;
        IpcResponse sleepAgainResp = await worker.ManualSleepAsync("installed-app", CancellationToken.None);
        Assert.True(sleepAgainResp.Ok);
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(5));
        Assert.Equal(75UL * 1024 * 1024, worker.GetStatusSnapshot().TotalRamSavedBytes);

        IpcResponse restoreResp = await worker.RestoreAllInPlaceAsync(CancellationToken.None);
        Assert.True(restoreResp.Ok);
        Assert.Equal("Disabled", Assert.Single(restoreResp.Status!.Profiles, p => p.Id == "installed-app").State);
        Assert.Equal(0UL, Assert.Single(restoreResp.Status.Profiles, p => p.Id == "installed-app").RamSavedBytes);
        Assert.Equal(0UL, restoreResp.Status.TotalRamSavedBytes);
    }

    [Fact]
    public void UiDisplayHelpers_MapsWireStatesToClearUserFacingLabelsAndSubtexts()
    {
        static ProfileStatusDto Make(string state, bool enabled = true, bool installed = true, int cooldown = 0, ulong ram = 0) => new()
        {
            Id = "test",
            DisplayName = "Test App",
            Enabled = enabled,
            IsInstalled = installed,
            State = state,
            CooldownRemainingSeconds = cooldown,
            RamSavedBytes = ram
        };

        Assert.Equal("Sleeping in 15s", UiDisplayHelpers.FormatProfileState(Make("Cooldown", cooldown: 15)));
        Assert.Equal("Waiting for I/O...", UiDisplayHelpers.FormatProfileState(Make("SyncDeferred")));
        Assert.Equal("App still busy", UiDisplayHelpers.FormatProfileSubtext(Make("SyncDeferred")));
        Assert.Equal("Skipped (busy >10m)", UiDisplayHelpers.FormatProfileState(Make("SyncDeferredTimeout")));
        Assert.Equal("Paused (respawn loop)", UiDisplayHelpers.FormatProfileState(Make("LoopBroken")));
        Assert.Equal("Active", UiDisplayHelpers.FormatProfileState(Make("Awake")));
        Assert.Equal("Active", UiDisplayHelpers.FormatProfileState(Make("Active")));
        Assert.Equal("Sleeping", UiDisplayHelpers.FormatProfileState(Make("Sleeping")));
        Assert.Equal("Disabled", UiDisplayHelpers.FormatProfileState(Make("Disabled", enabled: false)));

        Assert.Equal("128.0 MB saved", UiDisplayHelpers.FormatProfileSubtext(Make("Sleeping", ram: 128UL * 1024 * 1024)));
        Assert.Equal("0.0 MB saved", UiDisplayHelpers.FormatProfileSubtext(Make("Sleeping", ram: 0)));
        Assert.Equal("Not Installed", UiDisplayHelpers.FormatProfileSubtext(Make("Sleeping", installed: false)));
    }

    [Fact]
    public async Task SleeperWorker_ManualSleep_SkipsCooldownImmediately_AndRejectsActiveTriggerClearly()
    {
        string profilesDir = Path.Combine(_tempDir, "profiles_manual");
        Directory.CreateDirectory(profilesDir);

        File.WriteAllText(
            Path.Combine(profilesDir, "suite-a.json"),
            """
            {
              "id": "suite-a",
              "displayName": "Suite Alpha",
              "defaultEnabled": true,
              "cooldownSeconds": 60,
              "uiWarning": "Test profile.",
              "detectServices": ["AlphaSvc"],
              "detectPaths": [],
              "triggerProcesses": ["AlphaMain.exe"],
              "managedServices": [{ "name": "AlphaSvc", "startOnWake": true }],
              "managedProcesses": [{ "executableName": "AlphaHelper.exe", "requireIoIdle": false }]
            }
            """);

        var events = new List<string>();
        var fakeScm = new FakeServiceControlManager(events);
        fakeScm.Services["AlphaSvc"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Automatic,
            DelayedAutostart: false,
            CurrentState: ServiceControlManager.ServiceRunning);

        var runningProcesses = new Dictionary<uint, string>
        {
            [501] = "AlphaHelper.exe"
        };

        var baselineStore = new BaselineStore(_baselinePath);
        var settingsStore = new SettingsStore(Path.Combine(_tempDir, "settings_manual.json"));
        using var etw = new EtwProcessWatcher();
        using var lifetime = new FakeHostApplicationLifetime();

        using var worker = new SleeperWorker(
            new SleeperOptions(DryRun: false, ConsoleMode: true, ProfilesDirectory: profilesDir),
            baselineStore,
            settingsStore,
            fakeScm,
            new IoGuard(),
            etw,
            lifetime,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SleeperWorker>.Instance,
            getRunningProcesses: () => new Dictionary<uint, string>(runningProcesses),
            terminateProcess: (pid, exe, _) =>
            {
                events.Add($"KILL:{exe}:{pid}");
                return new ProcessTerminationOutcome(Terminated: true, FreedBytes: 96UL * 1024 * 1024);
            });

        worker.LoadProfiles();
        worker.InitializeProfilesFromSnapshot(runningProcesses);

        // Profile starts in 60s Cooldown because AlphaHelper.exe is running with no trigger.
        ProfileStatusDto beforeManual = Assert.Single(worker.GetStatusSnapshot().Profiles);
        Assert.Equal("Cooldown", beforeManual.State);
        Assert.True(beforeManual.CooldownRemainingSeconds > 0);

        // Manual sleep MUST bypass the 60s cooldown and execute immediately before returning.
        IpcResponse manualResp = await worker.ManualSleepAsync("suite-a", CancellationToken.None);
        Assert.True(manualResp.Ok);
        Assert.NotNull(manualResp.Status);
        ProfileStatusDto afterManual = Assert.Single(manualResp.Status.Profiles);
        Assert.Equal("Sleeping", afterManual.State);
        Assert.Equal(0, afterManual.CooldownRemainingSeconds);
        Assert.Equal(96UL * 1024 * 1024, afterManual.RamSavedBytes);
        Assert.Contains("STOP:AlphaSvc", events);
        Assert.Contains("KILL:AlphaHelper.exe:501", events);

        // When trigger process is running, manual sleep MUST refuse clearly and never kill the trigger.
        runningProcesses[601] = "AlphaMain.exe";
        worker.OnProcessStarted(601, "AlphaMain.exe");
        events.Clear();

        IpcResponse blockedResp = await worker.ManualSleepAsync("suite-a", CancellationToken.None);
        Assert.False(blockedResp.Ok);
        Assert.Equal("Close Suite Alpha first before sleeping.", blockedResp.Error);
        Assert.Empty(events);
        Assert.Equal("Awake", Assert.Single(blockedResp.Status!.Profiles).State);
    }

    [Fact]
    public async Task SleeperWorker_ManualSleep_RespectsIoGuardOnlyWhenGuardedProcessIsRunning()
    {
        string profilesDir = Path.Combine(_tempDir, "profiles_ioguard_manual");
        Directory.CreateDirectory(profilesDir);

        File.WriteAllText(
            Path.Combine(profilesDir, "suite-io.json"),
            """
            {
              "id": "suite-io",
              "displayName": "Suite IO",
              "defaultEnabled": true,
              "cooldownSeconds": 60,
              "uiWarning": "Test IO-guarded profile.",
              "detectServices": ["IoSvc"],
              "detectPaths": [],
              "triggerProcesses": ["IoMain.exe"],
              "managedServices": [{ "name": "IoSvc", "startOnWake": true }],
              "managedProcesses": [
                { "executableName": "IoSync.exe", "requireIoIdle": true },
                { "executableName": "IoHelper.exe", "requireIoIdle": false }
              ]
            }
            """);

        var events = new List<string>();
        var fakeScm = new FakeServiceControlManager(events);
        fakeScm.Services["IoSvc"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Automatic,
            DelayedAutostart: false,
            CurrentState: ServiceControlManager.ServiceRunning);

        // Start with only non-guarded IoHelper.exe running (IoSync.exe NOT running).
        var runningProcesses = new Dictionary<uint, string>
        {
            [701] = "IoHelper.exe"
        };

        var baselineStore = new BaselineStore(_baselinePath);
        var settingsStore = new SettingsStore(Path.Combine(_tempDir, "settings_ioguard_manual.json"));
        using var etw = new EtwProcessWatcher();
        using var lifetime = new FakeHostApplicationLifetime();

        // IoGuard sampler reports active I/O if IoSync.exe is running so SyncDeferred stays observable briefly.
        ulong ioBytes = 0;
        var ioGuard = new IoGuard(
            timeProvider: TimeProvider.System,
            sampleWindow: TimeSpan.FromMilliseconds(200),
            hardDeferralCap: TimeSpan.FromSeconds(5),
            sampler: _ =>
            {
                ioBytes += 500_000;
                return new IoReadSample(Exists: true, AccessDenied: false, TotalTransferBytes: ioBytes);
            });

        using var worker = new SleeperWorker(
            new SleeperOptions(DryRun: false, ConsoleMode: true, ProfilesDirectory: profilesDir),
            baselineStore,
            settingsStore,
            fakeScm,
            ioGuard,
            etw,
            lifetime,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SleeperWorker>.Instance,
            getRunningProcesses: () => new Dictionary<uint, string>(runningProcesses),
            terminateProcess: (pid, exe, _) =>
            {
                events.Add($"KILL:{exe}:{pid}");
                return new ProcessTerminationOutcome(Terminated: true, FreedBytes: 32UL * 1024 * 1024);
            });

        worker.LoadProfiles();
        worker.InitializeProfilesFromSnapshot(runningProcesses);

        // 1. IoSync.exe absent -> ManualSleep skips IoGuard and sleeps immediately!
        IpcResponse immediateResp = await worker.ManualSleepAsync("suite-io", CancellationToken.None);
        Assert.True(immediateResp.Ok);
        Assert.Equal("Sleeping", Assert.Single(immediateResp.Status!.Profiles).State);
        Assert.Equal(32UL * 1024 * 1024, Assert.Single(immediateResp.Status.Profiles).RamSavedBytes);
        Assert.Contains("KILL:IoHelper.exe:701", events);

        // 2. IoSync.exe running -> ManualSleep skips cooldown and enters SyncDeferred (IoGuard)!
        runningProcesses[702] = "IoSync.exe";
        IpcResponse deferredResp = await worker.ManualSleepAsync("suite-io", CancellationToken.None);
        Assert.True(deferredResp.Ok);
        Assert.Equal("SyncDeferred", Assert.Single(deferredResp.Status!.Profiles).State);

        await worker.DrainProfilesAsync(cancelFirst: true, TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task SleeperWorker_RespawnGraceWindow_ProtectsLaunchingAppAndWakesServices()
    {
        string profilesDir = Path.Combine(_tempDir, "profiles_grace");
        Directory.CreateDirectory(profilesDir);

        File.WriteAllText(
            Path.Combine(profilesDir, "launch-app.json"),
            """
            {
              "id": "launch-app",
              "displayName": "Launch App",
              "defaultEnabled": true,
              "cooldownSeconds": 60,
              "uiWarning": "Test profile.",
              "detectServices": ["LaunchSvc"],
              "detectPaths": [],
              "triggerProcesses": ["MainApp.exe"],
              "managedServices": [{ "name": "LaunchSvc", "startOnWake": true }],
              "managedProcesses": [{ "executableName": "HelperBoot.exe", "requireIoIdle": false }]
            }
            """);

        var events = new List<string>();
        var fakeScm = new FakeServiceControlManager(events);
        fakeScm.Services["LaunchSvc"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Manual,
            DelayedAutostart: false,
            CurrentState: ServiceControlManager.ServiceStopped);

        var runningProcesses = new Dictionary<uint, string>();
        var baselineStore = new BaselineStore(_baselinePath);
        var settingsStore = new SettingsStore(Path.Combine(_tempDir, "settings_grace.json"));
        using var etw = new EtwProcessWatcher();
        using var lifetime = new FakeHostApplicationLifetime();

        using var worker = new SleeperWorker(
            new SleeperOptions(DryRun: false, ConsoleMode: true, ProfilesDirectory: profilesDir),
            baselineStore,
            settingsStore,
            fakeScm,
            new IoGuard(),
            etw,
            lifetime,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SleeperWorker>.Instance,
            getRunningProcesses: () => new Dictionary<uint, string>(runningProcesses),
            terminateProcess: (pid, exe, _) =>
            {
                events.Add($"KILL:{exe}:{pid}");
                return new ProcessTerminationOutcome(Terminated: true, FreedBytes: 1024);
            });

        worker.LoadProfiles();
        worker.InitializeProfilesFromSnapshot(runningProcesses);
        Assert.Equal("Sleeping", Assert.Single(worker.GetStatusSnapshot().Profiles).State);

        // Helper boots while Sleeping -> enters 15s grace (NOT immediate kill).
        runningProcesses[801] = "HelperBoot.exe";
        worker.OnProcessStarted(801, "HelperBoot.exe");
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));

        ProfileStatusDto inGrace = Assert.Single(worker.GetStatusSnapshot().Profiles);
        Assert.Equal("Cooldown", inGrace.State);
        Assert.InRange(inGrace.CooldownRemainingSeconds, 1, 15);
        Assert.DoesNotContain(events, e => e.StartsWith("KILL:", StringComparison.Ordinal));

        // Main trigger starts during grace -> cancels grace, transitions to Awake, wakes LaunchSvc!
        runningProcesses[802] = "MainApp.exe";
        worker.OnProcessStarted(802, "MainApp.exe");
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));

        Assert.Equal("Awake", Assert.Single(worker.GetStatusSnapshot().Profiles).State);
        Assert.Contains("START:LaunchSvc", events);
        Assert.DoesNotContain(events, e => e.StartsWith("KILL:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SleeperWorker_WakeOnActivation_StartsManualServicesFromCooldownSyncDeferredLoopBrokenAndAwake_NeverStartsDisabled()
    {
        string profilesDir = Path.Combine(_tempDir, "profiles_wake");
        Directory.CreateDirectory(profilesDir);

        File.WriteAllText(
            Path.Combine(profilesDir, "wake-app.json"),
            """
            {
              "id": "wake-app",
              "displayName": "Wake App",
              "defaultEnabled": true,
              "cooldownSeconds": 60,
              "uiWarning": "Test profile.",
              "detectServices": ["CompanionSvc"],
              "detectPaths": [],
              "triggerProcesses": ["WakeMain.exe"],
              "managedServices": [
                { "name": "CompanionSvc", "startOnWake": true },
                { "name": "UserDisabledSvc", "startOnWake": true },
                { "name": "BaselineDisabledSvc", "startOnWake": true }
              ],
              "managedProcesses": [
                { "executableName": "WakeSync.exe", "requireIoIdle": true }
              ]
            }
            """);

        var events = new List<string>();
        var fakeScm = new FakeServiceControlManager(events);
        fakeScm.Services["CompanionSvc"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Manual,
            DelayedAutostart: false,
            CurrentState: ServiceControlManager.ServiceStopped);
        fakeScm.Services["UserDisabledSvc"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Disabled,
            DelayedAutostart: false,
            CurrentState: ServiceControlManager.ServiceStopped);
        fakeScm.Services["BaselineDisabledSvc"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Manual,
            DelayedAutostart: false,
            CurrentState: ServiceControlManager.ServiceStopped);

        var baselineStore = new BaselineStore(_baselinePath);
        baselineStore.RecordIfAbsent("BaselineDisabledSvc", ServiceStartMode.Disabled, originalDelayedAutostart: false);
        var settingsStore = new SettingsStore(Path.Combine(_tempDir, "settings_wake.json"));
        using var etw = new EtwProcessWatcher();
        using var lifetime = new FakeHostApplicationLifetime();

        var runningProcesses = new Dictionary<uint, string>
        {
            [901] = "WakeSync.exe"
        };

        ulong ioBytes = 0;
        var ioGuard = new IoGuard(
            timeProvider: TimeProvider.System,
            sampleWindow: TimeSpan.FromMilliseconds(200),
            hardDeferralCap: TimeSpan.FromSeconds(5),
            sampler: _ =>
            {
                ioBytes += 500_000;
                return new IoReadSample(Exists: true, AccessDenied: false, TotalTransferBytes: ioBytes);
            });

        using var worker = new SleeperWorker(
            new SleeperOptions(DryRun: false, ConsoleMode: true, ProfilesDirectory: profilesDir),
            baselineStore,
            settingsStore,
            fakeScm,
            ioGuard,
            etw,
            lifetime,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SleeperWorker>.Instance,
            getRunningProcesses: () => new Dictionary<uint, string>(runningProcesses),
            terminateProcess: (_, _, _) => new ProcessTerminationOutcome(Terminated: true, FreedBytes: 0));

        worker.LoadProfiles();
        worker.InitializeProfilesFromSnapshot(runningProcesses);

        // 1. Trigger starts from Cooldown -> wakes CompanionSvc, skips both Disabled services.
        Assert.Equal("Cooldown", Assert.Single(worker.GetStatusSnapshot().Profiles).State);
        worker.OnProcessStarted(1001, "WakeMain.exe");
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));
        Assert.Equal(["START:CompanionSvc"], events);
        events.Clear();

        // 2. Enter SyncDeferred via ManualSleep, then trigger starts -> cancels IoGuard AND wakes CompanionSvc.
        worker.OnProcessStopped(1001, "WakeMain.exe");
        IpcResponse syncDeferredResp = await worker.ManualSleepAsync("wake-app", CancellationToken.None);
        Assert.True(syncDeferredResp.Ok);
        Assert.Equal("SyncDeferred", Assert.Single(syncDeferredResp.Status!.Profiles).State);

        worker.OnProcessStarted(1002, "WakeMain.exe");
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));
        Assert.Equal("Awake", Assert.Single(worker.GetStatusSnapshot().Profiles).State);
        Assert.Equal(["START:CompanionSvc"], events);
        events.Clear();

        // 3. ManualWake sets Awake with 0 active triggers; subsequent trigger start (0 -> 1) wakes CompanionSvc idempotently.
        worker.OnProcessStopped(1002, "WakeMain.exe");
        await worker.ManualWakeAsync("wake-app", CancellationToken.None);
        events.Clear();
        fakeScm.StartOverride["CompanionSvc"] = new ServiceOperationResult(ServiceOperationStatus.AlreadyInDesiredState);

        worker.OnProcessStarted(1003, "WakeMain.exe");
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));
        Assert.Equal(["START:CompanionSvc"], events);
        events.Clear();

        // 4. LoopBroken (0 -> 1 trigger start) -> stays LoopBroken AND wakes CompanionSvc!
        worker.OnProcessStopped(1003, "WakeMain.exe");
        runningProcesses.Clear();
        IpcResponse sleepNow = await worker.ManualSleepAsync("wake-app", CancellationToken.None);
        Assert.True(sleepNow.Ok);
        events.Clear();

        DateTimeOffset tickNow = DateTimeOffset.UtcNow;
        for (int i = 0; i < 3; i++)
        {
            worker.OnProcessStarted((uint)(2000 + i), "WakeSync.exe");
            tickNow = tickNow.AddSeconds(20);
            worker.TickProfiles(tickNow, CancellationToken.None);
            if (i < 2)
            {
                // IoGuard passes immediately since runningProcesses is empty.
                await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));
            }
        }

        Assert.Equal("LoopBroken", Assert.Single(worker.GetStatusSnapshot().Profiles).State);
        events.Clear();

        worker.OnProcessStarted(1004, "WakeMain.exe");
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));
        Assert.Equal("LoopBroken", Assert.Single(worker.GetStatusSnapshot().Profiles).State);
        Assert.Equal(["START:CompanionSvc"], events);
    }

    [Fact]
    public async Task SleeperWorker_WindowTrigger_CancelsGraceWakesServicesRecordsZeroStrikes_AndOnlyPublishesWhenEnabled()
    {
        string profilesDir = CreateOverwolfTestProfilesDir("profiles_wt_grace");
        var events = new List<string>();
        var fakeScm = CreateOverwolfFakeScm(events);
        var runningProcesses = new Dictionary<uint, string>();

        var logger = new CapturingLogger<SleeperWorker>();
        using var etw = new EtwProcessWatcher();
        using var lifetime = new FakeHostApplicationLifetime();
        using var worker = CreateOverwolfWorker(profilesDir, fakeScm, runningProcesses, events, etw, lifetime, logger);

        worker.LoadProfiles();
        worker.InitializeProfilesFromSnapshot(runningProcesses);

        // Disabled by default -> windowTriggerExes MUST be empty.
        ServiceStatusSnapshot disabledSnap = worker.GetStatusSnapshot();
        Assert.Empty(disabledSnap.WindowTriggerExes);

        // Enable overwolf -> windowTriggerExes exposes distinct Overwolf exes.
        IpcResponse enableResp = await worker.SetProfileEnabledAsync("overwolf", enabled: true, CancellationToken.None);
        Assert.True(enableResp.Ok);
        Assert.NotNull(enableResp.Status);
        Assert.Equal(["Overwolf.exe", "OverwolfBrowser.exe"], enableResp.Status.WindowTriggerExes);
        Assert.Equal("Sleeping", Assert.Single(enableResp.Status.Profiles).State);

        // Repeat 4 standalone Overwolf launches: each enters 45s grace on Overwolf.exe spawn,
        // does NOT sleep at 16s, and ReportWindowTriggers(["Overwolf.exe"]) at 30s cancels grace, wakes OverwolfUpdater, and records 0 strikes.
        for (uint i = 1; i <= 4; i++)
        {
            events.Clear();
            runningProcesses[500 + i] = "Overwolf.exe";
            worker.OnProcessStarted(500 + i, "Overwolf.exe");
            DateTimeOffset respawnNow = DateTimeOffset.UtcNow;
            Assert.Equal("Cooldown", Assert.Single(worker.GetStatusSnapshot().Profiles).State);

            // Must NOT sleep at +16s (past the 15s default grace).
            worker.TickProfiles(respawnNow.AddSeconds(16), CancellationToken.None);
            Assert.Equal("Cooldown", Assert.Single(worker.GetStatusSnapshot().Profiles).State);
            Assert.DoesNotContain(events, e => e.StartsWith("KILL:", StringComparison.Ordinal));

            IpcResponse reportResp = worker.ReportWindowTriggers(["overwolf.exe"], respawnNow.AddSeconds(30));
            Assert.True(reportResp.Ok);
            await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));

            ProfileStatusDto activeDto = Assert.Single(worker.GetStatusSnapshot().Profiles);
            Assert.Equal("Awake", activeDto.State);
            Assert.Equal(1, activeDto.ActiveTriggerCount);
            Assert.Contains("START:OverwolfUpdater", events);
            Assert.DoesNotContain(events, e => e.StartsWith("KILL:", StringComparison.Ordinal));

            // Close to tray -> empty window report -> enters 45s cooldown -> sleeps cleanly.
            DateTimeOffset closeAt = respawnNow.AddSeconds(35);
            IpcResponse clearResp = worker.ReportWindowTriggers([], closeAt);
            Assert.True(clearResp.Ok);
            Assert.Equal("Cooldown", Assert.Single(worker.GetStatusSnapshot().Profiles).State);

            worker.TickProfiles(closeAt.AddSeconds(44), CancellationToken.None);
            Assert.Equal("Cooldown", Assert.Single(worker.GetStatusSnapshot().Profiles).State);

            worker.TickProfiles(closeAt.AddSeconds(45), CancellationToken.None);
            await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));
            Assert.Equal("Sleeping", Assert.Single(worker.GetStatusSnapshot().Profiles).State);
            runningProcesses.Clear();
        }

        // Log messages report the profile's actual 45s grace duration.
        Assert.Contains(logger.Entries, e => e.Message.Contains("respawnGrace 45s", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, e => e.Message.Contains("45s grace", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("15s grace", StringComparison.Ordinal));

        // Still 0 loop-breaker strikes: 2 expired 45s respawns re-sleep cleanly (NOT at 16s); only the 3rd within 10 minutes trips LoopBroken.
        DateTimeOffset strikeClock = default;
        for (int strike = 1; strike <= 2; strike++)
        {
            worker.OnProcessStarted((uint)(600 + strike), "Overwolf.exe");
            if (strike == 1)
            {
                strikeClock = DateTimeOffset.UtcNow;
                worker.TickProfiles(strikeClock.AddSeconds(16), CancellationToken.None);
                Assert.Equal("Cooldown", Assert.Single(worker.GetStatusSnapshot().Profiles).State);
            }

            strikeClock = strikeClock.AddSeconds(45);
            worker.TickProfiles(strikeClock, CancellationToken.None);
            await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));
            Assert.Equal("Sleeping", Assert.Single(worker.GetStatusSnapshot().Profiles).State);
            strikeClock = strikeClock.AddSeconds(5);
        }

        worker.OnProcessStarted(603, "Overwolf.exe");
        strikeClock = strikeClock.AddSeconds(45);
        worker.TickProfiles(strikeClock, CancellationToken.None);
        Assert.Equal("LoopBroken", Assert.Single(worker.GetStatusSnapshot().Profiles).State);
    }

    [Fact]
    public async Task SleeperWorker_WindowTrigger_BlocksManualSleep_AndSleeps45sAfterClosingToTray()
    {
        string profilesDir = CreateOverwolfTestProfilesDir("profiles_wt_manual");
        var events = new List<string>();
        var fakeScm = CreateOverwolfFakeScm(events);
        var runningProcesses = new Dictionary<uint, string>
        {
            [701] = "Overwolf.exe",
            [702] = "OverwolfHelper64.exe"
        };

        using var etw = new EtwProcessWatcher();
        using var lifetime = new FakeHostApplicationLifetime();
        using var worker = CreateOverwolfWorker(profilesDir, fakeScm, runningProcesses, events, etw, lifetime);

        worker.LoadProfiles();
        worker.InitializeProfilesFromSnapshot(runningProcesses);
        await worker.SetProfileEnabledAsync("overwolf", enabled: true, CancellationToken.None);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.True(worker.ReportWindowTriggers(["OverwolfBrowser.exe"], now).Ok);
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));
        events.Clear();

        // Calling GetStatusSnapshot (e.g. from DaemonSleeper.UI.exe) must NEVER clear window triggers.
        ServiceStatusSnapshot status = worker.GetStatusSnapshot();
        Assert.Equal("Awake", Assert.Single(status.Profiles).State);
        Assert.Equal(1, Assert.Single(status.Profiles).ActiveTriggerCount);

        // Manual sleep refuses cleanly while visible Overwolf window is active.
        IpcResponse blocked = await worker.ManualSleepAsync("overwolf", CancellationToken.None);
        Assert.False(blocked.Ok);
        Assert.Equal("Close Overwolf / Outplayed first before sleeping.", blocked.Error);
        Assert.Empty(events);
        Assert.Equal("Awake", Assert.Single(blocked.Status!.Profiles).State);

        // Closing to tray sends empty report -> enters 45s cooldown -> sleeps cleanly at +45s.
        now = now.AddSeconds(4);
        Assert.True(worker.ReportWindowTriggers([], now).Ok);
        Assert.Equal("Cooldown", Assert.Single(worker.GetStatusSnapshot().Profiles).State);

        worker.TickProfiles(now.AddSeconds(16), CancellationToken.None);
        Assert.Equal("Cooldown", Assert.Single(worker.GetStatusSnapshot().Profiles).State);
        Assert.Empty(events);

        worker.TickProfiles(now.AddSeconds(44), CancellationToken.None);
        Assert.Equal("Cooldown", Assert.Single(worker.GetStatusSnapshot().Profiles).State);
        Assert.Empty(events);

        worker.TickProfiles(now.AddSeconds(45), CancellationToken.None);
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));

        Assert.Equal("Sleeping", Assert.Single(worker.GetStatusSnapshot().Profiles).State);
        Assert.Contains("STOP:OverwolfUpdater", events);
        Assert.Contains("KILL:Overwolf.exe:701", events);
        Assert.Contains("KILL:OverwolfHelper64.exe:702", events);
    }

    [Fact]
    public async Task SleeperWorker_WindowTrigger_ExpiresLeaseAfter20SecondsWithoutHeartbeat_AndRefreshesOnKeepalive()
    {
        string profilesDir = CreateOverwolfTestProfilesDir("profiles_wt_lease");
        var events = new List<string>();
        var fakeScm = CreateOverwolfFakeScm(events);
        var runningProcesses = new Dictionary<uint, string>
        {
            [801] = "Overwolf.exe"
        };

        using var etw = new EtwProcessWatcher();
        using var lifetime = new FakeHostApplicationLifetime();
        using var worker = CreateOverwolfWorker(profilesDir, fakeScm, runningProcesses, events, etw, lifetime);

        worker.LoadProfiles();
        worker.InitializeProfilesFromSnapshot(runningProcesses);
        await worker.SetProfileEnabledAsync("overwolf", enabled: true, CancellationToken.None);

        DateTimeOffset t0 = DateTimeOffset.UtcNow;
        Assert.True(worker.ReportWindowTriggers(["Overwolf.exe"], t0).Ok);
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));
        Assert.Equal("Awake", Assert.Single(worker.GetStatusSnapshot().Profiles).State);

        // Keepalive at T0+9s refreshes lease without redundant WakeServices calls.
        events.Clear();
        Assert.True(worker.ReportWindowTriggers(["Overwolf.exe"], t0.AddSeconds(9)).Ok);
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));
        Assert.Empty(events);

        // At T0+25s (16s after T0+9s keepalive) and T0+29s (20s exact), lease MUST remain active.
        worker.TickProfiles(t0.AddSeconds(25), CancellationToken.None);
        Assert.Equal("Awake", Assert.Single(worker.GetStatusSnapshot().Profiles).State);
        worker.TickProfiles(t0.AddSeconds(29), CancellationToken.None);
        Assert.Equal("Awake", Assert.Single(worker.GetStatusSnapshot().Profiles).State);

        // At T0+30s (21s > 20s without heartbeat -> Tray crashed/exited), lease expires -> Cooldown!
        worker.TickProfiles(t0.AddSeconds(30), CancellationToken.None);
        ProfileStatusDto expiredDto = Assert.Single(worker.GetStatusSnapshot().Profiles);
        Assert.Equal("Cooldown", expiredDto.State);
        Assert.Equal(0, expiredDto.ActiveTriggerCount);

        // Still in 45s cooldown at T0+46s (16s after lease expiry).
        worker.TickProfiles(t0.AddSeconds(46), CancellationToken.None);
        Assert.Equal("Cooldown", Assert.Single(worker.GetStatusSnapshot().Profiles).State);

        // 45s cooldown later (T0+75s) -> sleeps cleanly so profile never stays stuck Active forever.
        worker.TickProfiles(t0.AddSeconds(75), CancellationToken.None);
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));
        Assert.Equal("Sleeping", Assert.Single(worker.GetStatusSnapshot().Profiles).State);
        Assert.Contains("KILL:Overwolf.exe:801", events);
    }

    [Fact]
    public async Task SleeperWorker_WindowTrigger_ComposesWithProcessTrigger_AndClearsOnDisable()
    {
        // Use real adobe-cc.json which composes process triggers (Photoshop.exe) with a window trigger (Creative Cloud.exe).
        string profilesDir = Path.Combine(_tempDir, "profiles_wt_compose");
        Directory.CreateDirectory(profilesDir);
        File.Copy(
            Path.Combine(ProfilesDirectory, "adobe-cc.json"),
            Path.Combine(profilesDir, "adobe-cc.json"));

        var events = new List<string>();
        var fakeScm = new FakeServiceControlManager(events);
        fakeScm.Services["AdobeUpdateService"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Manual,
            DelayedAutostart: false,
            CurrentState: ServiceControlManager.ServiceStopped);
        var runningProcesses = new Dictionary<uint, string>();

        using var etw = new EtwProcessWatcher();
        using var lifetime = new FakeHostApplicationLifetime();
        using var worker = CreateOverwolfWorker(profilesDir, fakeScm, runningProcesses, events, etw, lifetime);

        worker.LoadProfiles();
        worker.InitializeProfilesFromSnapshot(runningProcesses);

        DateTimeOffset now = DateTimeOffset.UtcNow;

        // Both Photoshop.exe (process trigger) and Creative Cloud.exe (visible window trigger) are active.
        runningProcesses[901] = "Photoshop.exe";
        runningProcesses[902] = "Creative Cloud.exe";
        worker.OnProcessStarted(901, "Photoshop.exe");
        Assert.True(worker.ReportWindowTriggers(["Creative Cloud.exe"], now).Ok);
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));

        ProfileStatusDto bothActive = Assert.Single(worker.GetStatusSnapshot().Profiles);
        Assert.Equal("Awake", bothActive.State);
        Assert.Equal(2, bothActive.ActiveTriggerCount);

        // Closing Creative Cloud window to tray while Photoshop.exe stays open keeps profile Awake (1 trigger left).
        now = now.AddSeconds(3);
        Assert.True(worker.ReportWindowTriggers([], now).Ok);
        ProfileStatusDto psOnly = Assert.Single(worker.GetStatusSnapshot().Profiles);
        Assert.Equal("Awake", psOnly.State);
        Assert.Equal(1, psOnly.ActiveTriggerCount);

        // Reopen Creative Cloud window, then close Photoshop.exe -> profile stays Awake via Creative Cloud window.
        now = now.AddSeconds(3);
        Assert.True(worker.ReportWindowTriggers(["Creative Cloud.exe"], now).Ok);
        runningProcesses.Remove(901);
        worker.OnProcessStopped(901, "Photoshop.exe");
        ProfileStatusDto ccOnly = Assert.Single(worker.GetStatusSnapshot().Profiles);
        Assert.Equal("Awake", ccOnly.State);
        Assert.Equal(1, ccOnly.ActiveTriggerCount);

        // Disabling the profile cleanly clears window-trigger state and removes it from windowTriggerExes.
        IpcResponse disableResp = await worker.SetProfileEnabledAsync("adobe-cc", enabled: false, CancellationToken.None);
        Assert.True(disableResp.Ok);
        Assert.NotNull(disableResp.Status);
        Assert.Empty(disableResp.Status.WindowTriggerExes);
        Assert.Equal("Disabled", Assert.Single(disableResp.Status.Profiles).State);
        Assert.Equal(0, Assert.Single(disableResp.Status.Profiles).ActiveTriggerCount);

        // Re-enabling when no triggers are running must NOT have a stale sentinel PID stuck Active.
        runningProcesses.Clear();
        IpcResponse reEnableResp = await worker.SetProfileEnabledAsync("adobe-cc", enabled: true, CancellationToken.None);
        Assert.True(reEnableResp.Ok);
        Assert.NotNull(reEnableResp.Status);
        Assert.Equal("Sleeping", Assert.Single(reEnableResp.Status.Profiles).State);
        Assert.Equal(0, Assert.Single(reEnableResp.Status.Profiles).ActiveTriggerCount);

        // RestoreAllInPlaceAsync also cleanly clears an active window-trigger lease and resets windowTriggerExes.
        now = now.AddSeconds(3);
        Assert.True(worker.ReportWindowTriggers(["Creative Cloud.exe"], now).Ok);
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));
        Assert.Equal("Awake", Assert.Single(worker.GetStatusSnapshot().Profiles).State);

        IpcResponse restoreResp = await worker.RestoreAllInPlaceAsync(CancellationToken.None);
        Assert.True(restoreResp.Ok);
        Assert.NotNull(restoreResp.Status);
        Assert.Empty(restoreResp.Status.WindowTriggerExes);
        Assert.Equal("Disabled", Assert.Single(restoreResp.Status.Profiles).State);
        Assert.Equal(0, Assert.Single(restoreResp.Status.Profiles).ActiveTriggerCount);
    }

    [Fact]
    public async Task SleeperWorker_WindowTriggerOnlyProfile_HandlesSnapshotInitLeaseExpiryAndStickyDetectionCleanly()
    {
        string profilesDir = Path.Combine(_tempDir, "profiles_wt_only_sticky");
        Directory.CreateDirectory(profilesDir);

        File.WriteAllText(
            Path.Combine(profilesDir, "window-only-suite.json"),
            """
            {
              "id": "window-only-suite",
              "displayName": "Window Only Suite",
              "defaultEnabled": true,
              "cooldownSeconds": 15,
              "uiWarning": "Window-trigger-only profile test.",
              "detectServices": ["MissingWindowOnlySvc"],
              "detectPaths": ["Z:\\NonExistent\\DaemonSleeperWindowOnlyTest"],
              "triggerProcesses": [],
              "windowTriggerProcesses": ["CurseForge.exe", "Overwolf.exe"],
              "managedServices": [{ "name": "MissingWindowOnlySvc", "startOnWake": true }],
              "managedProcesses": [{ "executableName": "Overwolf.exe", "requireIoIdle": false }]
            }
            """);

        var events = new List<string>();
        var fakeScm = new FakeServiceControlManager(events);
        var runningProcesses = new Dictionary<uint, string>
        {
            [1101] = "CurseForge.exe",
            [1102] = "Overwolf.exe"
        };

        using var etw = new EtwProcessWatcher();
        using var lifetime = new FakeHostApplicationLifetime();
        using var worker = CreateOverwolfWorker(profilesDir, fakeScm, runningProcesses, events, etw, lifetime);

        worker.LoadProfiles();
        worker.InitializeProfilesFromSnapshot(runningProcesses);

        // Snapshot init with empty triggerProcesses and uninstalled detectPaths starts safely in Sleeping (no crash, not installed yet).
        ProfileStatusDto initial = Assert.Single(worker.GetStatusSnapshot().Profiles);
        Assert.False(initial.IsInstalled);
        Assert.Equal("Sleeping", initial.State);
        Assert.Equal(["CurseForge.exe", "Overwolf.exe"], worker.GetStatusSnapshot().WindowTriggerExes);

        // Visible CurseForge.exe window marks profile installed (sticky) and transitions to Awake.
        DateTimeOffset t0 = DateTimeOffset.UtcNow;
        Assert.True(worker.ReportWindowTriggers(["CurseForge.exe"], t0).Ok);
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));

        ProfileStatusDto awake = Assert.Single(worker.GetStatusSnapshot().Profiles);
        Assert.True(awake.IsInstalled);
        Assert.Equal("Awake", awake.State);
        Assert.Equal(1, awake.ActiveTriggerCount);

        // Heartbeat expires after >20s -> enters 15s Cooldown -> after TTL (30s) + cooldown, sticky install keeps auto-sleep active!
        worker.TickProfiles(t0.AddSeconds(21), CancellationToken.None);
        Assert.Equal("Cooldown", Assert.Single(worker.GetStatusSnapshot().Profiles).State);

        worker.TickProfiles(t0.AddSeconds(36), CancellationToken.None);
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));

        ProfileStatusDto slept = Assert.Single(worker.GetStatusSnapshot().Profiles);
        Assert.True(slept.IsInstalled);
        Assert.Equal("Sleeping", slept.State);
        Assert.Contains("KILL:Overwolf.exe:1102", events);
        Assert.DoesNotContain(events, e => e.Contains("CurseForge.exe", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SleeperWorker_StickySessionInstallMemory_NonCDriveProfileStaysInstalledAfterCacheTtlAndAutoSleeps()
    {
        string profilesDir = Path.Combine(_tempDir, "profiles_sticky_install");
        Directory.CreateDirectory(profilesDir);

        File.WriteAllText(
            Path.Combine(profilesDir, "non-c-launcher.json"),
            """
            {
              "id": "non-c-launcher",
              "displayName": "Non-C Launcher",
              "defaultEnabled": true,
              "cooldownSeconds": 60,
              "uiWarning": "Test non-C drive launcher.",
              "detectServices": ["MissingNonCSvc"],
              "detectPaths": ["Z:\\NonExistent\\DaemonSleeperNonCDriveTest"],
              "triggerProcesses": ["NonCMain.exe"],
              "managedServices": [{ "name": "MissingNonCSvc", "startOnWake": true }],
              "managedProcesses": [{ "executableName": "NonCHelper.exe", "requireIoIdle": false }]
            }
            """);

        // Case 1: Trigger observed via live ETW OnProcessStarted, then closes;
        // after both the 30s install cache TTL and 60s cooldown expire, profile MUST stay installed and execute auto-sleep.
        var etwEvents = new List<string>();
        var etwLogger = new CapturingLogger<SleeperWorker>();
        var etwScm = new FakeServiceControlManager(etwEvents);
        var etwRunning = new Dictionary<uint, string>();

        using (var etw = new EtwProcessWatcher())
        using (var lifetime = new FakeHostApplicationLifetime())
        using (var worker = new SleeperWorker(
            new SleeperOptions(DryRun: false, ConsoleMode: true, ProfilesDirectory: profilesDir),
            new BaselineStore(_baselinePath),
            new SettingsStore(Path.Combine(_tempDir, "settings_sticky_etw.json")),
            etwScm,
            new IoGuard(),
            etw,
            lifetime,
            etwLogger,
            getRunningProcesses: () => new Dictionary<uint, string>(etwRunning),
            terminateProcess: (pid, exe, _) =>
            {
                etwEvents.Add($"KILL:{exe}:{pid}");
                return new ProcessTerminationOutcome(Terminated: true, FreedBytes: 42UL * 1024 * 1024);
            }))
        {
            worker.LoadProfiles();
            worker.InitializeProfilesFromSnapshot(etwRunning);

            // Initially not installed because detectPaths and detectServices do not exist.
            Assert.False(Assert.Single(worker.GetStatusSnapshot().Profiles).IsInstalled);

            // User launches non-C: app -> ETW observes trigger.
            etwRunning[1001] = "NonCMain.exe";
            etwRunning[1002] = "NonCHelper.exe";
            worker.OnProcessStarted(1001, "NonCMain.exe");
            Assert.True(Assert.Single(worker.GetStatusSnapshot().Profiles).IsInstalled);
            Assert.Equal("Awake", Assert.Single(worker.GetStatusSnapshot().Profiles).State);

            // User closes app; helper remains running during 60s cooldown (> 30s install cache TTL).
            etwRunning.Remove(1001);
            worker.OnProcessStopped(1001, "NonCMain.exe");
            Assert.Equal("Cooldown", Assert.Single(worker.GetStatusSnapshot().Profiles).State);

            // Advance past both 30s install cache TTL and 60s cooldown.
            DateTimeOffset afterCooldownAndTtl = DateTimeOffset.UtcNow.AddSeconds(65);
            worker.TickProfiles(afterCooldownAndTtl, CancellationToken.None);
            await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(5));

            Assert.Contains("KILL:NonCHelper.exe:1002", etwEvents);
            Assert.DoesNotContain(
                etwLogger.Entries,
                e => e.Message.Contains("Skipping auto-sleep for profile", StringComparison.OrdinalIgnoreCase));

            ProfileStatusDto afterSleep = Assert.Single(worker.GetStatusSnapshot().Profiles);
            Assert.True(afterSleep.IsInstalled);
            Assert.Equal("Sleeping", afterSleep.State);
            Assert.Equal(42UL * 1024 * 1024, afterSleep.RamSavedBytes);
        }

        // Case 2: Trigger already running during startup snapshot (InitializeProfilesFromSnapshot), then closes;
        // after cache TTL + cooldown expire, profile MUST stay installed and execute auto-sleep.
        var startupEvents = new List<string>();
        var startupLogger = new CapturingLogger<SleeperWorker>();
        var startupScm = new FakeServiceControlManager(startupEvents);
        var startupRunning = new Dictionary<uint, string>
        {
            [2001] = "NonCMain.exe",
            [2002] = "NonCHelper.exe"
        };

        using (var etw = new EtwProcessWatcher())
        using (var lifetime = new FakeHostApplicationLifetime())
        using (var worker = new SleeperWorker(
            new SleeperOptions(DryRun: false, ConsoleMode: true, ProfilesDirectory: profilesDir),
            new BaselineStore(Path.Combine(_tempDir, "baseline_sticky_startup.json")),
            new SettingsStore(Path.Combine(_tempDir, "settings_sticky_startup.json")),
            startupScm,
            new IoGuard(),
            etw,
            lifetime,
            startupLogger,
            getRunningProcesses: () => new Dictionary<uint, string>(startupRunning),
            terminateProcess: (pid, exe, _) =>
            {
                startupEvents.Add($"KILL:{exe}:{pid}");
                return new ProcessTerminationOutcome(Terminated: true, FreedBytes: 24UL * 1024 * 1024);
            }))
        {
            worker.LoadProfiles();
            worker.InitializeProfilesFromSnapshot(startupRunning);

            Assert.True(Assert.Single(worker.GetStatusSnapshot().Profiles).IsInstalled);
            Assert.Equal("Awake", Assert.Single(worker.GetStatusSnapshot().Profiles).State);

            startupRunning.Remove(2001);
            worker.OnProcessStopped(2001, "NonCMain.exe");

            DateTimeOffset afterCooldownAndTtl = DateTimeOffset.UtcNow.AddSeconds(65);
            worker.TickProfiles(afterCooldownAndTtl, CancellationToken.None);
            await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(5));

            Assert.Contains("KILL:NonCHelper.exe:2002", startupEvents);
            Assert.DoesNotContain(
                startupLogger.Entries,
                e => e.Message.Contains("Skipping auto-sleep for profile", StringComparison.OrdinalIgnoreCase));
            Assert.True(Assert.Single(worker.GetStatusSnapshot().Profiles).IsInstalled);
        }
    }

    [Fact]
    public void BundledProfiles_IncludeProgramDataFallbackDetectPaths_AndDetectorMatchesThemForNonCInstalls()
    {
        var expectedProgramDataPaths = new (string FileName, string[] RequiredPaths)[]
        {
            ("epic-games.json", [@"%ProgramData%\Epic\EpicGamesLauncher", @"%ProgramData%\Epic\UnrealEngineLauncher"]),
            ("ea-app.json", [@"%ProgramData%\EA Desktop"]),
            ("rockstar-launcher.json", [@"%ProgramData%\Rockstar Games\Launcher"]),
            ("gog-galaxy.json", [@"%ProgramData%\GOG.com\Galaxy"]),
            ("overwolf.json", [@"%ProgramData%\Overwolf"]),
            ("ubisoft-connect.json", [@"%ProgramData%\Ubisoft"]),
            ("adobe-cc.json", [@"%ProgramData%\Adobe"]),
            ("battle-net.json", [@"%ProgramData%\Battle.net\Agent"])
        };

        var emptyScm = new FakeServiceControlManager([]);

        foreach ((string fileName, string[] requiredPaths) in expectedProgramDataPaths)
        {
            byte[] bytes = File.ReadAllBytes(Path.Combine(ProfilesDirectory, fileName));
            SuiteProfile? profile = DaemonJsonContext.DeserializeUtf8(bytes, DaemonJsonContext.Default.SuiteProfile);
            Assert.NotNull(profile);

            foreach (string rawPath in requiredPaths)
            {
                Assert.Contains(
                    profile.DetectPaths,
                    p => p.Equals(rawPath, StringComparison.OrdinalIgnoreCase));

                string expanded = Environment.ExpandEnvironmentVariables(rawPath);
                Assert.True(
                    ProfileInstallationDetector.IsInstalled(
                        profile,
                        emptyScm,
                        hasRunningTriggerProcess: false,
                        pathExists: candidate => candidate.Equals(expanded, StringComparison.OrdinalIgnoreCase),
                        enumerateUserProfileDirectories: () => []),
                    $"Expected '{fileName}' to detect as installed via '{rawPath}' (expanded '{expanded}').");
            }
        }
    }

    [Fact]
    public async Task SleeperWorker_SleepDiagnostics_LogsStoppedServicesAndTerminatedProcessesWithPrivateWsInAutoAndManualSleep()
    {
        string profilesDir = Path.Combine(_tempDir, "profiles_sleep_diag");
        Directory.CreateDirectory(profilesDir);

        File.WriteAllText(
            Path.Combine(profilesDir, "diag-app.json"),
            """
            {
              "id": "diag-app",
              "displayName": "Diag App",
              "defaultEnabled": true,
              "cooldownSeconds": 60,
              "uiWarning": "Test sleep diagnostic logging.",
              "detectServices": ["DiagSvc"],
              "detectPaths": [],
              "triggerProcesses": ["DiagMain.exe"],
              "managedServices": [{ "name": "DiagSvc", "startOnWake": true }],
              "managedProcesses": [{ "executableName": "AgentHelper.exe", "requireIoIdle": false, "pathContains": "\\Battle.net\\Agent\\" }]
            }
            """);

        var events = new List<string>();
        var logger = new CapturingLogger<SleeperWorker>();
        var fakeScm = new FakeServiceControlManager(events);
        fakeScm.Services["DiagSvc"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Manual,
            DelayedAutostart: false,
            CurrentState: ServiceControlManager.ServiceRunning);

        var runningProcesses = new Dictionary<uint, string>();
        var fullPaths = new Dictionary<uint, string?>
        {
            [3001] = @"C:\ProgramData\Battle.net\Agent\Agent.8999\AgentHelper.exe",
            [3002] = @"C:\ProgramData\Battle.net\Agent\Agent.8999\AgentHelper.exe"
        };
        ulong freedBytes = (ulong)Math.Round(15.6 * 1024 * 1024);

        using var etw = new EtwProcessWatcher();
        using var lifetime = new FakeHostApplicationLifetime();
        using var worker = new SleeperWorker(
            new SleeperOptions(DryRun: false, ConsoleMode: true, ProfilesDirectory: profilesDir),
            new BaselineStore(_baselinePath),
            new SettingsStore(Path.Combine(_tempDir, "settings_diag.json")),
            fakeScm,
            new IoGuard(),
            etw,
            lifetime,
            logger,
            getRunningProcesses: () => new Dictionary<uint, string>(runningProcesses),
            terminateProcess: (pid, exe, _) =>
            {
                events.Add($"KILL:{exe}:{pid}");
                return new ProcessTerminationOutcome(Terminated: true, FreedBytes: freedBytes);
            },
            queryFullImagePath: pid => fullPaths.GetValueOrDefault(pid));

        worker.LoadProfiles();
        worker.InitializeProfilesFromSnapshot(runningProcesses);

        // 1. Auto-sleep path
        runningProcesses[3000] = "DiagMain.exe";
        runningProcesses[3001] = "AgentHelper.exe";
        worker.OnProcessStarted(3000, "DiagMain.exe");
        runningProcesses.Remove(3000);
        worker.OnProcessStopped(3000, "DiagMain.exe");

        int beforeAutoLogs = logger.Entries.Count;
        worker.TickProfiles(DateTimeOffset.UtcNow.AddSeconds(65), CancellationToken.None);
        await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(5));

        Assert.Contains("STOP:DiagSvc", events);
        Assert.Contains("KILL:AgentHelper.exe:3001", events);
        var autoLogs = logger.Entries.Skip(beforeAutoLogs).Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Information).ToList();
        Assert.Contains(autoLogs, e => e.Message.Contains("StopService('DiagSvc')", StringComparison.Ordinal) && e.Message.Contains("PrivateWS=", StringComparison.Ordinal));
        Assert.Contains(autoLogs, e => e.Message.Contains("TerminateProcess('AgentHelper.exe', PID 3001) -> Terminated (PrivateWS=15.6 MB)", StringComparison.Ordinal));

        // 2. Manual sleep path
        events.Clear();
        runningProcesses.Clear();
        runningProcesses[3002] = "AgentHelper.exe";
        int beforeManualLogs = logger.Entries.Count;

        IpcResponse manualResp = await worker.ManualSleepAsync("diag-app", CancellationToken.None);
        Assert.True(manualResp.Ok);
        Assert.Contains("STOP:DiagSvc", events);
        Assert.Contains("KILL:AgentHelper.exe:3002", events);

        var manualLogs = logger.Entries.Skip(beforeManualLogs).Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Information).ToList();
        Assert.Contains(manualLogs, e => e.Message.Contains("StopService('DiagSvc')", StringComparison.Ordinal) && e.Message.Contains("PrivateWS=", StringComparison.Ordinal));
        Assert.Contains(manualLogs, e => e.Message.Contains("TerminateProcess('AgentHelper.exe', PID 3002) -> Terminated (PrivateWS=15.6 MB)", StringComparison.Ordinal));
    }

    [Fact]
    public void ProfileValidator_AcceptsEmptyManagedServices_WhenManagedProcessesNonEmpty()
    {
        var profile = new SuiteProfile
        {
            Id = "curseforge",
            DisplayName = "CurseForge",
            DefaultEnabled = true,
            CooldownSeconds = 15,
            DetectServices = [],
            DetectPaths = [@"%LocalAppData%\Programs\CurseForge Windows"],
            TriggerProcesses = [],
            WindowTriggerProcesses = ["CurseForge.exe"],
            ManagedServices = [],
            ManagedProcesses =
            [
                new ManagedProcessSpec { ExecutableName = "CurseForge.exe", RequireIoIdle = true }
            ]
        };

        ProfileValidationResult result = ProfileValidator.ValidateAndSanitize(profile);

        Assert.True(result.IsValid, result.Error);
        Assert.NotNull(result.SanitizedProfile);
        Assert.Empty(result.SanitizedProfile.ManagedServices);
        Assert.Single(result.SanitizedProfile.ManagedProcesses);
        Assert.Equal(["CurseForge.exe"], result.SanitizedProfile.WindowTriggerProcesses.ToArray());
    }

    [Fact]
    public void ProfileInstallationDetector_DetectsStandaloneCurseForgeAndAppData_UnderLocalSystemUserProfiles()
    {
        var curseforgeProfile = new SuiteProfile
        {
            Id = "curseforge",
            DisplayName = "CurseForge",
            DefaultEnabled = true,
            CooldownSeconds = 15,
            DetectServices = [],
            DetectPaths = [@"%LocalAppData%\Programs\CurseForge Windows"],
            TriggerProcesses = [],
            WindowTriggerProcesses = ["CurseForge.exe"],
            ManagedServices = [],
            ManagedProcesses = [new ManagedProcessSpec { ExecutableName = "CurseForge.exe", RequireIoIdle = true }]
        };

        var emptyScm = new FakeServiceControlManager([]);

        // Under LocalSystem, %LocalAppData% expands to systemprofile (missing), so only per-user profile probe matches.
        Assert.True(ProfileInstallationDetector.IsInstalled(
            curseforgeProfile,
            emptyScm,
            hasRunningTriggerProcess: false,
            pathExists: p => p.Equals(@"C:\Users\PlayerOne\AppData\Local\Programs\CurseForge Windows", StringComparison.OrdinalIgnoreCase),
            enumerateUserProfileDirectories: () => [@"C:\Users\OtherUser", @"C:\Users\PlayerOne"]));

        Assert.False(ProfileInstallationDetector.IsInstalled(
            curseforgeProfile,
            emptyScm,
            hasRunningTriggerProcess: false,
            pathExists: _ => false,
            enumerateUserProfileDirectories: () => [@"C:\Users\PlayerOne"]));

        // Verify %AppData% (Roaming) fallback under LocalSystem as well.
        var roamingProfile = curseforgeProfile with { DetectPaths = [@"%AppData%\StandaloneApp"] };
        Assert.True(ProfileInstallationDetector.IsInstalled(
            roamingProfile,
            emptyScm,
            hasRunningTriggerProcess: false,
            pathExists: p => p.Equals(@"C:\Users\PlayerOne\AppData\Roaming\StandaloneApp", StringComparison.OrdinalIgnoreCase),
            enumerateUserProfileDirectories: () => [@"C:\Users\PlayerOne"]));
    }

    [Fact]
    public async Task SleepExecutor_TerminatesMultiPidSameExecutable_OldestCreationTimeFirst_AcrossAll7ElectronProcesses()
    {
        var profile = new SuiteProfile
        {
            Id = "curseforge",
            DisplayName = "CurseForge",
            DefaultEnabled = true,
            CooldownSeconds = 15,
            TriggerProcesses = [],
            WindowTriggerProcesses = ["CurseForge.exe"],
            ManagedServices = [],
            ManagedProcesses = [new ManagedProcessSpec { ExecutableName = "CurseForge.exe", RequireIoIdle = true }]
        };

        // Simulate Windows PID reuse: Electron main browser process (18000) is oldest,
        // while GPU/network/renderer children have lower recycled PIDs.
        var running = new Dictionary<uint, string>
        {
            [4000] = "CurseForge.exe",
            [4500] = "CurseForge.exe",
            [7200] = "CurseForge.exe",
            [11000] = "CurseForge.exe",
            [14000] = "CurseForge.exe",
            [15500] = "CurseForge.exe",
            [18000] = "CurseForge.exe"
        };

        var creationTimes = new Dictionary<uint, long?>
        {
            [18000] = 1000, // Oldest: Electron main browser process
            [4000] = 1100,  // GPU child (recycled lower PID)
            [7200] = 1200,  // Network child
            [4500] = 1300,  // Utility child
            [11000] = 1400, // Renderer 1
            [14000] = 1400, // Same creation tick as 11000 -> tie-break by PID ascending
            [15500] = null  // Unavailable creation time -> sorted last
        };

        var killedPids = new List<uint>();
        var events = new List<string>();
        var fakeScm = new FakeServiceControlManager(events);
        var baselineStore = new BaselineStore(_baselinePath);

        SleepExecutionResult result = await SleepExecutor.ExecuteAsync(
            profile: profile,
            dryRun: false,
            scm: fakeScm,
            baselineStore: baselineStore,
            getRunningProcesses: () => running,
            queryFullImagePath: _ => null,
            terminateProcess: (pid, _, _) =>
            {
                killedPids.Add(pid);
                return new ProcessTerminationOutcome(Terminated: true, FreedBytes: 30UL * 1024 * 1024);
            },
            shouldContinue: () => true,
            queryProcessCreationTime: pid => creationTimes.GetValueOrDefault(pid));

        Assert.Equal(7, result.TerminatedCount);
        Assert.Equal(210UL * 1024 * 1024, result.FreedBytes);
        Assert.Empty(events); // Zero SCM operations for managedServices: []
        Assert.Equal([18000u, 4000u, 7200u, 4500u, 11000u, 14000u, 15500u], killedPids);
    }

    [Fact]
    public async Task SleeperWorker_StandaloneCurseForge_EvaluatesIoAcrossAll7Pids_TerminatesAll7_AndRecordsZeroLoopBrokenStrikes()
    {
        string profilesDir = Path.Combine(_tempDir, "profiles_curseforge_7pid");
        Directory.CreateDirectory(profilesDir);
        File.Copy(
            Path.Combine(ProfilesDirectory, "curseforge.json"),
            Path.Combine(profilesDir, "curseforge.json"));

        var events = new List<string>();
        var fakeScm = new FakeServiceControlManager(events);
        var runningProcesses = new Dictionary<uint, string>();
        var sampledPids = new HashSet<uint>();
        int busySamplesRemaining = 0;
        ulong busyCounter = 0;

        var ioGuard = new IoGuard(
            timeProvider: TimeProvider.System,
            sampleWindow: TimeSpan.FromMilliseconds(25),
            hardDeferralCap: TimeSpan.FromSeconds(5),
            sampler: pid =>
            {
                lock (sampledPids)
                {
                    sampledPids.Add(pid);
                }

                if (pid == 4000 && Interlocked.Decrement(ref busySamplesRemaining) >= 0)
                {
                    busyCounter += 500_000;
                    return new IoReadSample(Exists: true, AccessDenied: false, TotalTransferBytes: busyCounter);
                }

                return new IoReadSample(Exists: true, AccessDenied: false, TotalTransferBytes: 1024);
            });

        using var etw = new EtwProcessWatcher();
        using var lifetime = new FakeHostApplicationLifetime();
        using var worker = new SleeperWorker(
            new SleeperOptions(DryRun: false, ConsoleMode: true, ProfilesDirectory: profilesDir),
            new BaselineStore(_baselinePath),
            new SettingsStore(Path.Combine(_tempDir, "settings_cf_7pid.json")),
            fakeScm,
            ioGuard,
            etw,
            lifetime,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SleeperWorker>.Instance,
            getRunningProcesses: () => new Dictionary<uint, string>(runningProcesses),
            terminateProcess: (pid, exe, _) =>
            {
                runningProcesses.Remove(pid);
                events.Add($"KILL:{exe}:{pid}");
                return new ProcessTerminationOutcome(Terminated: true, FreedBytes: 25UL * 1024 * 1024);
            },
            queryProcessCreationTime: pid => pid == 18000u ? 1000L : 2000L + pid);

        worker.LoadProfiles();
        worker.InitializeProfilesFromSnapshot(runningProcesses);

        // Standalone CurseForge is enabled by default and exposes CurseForge.exe window trigger immediately.
        ServiceStatusSnapshot initial = worker.GetStatusSnapshot();
        Assert.Equal(["CurseForge.exe"], initial.WindowTriggerExes);
        ProfileStatusDto initialProfile = Assert.Single(initial.Profiles);
        Assert.Equal("curseforge", initialProfile.Id);
        Assert.True(initialProfile.Enabled);
        Assert.Equal("Sleeping", initialProfile.State);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        uint[] electronPids = [18000u, 4000u, 4500u, 7200u, 11000u, 14000u, 15500u];

        // Repeat 4 full launch -> close-to-tray -> IoGuard -> terminate-all-7 cycles:
        // must never leave orphans and must never trigger false LoopBroken strikes.
        for (int cycle = 0; cycle < 4; cycle++)
        {
            events.Clear();
            sampledPids.Clear();
            Volatile.Write(ref busySamplesRemaining, cycle == 0 ? 2 : 0);

            // 7 Electron CurseForge.exe processes spawn when user launches CurseForge.
            foreach (uint pid in electronPids)
            {
                runningProcesses[pid] = "CurseForge.exe";
                worker.OnProcessStarted(pid, "CurseForge.exe");
            }

            if (cycle > 0)
            {
                Assert.Equal("Cooldown", Assert.Single(worker.GetStatusSnapshot().Profiles).State);
            }

            // Visible CurseForge window appears during grace -> Awake with 0 strikes and 0 kills.
            now = now.AddSeconds(2);
            Assert.True(worker.ReportWindowTriggers(["CurseForge.exe"], now).Ok);
            await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(3));
            Assert.Equal("Awake", Assert.Single(worker.GetStatusSnapshot().Profiles).State);
            Assert.Empty(events);

            // Close CurseForge to tray (all 7 PIDs keep running, window disappears) -> 15s cooldown.
            now = now.AddSeconds(5);
            Assert.True(worker.ReportWindowTriggers([], now).Ok);
            Assert.Equal("Cooldown", Assert.Single(worker.GetStatusSnapshot().Profiles).State);

            // Cooldown expires -> SyncDeferred (IoGuard evaluates all 7 PIDs) -> Sleeping -> kills all 7 PIDs.
            now = now.AddSeconds(15);
            worker.TickProfiles(now, CancellationToken.None);
            await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(5));

            ProfileStatusDto slept = Assert.Single(worker.GetStatusSnapshot().Profiles);
            Assert.Equal("Sleeping", slept.State);
            Assert.Equal(175UL * 1024 * 1024, slept.RamSavedBytes);
            Assert.Empty(runningProcesses); // Zero orphan PIDs left behind
            Assert.Equal(7, events.Count);
            Assert.Equal("KILL:CurseForge.exe:18000", events[0]); // Oldest Electron main PID terminated first
            foreach (uint pid in electronPids)
            {
                Assert.Contains(pid, sampledPids);
                Assert.Contains($"KILL:CurseForge.exe:{pid}", events);
            }

            now = now.AddSeconds(5);
        }

        // Confirm strictly 0 strikes accumulated across the 4 launch cycles:
        // 2 expired headless respawns must re-sleep cleanly, and only the 3rd trips LoopBroken.
        for (int strike = 1; strike <= 2; strike++)
        {
            worker.OnProcessStarted((uint)(25000 + strike), "CurseForge.exe");
            now = now.AddSeconds(15);
            worker.TickProfiles(now, CancellationToken.None);
            await worker.DrainProfilesAsync(cancelFirst: false, TimeSpan.FromSeconds(5));
            Assert.Equal("Sleeping", Assert.Single(worker.GetStatusSnapshot().Profiles).State);
            now = now.AddSeconds(5);
        }

        worker.OnProcessStarted(25003u, "CurseForge.exe");
        now = now.AddSeconds(15);
        worker.TickProfiles(now, CancellationToken.None);
        Assert.Equal("LoopBroken", Assert.Single(worker.GetStatusSnapshot().Profiles).State);
    }

    [Fact]
    public async Task SleeperWorker_UpgradeFromV100_RestoresOverwolfUpdaterFromBaseline_WhenOverwolfDisabledByDefault()
    {
        string profilesDir = Path.Combine(_tempDir, "profiles_v100_upgrade");
        Directory.CreateDirectory(profilesDir);
        File.Copy(Path.Combine(ProfilesDirectory, "curseforge.json"), Path.Combine(profilesDir, "curseforge.json"));
        File.Copy(Path.Combine(ProfilesDirectory, "overwolf.json"), Path.Combine(profilesDir, "overwolf.json"));

        // Pre-seed v1.0.0 baseline.json recorded under legacy curseforge-overwolf profile.
        var baselineStore = new BaselineStore(_baselinePath);
        baselineStore.RecordIfAbsent("OverwolfUpdater", ServiceStartMode.Automatic, originalDelayedAutostart: false);

        // Pre-seed legacy v1.0.0 settings.json override key to confirm clean upgrade tolerance.
        var settingsStore = new SettingsStore(Path.Combine(_tempDir, "settings_v100_upgrade.json"));
        settingsStore.SetProfileEnabled("curseforge-overwolf", enabled: true);

        var events = new List<string>();
        var fakeScm = new FakeServiceControlManager(events);
        fakeScm.Services["OverwolfUpdater"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Manual,
            DelayedAutostart: false,
            CurrentState: ServiceControlManager.ServiceStopped);

        using var etw = new EtwProcessWatcher();
        using var lifetime = new FakeHostApplicationLifetime();
        using var worker = new SleeperWorker(
            new SleeperOptions(DryRun: false, ConsoleMode: true, ProfilesDirectory: profilesDir),
            baselineStore,
            settingsStore,
            fakeScm,
            new IoGuard(),
            etw,
            lifetime,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SleeperWorker>.Instance,
            getRunningProcesses: () => new Dictionary<uint, string>(),
            terminateProcess: (_, _, _) => new ProcessTerminationOutcome(false, 0));

        worker.LoadProfiles();
        worker.InitializeProfilesFromSnapshot(new Dictionary<uint, string>());

        ServiceStatusSnapshot snap = worker.GetStatusSnapshot();
        Assert.Equal(2, snap.Profiles.Count);
        Assert.True(Assert.Single(snap.Profiles, p => p.Id == "curseforge").Enabled);
        Assert.False(Assert.Single(snap.Profiles, p => p.Id == "overwolf").Enabled);

        IpcResponse restoreResp = await worker.RestoreAllInPlaceAsync(CancellationToken.None);

        Assert.True(restoreResp.Ok, restoreResp.Error);
        Assert.NotNull(restoreResp.RestoreResult);
        Assert.Equal(1, restoreResp.RestoreResult.RestoredServices);
        Assert.Equal(0, restoreResp.RestoreResult.FailedServices);
        Assert.Equal(["SET:OverwolfUpdater:Automatic", "START:OverwolfUpdater"], events);
    }

    private string CreateOverwolfTestProfilesDir(string folderName)
    {
        string profilesDir = Path.Combine(_tempDir, folderName);
        Directory.CreateDirectory(profilesDir);
        File.Copy(
            Path.Combine(ProfilesDirectory, "overwolf.json"),
            Path.Combine(profilesDir, "overwolf.json"));
        return profilesDir;
    }

    private static FakeServiceControlManager CreateOverwolfFakeScm(List<string> events)
    {
        var fakeScm = new FakeServiceControlManager(events);
        fakeScm.Services["OverwolfUpdater"] = new ServiceConfigInfo(
            ServiceOperationStatus.Success,
            ServiceStartMode.Manual,
            DelayedAutostart: false,
            CurrentState: ServiceControlManager.ServiceStopped);
        return fakeScm;
    }

    private SleeperWorker CreateOverwolfWorker(
        string profilesDir,
        FakeServiceControlManager fakeScm,
        Dictionary<uint, string> runningProcesses,
        List<string> events,
        EtwProcessWatcher etw,
        FakeHostApplicationLifetime lifetime,
        Microsoft.Extensions.Logging.ILogger<SleeperWorker>? logger = null)
    {
        var baselineStore = new BaselineStore(_baselinePath);
        var settingsStore = new SettingsStore(Path.Combine(_tempDir, Path.GetFileName(profilesDir) + "_settings.json"));
        return new SleeperWorker(
            new SleeperOptions(DryRun: false, ConsoleMode: true, ProfilesDirectory: profilesDir),
            baselineStore,
            settingsStore,
            fakeScm,
            new IoGuard(),
            etw,
            lifetime,
            logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<SleeperWorker>.Instance,
            getRunningProcesses: () => new Dictionary<uint, string>(runningProcesses),
            terminateProcess: (pid, exe, _) =>
            {
                events.Add($"KILL:{exe}:{pid}");
                return new ProcessTerminationOutcome(Terminated: true, FreedBytes: 64UL * 1024 * 1024);
            });
    }

    private sealed class CapturingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        private readonly Lock _gate = new();
        private readonly List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (_gate)
                {
                    return [.. _entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            string message = formatter(state, exception);
            lock (_gate)
            {
                _entries.Add((logLevel, message));
            }
        }
    }

    private sealed class FakeHostApplicationLifetime : Microsoft.Extensions.Hosting.IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => _stopping.Cancel();
        public void Dispose() => _stopping.Dispose();
    }

    private sealed class FakeServiceControlManager(List<string> events) : IServiceControlManager
    {
        public Dictionary<string, ServiceConfigInfo> Services { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ServiceOperationResult> StopOverride { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ServiceOperationResult> StartOverride { get; } = new(StringComparer.OrdinalIgnoreCase);

        public ServiceConfigInfo QueryServiceConfig(string serviceName)
        {
            if (Services.TryGetValue(serviceName, out ServiceConfigInfo info))
            {
                return info;
            }

            return new ServiceConfigInfo(ServiceOperationStatus.NotFound, ServiceStartMode.Unknown, false, 0);
        }

        public ServiceOperationResult SetStartMode(
            string serviceName,
            ServiceStartMode targetMode,
            bool? explicitDelayedAutostart = null)
        {
            ImmutableDenyList.ThrowIfDenied(serviceName);
            events.Add($"SET:{serviceName}:{targetMode}");
            if (!Services.ContainsKey(serviceName))
            {
                return new ServiceOperationResult(ServiceOperationStatus.NotFound);
            }

            return new ServiceOperationResult(ServiceOperationStatus.Success);
        }

        public Task<ServiceOperationResult> StopServiceAsync(
            string serviceName,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            ImmutableDenyList.ThrowIfDenied(serviceName);
            events.Add($"STOP:{serviceName}");
            if (StopOverride.TryGetValue(serviceName, out ServiceOperationResult custom))
            {
                return Task.FromResult(custom);
            }

            return Task.FromResult(new ServiceOperationResult(ServiceOperationStatus.Success));
        }

        public Task<ServiceOperationResult> StartServiceAsync(
            string serviceName,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            ImmutableDenyList.ThrowIfDenied(serviceName);
            events.Add($"START:{serviceName}");
            if (StartOverride.TryGetValue(serviceName, out ServiceOperationResult custom))
            {
                return Task.FromResult(custom);
            }

            return Task.FromResult(new ServiceOperationResult(ServiceOperationStatus.Success));
        }
    }
}

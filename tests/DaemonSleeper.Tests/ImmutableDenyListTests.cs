using DaemonSleeper.Core.Models;
using DaemonSleeper.Core.Native;
using DaemonSleeper.Core.Safety;

namespace DaemonSleeper.Tests;

public sealed class ImmutableDenyListTests
{
    [Theory]
    [InlineData("vgk")]
    [InlineData("vgc")]
    [InlineData("vgtray")]
    [InlineData("EasyAntiCheat")]
    [InlineData("EasyAntiCheat_EOS")]
    [InlineData("BEService")]
    [InlineData("BEDaisy")]
    [InlineData("FACEITService")]
    [InlineData("faceitclient")]
    [InlineData("EAAntiCheatService")]
    [InlineData("EAAntiCheat.GameService")]
    [InlineData("PnkBstrA")]
    [InlineData("PnkBstrB")]
    [InlineData("randgrid")]
    [InlineData("mhyprot2")]
    [InlineData("mhyprot3")]
    [InlineData("HoYoKProtect")]
    [InlineData("GameGuard")]
    [InlineData("xhunter1")]
    public void AntiCheatEntries_AreDenied(string name)
    {
        Assert.True(ImmutableDenyList.IsDenied(name));
        Assert.True(ImmutableDenyList.IsDenied(name.ToUpperInvariant()));
        Assert.True(ImmutableDenyList.IsDenied(name + ".exe"));
        Assert.True(ImmutableDenyList.IsDenied(name + ".sys"));
        Assert.True(ImmutableDenyList.IsDenied($@"C:\Windows\System32\drivers\{name}.sys"));
    }

    [Theory]
    [InlineData("System")]
    [InlineData("Registry")]
    [InlineData("smss")]
    [InlineData("csrss")]
    [InlineData("wininit")]
    [InlineData("winlogon")]
    [InlineData("services")]
    [InlineData("lsass")]
    [InlineData("svchost")]
    [InlineData("dwm")]
    [InlineData("explorer")]
    [InlineData("audiodg")]
    [InlineData("MsMpEng")]
    [InlineData("WinDefend")]
    [InlineData("Sense")]
    [InlineData("SecurityHealthService")]
    public void CriticalOsAndSecurityEntries_AreDenied(string name)
    {
        Assert.True(ImmutableDenyList.IsDenied(name));
        Assert.True(ImmutableDenyList.IsDenied($@"\Device\HarddiskVolume3\Windows\System32\{name}.exe"));
    }

    [Fact]
    public void ExactEntryCount_Is35()
    {
        Assert.Equal(35, ImmutableDenyList.Entries.Count);
    }

    [Theory]
    [InlineData("AdobeUpdateService")]
    [InlineData("ARMsvc")]
    [InlineData("CoreSync.exe")]
    [InlineData("CCXProcess.exe")]
    [InlineData("Photoshop.exe")]
    [InlineData("")]
    [InlineData("   ")]
    public void LegitimateManagedTargetsAndEmptyStrings_AreNotDenied(string name)
    {
        Assert.False(ImmutableDenyList.IsDenied(name));
    }

    [Fact]
    public void NullInput_IsNotDenied()
    {
        Assert.False(ImmutableDenyList.IsDenied(null));
    }

    [Fact]
    public async Task ServiceControlManager_BlocksDeniedServicesBeforeScmMutation()
    {
        var scm = new ServiceControlManager();

        Assert.Throws<InvalidOperationException>(() => scm.SetStartMode("vgc", ServiceStartMode.Manual));
        Assert.Throws<InvalidOperationException>(() => scm.SetStartMode("WinDefend", ServiceStartMode.Manual));
        await Assert.ThrowsAsync<InvalidOperationException>(() => scm.StopServiceAsync("BEService"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => scm.StartServiceAsync("EAAntiCheat.GameService"));
    }
}

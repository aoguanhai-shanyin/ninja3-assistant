using System.Text.Json;
using Xunit;

namespace Ninja3Worker;

public sealed class MuMuGamePackageTests
{
    [Theory]
    [InlineData("com.pandadastudio.ninjamustdie3")]
    [InlineData("com.pandadastudio.ninjamustdie3.mi")]
    [InlineData("com.pandadastudio.ninjamustdie3.m4399")]
    [InlineData("com.pandadastudio.ninjamustdie3.huawei")]
    [InlineData("com.pandadastudio.ninjamustdie3.vivo")]
    [InlineData("com.pandadastudio.ninjamustdie3.bilibili")]
    [InlineData("com.pandadastudio.ninjamustdie3.aligames")]
    [InlineData("com.pandadastudio.ninjamustdie3.nearme.gamecenter")]
    [InlineData("com.pandadastudio.ninjamustdie3.testchannel")]
    public void SelectsOnlyInstalledChannel(string package)
    {
        using var apps = JsonDocument.Parse($$$"""
            {"active":"com.mumu.launcher","{{{package}}}":{"version_code":1},"com.pandadastudio.ninjamustdie30":{}}
            """);
        Assert.Equal(package, MuMuStartup.SelectInstalledGame(apps.RootElement));
    }

    [Fact]
    public void MultipleChannelsRequireAnInstalledGameInTheForeground()
    {
        const string mi = "com.pandadastudio.ninjamustdie3.mi";
        const string channel = "com.pandadastudio.ninjamustdie3.m4399";
        using var selected = JsonDocument.Parse($$$"""{"active":"{{{channel}}}","{{{mi}}}":{},"{{{channel}}}":{}}""");
        Assert.Equal(channel, MuMuStartup.SelectInstalledGame(selected.RootElement));
        using var ambiguous = JsonDocument.Parse($$$"""{"active":"com.mumu.launcher","{{{mi}}}":{},"{{{channel}}}":{}}""");
        Assert.Throws<InvalidOperationException>(() => MuMuStartup.SelectInstalledGame(ambiguous.RootElement));
    }

    [Fact]
    public void RejectsOtherGamesAndUninstalledForegroundPackage()
    {
        using var apps = JsonDocument.Parse("""
            {"active":"com.pandadastudio.ninjamustdie3.mi","com.pandadastudio.ninjamustdie30":{}}
            """);
        Assert.Throws<InvalidOperationException>(() => MuMuStartup.SelectInstalledGame(apps.RootElement));
    }
}

using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class GlobAndSignatureTests
{
    [Fact]
    public void LoadEmbeddedDefault_LoadsCuratedSignaturesAndGlobalIgnoreList()
    {
        var db = SignatureDatabaseLoader.LoadEmbeddedDefault();

        Assert.True(db.Signatures.Count >= 24);
        Assert.Contains("GPUCache", db.GlobalIgnore.Directories, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(".dll", db.GlobalIgnore.BinaryExtensions, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(db.Signatures, s => s.Id == "bakkesmod");
        Assert.Contains(db.Signatures, s => s.Id == "yuzu");
        Assert.Contains(db.Signatures, s => s.Id == "firefox-profiles");
    }

    [Fact]
    public void GlobFilterEngine_SkipsEphemeralCachesAndHonorsSignatureGlobs()
    {
        var db = SignatureDatabaseLoader.LoadEmbeddedDefault();
        var engine = new GlobFilterEngine(db.GlobalIgnore);

        Assert.True(engine.ShouldSkipDirectory(@"C:\Users\Test\AppData\Roaming\App\GPUCache", excludeCaches: true));
        Assert.True(engine.ShouldSkipDirectory(@"C:\Users\Test\AppData\Local\Browser\Network\Cache", excludeCaches: true));
        Assert.False(engine.ShouldSkipDirectory(@"C:\Users\Test\AppData\Roaming\App\GPUCache", excludeCaches: false));

        var bakkes = db.Signatures.Single(s => s.Id == "bakkesmod");
        var matcher = GlobFilterEngine.BuildSignatureMatcher(bakkes);

        Assert.True(GlobFilterEngine.MatchesSignature(matcher, "cfg/config.cfg"));
        Assert.True(GlobFilterEngine.MatchesSignature(matcher, "plugins/settings/aimtraining.set"));
        Assert.False(GlobFilterEngine.MatchesSignature(matcher, "plugins/CustomPlugin.dll"));
        Assert.False(GlobFilterEngine.MatchesSignature(matcher, "bakkesmod.log"));

        Assert.True(engine.IsBinaryExtension("updater.exe"));
        Assert.True(engine.IsBinaryExtension("plugin.dll"));
        Assert.False(engine.IsBinaryExtension("settings.json"));
    }
}

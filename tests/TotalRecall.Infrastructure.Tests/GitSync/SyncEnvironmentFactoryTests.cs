using TotalRecall.Core;
using TotalRecall.Infrastructure.Config;
using TotalRecall.Infrastructure.Embedding;
using TotalRecall.Infrastructure.GitSync;
using TotalRecall.Infrastructure.Memory;
using TotalRecall.Infrastructure.Tests.TestSupport;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.GitSync;

public sealed class SyncEnvironmentFactoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tr-envf-" + Guid.NewGuid().ToString("N"));

    public SyncEnvironmentFactoryTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string Db => Path.Combine(_root, "total-recall.db");
    private string Cfg => Path.Combine(_root, "config.toml");

    private Core.Config.TotalRecallConfig Config(string toml)
    {
        var path = Path.Combine(_root, "src-" + Guid.NewGuid().ToString("N") + ".toml");
        File.WriteAllText(path, toml);
        return new ConfigLoader().LoadEffectiveConfig(path);
    }

    private const string GitToml = "[storage]\nmode = \"git\"\n[git_sync]\nremote = \"git@github.com:o/r.git\"\ninterval_seconds = 120\n";

    [Fact]
    public void ANullConfig_IsTheLoadErrorEnvironment()
    {
        var env = SyncEnvironmentFactory.Create(null, "bad toml", Db, Cfg, "1.2.3", _ => { }, null, out var p);
        using (p)
        {
            Assert.Equal(Core.Config.GitSyncSettings.defaults, env.Settings);
            Assert.Equal("local", env.EffectiveMode);
            Assert.Equal("bad toml", env.LoadError);
            Assert.Equal("1.2.3", env.AppVersion);
        }

        var review = SyncEnvironmentFactory.CreateReview(null, "bad toml", Db, Cfg, "1.2.3", _ => { }, null, null, out var p2);
        using (p2)
        {
            var ex = Assert.Throws<InvalidOperationException>(() => review.Embedder());
            Assert.Equal("bad toml", ex.Message);
            Assert.Equal(0, review.HotMaxContentChars);
            Assert.Equal(PinnedTierLimits.DefaultMaxContentChars, review.PinnedMaxContentChars);
        }
    }

    [Fact]
    public void ANullConfigWithNoLoadError_ThrowsAFixedText()
    {
        var review = SyncEnvironmentFactory.CreateReview(null, null, Db, Cfg, "1.2.3", _ => { }, null, null, out var p);
        using (p)
        {
            var ex = Assert.Throws<InvalidOperationException>(() => review.Embedder());
            Assert.Equal(SyncEnvironmentFactory.NoConfigText, ex.Message);
        }
    }

    [Fact]
    public void APinnedMaxContentChars_IsTheShownTextCap()
    {
        var review = SyncEnvironmentFactory.CreateReview(
            Config(GitToml + "[tiers.pinned]\nmax_content_chars = 1234\n"), null, Db, Cfg, "1.2.3", _ => { }, null, null, out var p);
        using (p)
            Assert.Equal(1234, review.PinnedMaxContentChars);
    }

    [Fact]
    public void AGitConfig_GivesGitModeItsSettingsAndThePath()
    {
        var env = SyncEnvironmentFactory.Create(Config(GitToml), null, Db, Cfg, "1.2.3", _ => { }, "/x", out var p);
        using (p)
        {
            Assert.Equal("git", env.EffectiveMode);
            Assert.True(Microsoft.FSharp.Core.FSharpOption<string>.get_IsSome(env.Settings.Remote));
            Assert.Equal(120, env.Settings.IntervalSeconds);
            Assert.Equal("/x", env.PathVariable);
            Assert.Equal(Db, env.DatabasePath);
            Assert.Null(env.LoadError);
        }
    }

    [Fact]
    public void AGivenEmbedderFactory_IsUsed()
    {
        Func<IEmbedder> factory = () => new FakeEmbedder();
        var review = SyncEnvironmentFactory.CreateReview(Config(GitToml), null, Db, Cfg, "1.2.3", _ => { }, null, factory, out var p);
        using (p)
            Assert.Same(factory, review.Embedder);
    }

    [Fact]
    public void AConfigWithALoadError_KeepsTheConfiguredLimits()
    {
        var config = Config(GitToml);
        var review = SyncEnvironmentFactory.CreateReview(config, "path", Db, Cfg, "1.2.3", _ => { }, null, null, out var p);
        using (p)
        {
            Assert.Equal("path", review.Setup.LoadError);
            Assert.Equal(config.Tiers.Hot.MaxContentChars, review.HotMaxContentChars);
        }
    }

    [Fact]
    public void BuildingTouchesNoFile()
    {
        var config = Config(GitToml);
        var before = SyncDb.Snapshot(_root);
        var env = SyncEnvironmentFactory.Create(config, null, Db, Cfg, "1.2.3", _ => { }, null, out var p);
        p.Dispose();
        Assert.NotNull(env);
        Assert.Equal(before, SyncDb.Snapshot(_root));
        Assert.False(File.Exists(Cfg));
    }
}

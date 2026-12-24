using Xunit;
using Xunit.Sdk;

namespace TotalRecall.Infrastructure.Tests.GitSync;

public sealed class SyncDbAssertUnchangedTests
{
    [Fact]
    public void AChangedDirectory_FailsNamingEachEntry()
    {
        var root = Directory.CreateTempSubdirectory("tr-snapshot-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "gone"), "a");
            File.WriteAllText(Path.Combine(root, "edited"), "a");
            var before = SyncDb.Snapshot(root);
            SyncDb.AssertUnchanged(before, root);

            File.Delete(Path.Combine(root, "gone"));
            File.WriteAllText(Path.Combine(root, "edited"), "b");
            File.WriteAllText(Path.Combine(root, "new"), "a");

            var failure = Assert.ThrowsAny<XunitException>(() => SyncDb.AssertUnchanged(before, root));
            Assert.Contains("removed gone", failure.Message);
            Assert.Contains("added new", failure.Message);
            Assert.Contains("changed edited", failure.Message);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}

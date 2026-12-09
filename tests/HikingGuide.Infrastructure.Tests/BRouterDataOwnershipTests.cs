using HikingGuide.Infrastructure.Routing;
using Xunit;

namespace HikingGuide.Infrastructure.Tests;

public sealed class BRouterDataOwnershipTests
{
    [Fact]
    public async Task DatasetOwnershipSurvivesStopAndIsReleasedOnDispose()
    {
        var root = Path.Combine(Path.GetTempPath(), "HikingGuide-owner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var owner = new BRouterProcessService("unused-java", "unused-jar", Path.Combine(root, "current"), "unused-profiles");
            await using var other = new BRouterProcessService("unused-java", "unused-jar", Path.Combine(root, "current"), "unused-profiles");
            owner.EnsureDataAccess();
            owner.EnsureDataAccess();
            Assert.Contains("另一个软件窗口", Assert.Throws<IOException>(other.EnsureDataAccess).Message);
            await owner.StopAsync();
            Assert.Throws<IOException>(other.EnsureDataAccess);
            await owner.DisposeAsync();
            other.EnsureDataAccess();
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}

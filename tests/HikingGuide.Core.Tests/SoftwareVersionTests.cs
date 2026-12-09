using System.Reflection;
using HikingGuide.Core.Software;

namespace HikingGuide.Core.Tests;

public sealed class SoftwareVersionTests
{
    [Fact]
    public void DisplayAndWindowsVersionsAreConsistent()
    {
        var assembly=typeof(SoftwareIdentity).Assembly;
        Assert.Equal("V2.0.0",SoftwareIdentity.DisplayVersion);
        Assert.Equal("易行徒步规划制作器 V2.0.0",SoftwareIdentity.DisplayTitle);
        Assert.Equal(new Version(2,0,0,0),assembly.GetName().Version);
        Assert.Equal("2.0.0.0",assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()!.Version);
    }
}

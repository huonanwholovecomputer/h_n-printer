namespace Hn.Update.Tests;

public class BuildVersionTests
{
    [Fact]
    public void Build_version_is_5_0_0_and_older_4_9_1_client_sees_it_as_newer()
    {
        Assert.Equal("5.0.0", BuildVersion.Current);
        Assert.Equal(BuildVersion.Required, BuildVersion.Current);
        Assert.True(UpdateService.IsNewerVersion("4.9.1", BuildVersion.Current));
        Assert.True(UpdateService.IsNewerVersion("4.9.1", "5.0.0"));
        Assert.False(UpdateService.IsNewerVersion(BuildVersion.Current, "4.9.1"));
        Assert.False(UpdateService.IsNewerVersion("5.0.0", BuildVersion.Current));
        Assert.True(UpdateService.IsNewerVersion("4.9.1", "4.9.2"));
        Assert.True(UpdateService.IsNewerVersion("4.9.9", "5.0.0"));
    }
}

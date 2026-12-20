using System.IO;
using Hn.Desktop.Preferences;

namespace Hn.Desktop.Tests;

public class StartupRegistrationTests
{
    [Fact]
    public void BuildCommand_quotes_full_path_and_supports_spaces()
    {
        var exe = Path.Combine(Path.GetTempPath(), "HN Printer Tool", "Hn.Desktop.exe");
        var command = StartupRegistration.BuildCommand(exe);
        Assert.Equal("\"" + Path.GetFullPath(exe) + "\"", command);
        Assert.True(StartupRegistration.CommandTargetsExe(command, exe));
        Assert.Throws<ArgumentException>(() => StartupRegistration.BuildCommand(" "));
    }

    [Theory]
    [InlineData("\"C:\\Apps\\Hn.Desktop.exe\"", "C:\\apps\\hn.desktop.exe", true)]
    [InlineData("\"C:\\Apps\\Hn.Desktop.exe\" --minimized", "C:\\Apps\\Hn.Desktop.exe", true)]
    [InlineData("C:\\Apps\\Hn.Desktop.exe", "C:\\Apps\\Hn.Desktop.exe", true)]
    [InlineData("C:\\Program Files\\HN\\Hn.Desktop.exe", "C:\\Program Files\\HN\\Hn.Desktop.exe", true)]
    [InlineData("C:\\Apps\\Hn.Desktop.exe --flag", "C:\\Apps\\Hn.Desktop.exe", true)]
    [InlineData("\"D:\\Other\\Hn.Desktop.exe\"", "C:\\Apps\\Hn.Desktop.exe", false)]
    [InlineData("", "C:\\Apps\\Hn.Desktop.exe", false)]
    [InlineData(null, "C:\\Apps\\Hn.Desktop.exe", false)]
    [InlineData("\"C:\\Apps\\Hn.Desktop.exe\"", "", false)]
    [InlineData("\"C:\\Apps\\Hn.Desktop.exe", "C:\\Apps\\Hn.Desktop.exe", false)]
    public void CommandTargetsExe_matches_quoted_unquoted_and_arguments(string? command, string exe, bool want)
    {
        Assert.Equal(want, StartupRegistration.CommandTargetsExe(command, exe));
    }

    [Fact]
    public void CurrentExecutablePath_is_absolute_and_non_empty()
    {
        var path = StartupRegistration.CurrentExecutablePath();
        Assert.False(string.IsNullOrWhiteSpace(path));
        Assert.True(Path.IsPathRooted(path));
    }
}

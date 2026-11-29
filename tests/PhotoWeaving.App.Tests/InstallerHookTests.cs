using Velopack;

namespace PhotoWeaving.App.Tests;

public sealed class InstallerHookTests
{
    // Program.Main runs the installer hooks before anything else. Outside an installation (portable copy,
    // development build, this test host) they must return without exiting the process or consuming the
    // application's own switches, so the start continues exactly as without an installer.
    [Fact]
    public void Installer_hooks_return_when_the_app_is_not_installed()
    {
        string[] args = [Program.ExitAfterSwitch, "6000", Program.StartupReportSwitch, "start.txt", Program.SoftwareSwitch];

        VelopackApp.Build().SetArgs(args).Run();

        Assert.Equal(
            new StartupOptions(true, 6000, "start.txt"),
            StartupOptions.Parse(args));
    }
}

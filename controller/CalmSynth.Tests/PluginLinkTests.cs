using Lightspeed.CalmSynth;
using Xunit;

namespace CalmSynth.Tests;

/// <summary>The junction in the CLAP folder follows the install the shell
/// runs, and touches nothing it did not make.</summary>
public sealed class PluginLinkTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "calmsynth-link-" + Guid.NewGuid().ToString("N"));
    private string Programs => Path.Combine(_dir, "programs");
    private string Clap => Path.Combine(_dir, "CLAP");
    private string Link => Path.Combine(Clap, PluginLink.LinkName);

    public void Dispose()
    {
        if (!Directory.Exists(_dir))
            return;
        // The junction first, alone, so the delete never walks through it.
        if (Directory.Exists(Link) && new DirectoryInfo(Link).LinkTarget is not null)
            Directory.Delete(Link);
        Directory.Delete(_dir, recursive: true);
    }

    private string Install(string version, string plugin)
    {
        var install = Path.Combine(Programs, "calmsynth", version);
        Directory.CreateDirectory(Path.Combine(install, PluginLink.FolderName));
        File.WriteAllText(Path.Combine(install, PluginLink.FolderName, PluginLink.FileName), plugin);
        return install;
    }

    private string Through() => File.ReadAllText(Path.Combine(Link, PluginLink.FileName));

    [Fact]
    public void TheLinkIsMadeAndFollowsAnUpdateAndARollback()
    {
        if (!OperatingSystem.IsWindows())
            return; // a junction is Windows\'; MacPluginsTests are the Mac\'s
        var first = Install("1.0.0", "first");
        var second = Install("1.1.0", "second");

        Assert.Null(PluginLink.Point(Programs, first, Clap));
        Assert.Equal("first", Through());
        Assert.Null(PluginLink.Point(Programs, second, Clap));
        Assert.Equal("second", Through());
        Assert.Null(PluginLink.Point(Programs, first, Clap));
        Assert.Equal("first", Through());
        // Moving it never touched what it pointed at.
        Assert.True(File.Exists(Path.Combine(second, PluginLink.FolderName, PluginLink.FileName)));
    }

    [Fact]
    public void AControllerOutsideTheProgramsFolderLeavesTheLinkAlone()
    {
        if (!OperatingSystem.IsWindows())
            return; // a junction is Windows\'; MacPluginsTests are the Mac\'s
        var build = Path.Combine(_dir, "bin");
        Directory.CreateDirectory(Path.Combine(build, PluginLink.FolderName));
        File.WriteAllText(Path.Combine(build, PluginLink.FolderName, PluginLink.FileName), "build");

        Assert.Null(PluginLink.Point(Programs, build, Clap));
        Assert.False(Directory.Exists(Link));
    }

    [Fact]
    public void AnInstallWithNoPluginLeavesTheLinkAlone()
    {
        if (!OperatingSystem.IsWindows())
            return; // a junction is Windows\'; MacPluginsTests are the Mac\'s
        var install = Path.Combine(Programs, "calmsynth", "1.0.0");
        Directory.CreateDirectory(install);

        Assert.Null(PluginLink.Point(Programs, install, Clap));
        Assert.False(Directory.Exists(Link));
    }

    [Fact]
    public void AFolderOfTheSameNameIsNotTouchedAndTheReasonIsSaid()
    {
        if (!OperatingSystem.IsWindows())
            return; // a junction is Windows\'; MacPluginsTests are the Mac\'s
        Directory.CreateDirectory(Link);
        File.WriteAllText(Path.Combine(Link, "mine.clap"), "the user's");

        Assert.Equal(
            $"CalmSynth's plugin was not put in the CLAP folder: {Link} is a folder of its own.",
            PluginLink.Point(Programs, Install("1.0.0", "first"), Clap));
        Assert.Equal("the user's", File.ReadAllText(Path.Combine(Link, "mine.clap")));
    }
}

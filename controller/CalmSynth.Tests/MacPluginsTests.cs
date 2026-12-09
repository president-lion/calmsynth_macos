using Lightspeed.CalmSynth;
using Xunit;

namespace CalmSynth.Tests;

/// <summary>On the Mac, the install's bundles are copied into Plug-Ins,
/// follow the install the shell runs, and nothing that is not
/// CalmSynth's is touched.</summary>
public sealed class MacPluginsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "calmsynth-plugins-" + Guid.NewGuid().ToString("N"));
    private string Programs => Path.Combine(_dir, "programs");
    private string PlugIns => Path.Combine(_dir, "Plug-Ins");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private static void Bundle(string bundle, string binary, string identifier = MacPlugins.BundleIdentifier)
    {
        Directory.CreateDirectory(Path.Combine(bundle, "Contents", "MacOS"));
        File.WriteAllText(Path.Combine(bundle, "Contents", "Info.plist"), $"<string>{identifier}</string>");
        var path = Path.Combine(bundle, "Contents", "MacOS", "CalmSynth");
        File.WriteAllText(path, binary);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private string Install(string version, string binary)
    {
        var install = Path.Combine(Programs, "calmsynth", version);
        foreach (var kind in MacPlugins.Kinds)
            Bundle(Path.Combine(install, kind.Folder, kind.Bundle), binary);
        return install;
    }

    private string Copied(MacPlugins.Kind kind) =>
        Path.Combine(PlugIns, kind.PlugInsFolder, kind.Bundle, "Contents", "MacOS", "CalmSynth");

    [Fact]
    public void EveryKindIsCopiedAndFollowsAnUpdateAndARollback()
    {
        var first = Install("1.0.0", "first");
        var second = Install("1.1.0", "second");

        Assert.Null(MacPlugins.Put(Programs, first, PlugIns));
        Assert.All(MacPlugins.Kinds, kind => Assert.Equal("first", File.ReadAllText(Copied(kind))));
        Assert.Null(MacPlugins.Put(Programs, second, PlugIns));
        Assert.All(MacPlugins.Kinds, kind => Assert.Equal("second", File.ReadAllText(Copied(kind))));
        Assert.Null(MacPlugins.Put(Programs, first, PlugIns));
        Assert.All(MacPlugins.Kinds, kind => Assert.Equal("first", File.ReadAllText(Copied(kind))));
        if (!OperatingSystem.IsWindows())
            Assert.True(File.GetUnixFileMode(Copied(MacPlugins.Kinds[0])).HasFlag(UnixFileMode.UserExecute));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(PlugIns, "CLAP"), "*.copying"));
    }

    [Fact]
    public void ACopyAlreadyTheSameIsLeftAsItIs()
    {
        var install = Install("1.0.0", "first");
        Assert.Null(MacPlugins.Put(Programs, install, PlugIns));
        var copied = Copied(MacPlugins.Kinds[0]);
        var written = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(copied, written);

        Assert.Null(MacPlugins.Put(Programs, install, PlugIns));
        Assert.Equal(written, File.GetLastWriteTimeUtc(copied));
    }

    [Fact]
    public void AControllerOutsideTheProgramsFolderLeavesPlugInsAlone()
    {
        var build = Path.Combine(_dir, "bin");
        Bundle(Path.Combine(build, "clap", "CalmSynth.clap"), "build");

        Assert.Null(MacPlugins.Put(Programs, build, PlugIns));
        Assert.False(Directory.Exists(PlugIns));
    }

    [Fact]
    public void ABundleOfTheSameNameThatIsNotCalmSynthsIsNotTouchedAndTheReasonIsSaid()
    {
        var theirs = Path.Combine(PlugIns, "CLAP", "CalmSynth.clap");
        Bundle(theirs, "the user's", identifier: "com.someone.else");

        Assert.Equal(
            $"CalmSynth's plugin was not put in CLAP: {theirs} is not CalmSynth's.",
            MacPlugins.Put(Programs, Install("1.0.0", "first"), PlugIns));
        Assert.Equal("the user's", File.ReadAllText(Path.Combine(theirs, "Contents", "MacOS", "CalmSynth")));
    }

    [Fact]
    public void ALinkWhereACopyGoesIsReplacedAndWhatItPointedAtKept()
    {
        if (OperatingSystem.IsWindows())
            return;
        var elsewhere = Path.Combine(_dir, "elsewhere", "CalmSynth.clap");
        Bundle(elsewhere, "linked");
        Directory.CreateDirectory(Path.Combine(PlugIns, "CLAP"));
        Directory.CreateSymbolicLink(Path.Combine(PlugIns, "CLAP", "CalmSynth.clap"), elsewhere);

        Assert.Null(MacPlugins.Put(Programs, Install("1.0.0", "first"), PlugIns));
        Assert.Equal("first", File.ReadAllText(Copied(MacPlugins.Kinds[0])));
        Assert.Null(new DirectoryInfo(Path.Combine(PlugIns, "CLAP", "CalmSynth.clap")).LinkTarget);
        Assert.Equal("linked", File.ReadAllText(Path.Combine(elsewhere, "Contents", "MacOS", "CalmSynth")));
    }
}

using Lightspeed.CalmSynth;
using Srui;
using Xunit;

namespace CalmSynth.Tests;

/// <summary>Saving the patch to a file: credited to the player where it
/// credits no one or them already, asked where it credits another, named
/// with the author's tag, and an unnamed patch named for its file (Rory,
/// 5 October 2026).</summary>
public sealed class SaveTests
{
    private const string Me = "Rory A. Michie (CalmComputers)";

    private sealed class FakeLink : ILink
    {
        public Queue<LinkEvent> Heard { get; } = new();
        public List<Command> Sent { get; } = [];
        public bool TryRead(out LinkEvent? item) => Heard.TryDequeue(out item);
        public bool Send(int connection, FromController message)
        {
            Sent.Add(((Request)message).Command);
            return true;
        }
        public void Dispose() { }
    }

    private static PatchMessage Patch(string? name, string? author, string? tag) => new(0, new Patch(
        name, 0,
        [
            new Module(1, "output", "output", "", true, false, Voicing.Global, true,
                [new Input("audio", true, true, 0, "", 0, true, Combines.Adds)], [], []),
        ],
        [],
        author, tag));

    /// <summary>The controller with one instance, called Bass by its host,
    /// playing <paramref name="patch"/>, over a folder where file dialogs
    /// open; the player's author and tag as given.</summary>
    private static (ShellTestUi, FakeLink) Start(
        IndexSandbox sandbox, PatchMessage patch, string? author = Me, string? tag = "CC")
    {
        var link = new FakeLink();
        var ui = new ShellTestUi(null, sandbox.Drives, CalmSynthProgram.Create(() => link, sandbox.Index));
        var settings = Settings(ui);
        (settings.PatchFolder, settings.Author, settings.AuthorTag) = (sandbox.Root, author, tag);
        ui.Spawn(CalmSynthProgram.ProgramName);
        link.Heard.Enqueue(new LinkEvent.Arrived(1, new Hello(Framing.Version, "CalmSynth", "0.1.0", "a", "Bass", [])));
        link.Heard.Enqueue(new LinkEvent.Patched(1, patch));
        ui.Wait(50);
        ui.Press("tab");
        ui.Drain();
        return (ui, link);
    }

    private static CalmSynthSettings Settings(ShellTestUi ui) =>
        ui.Shell.Settings.Get("calmsynth", CalmSynthJsonContext.Default.CalmSynthSettings);

    [Fact]
    public void AnUnnamedPatchIsNamedForItsFileWithoutTheTagAndCreditedToThePlayer()
    {
        using var sandbox = new IndexSandbox();
        var (ui, link) = Start(sandbox, Patch(null, null, null));
        using var _ui = ui;
        ui.Press("ctrl+s");
        // The file dialog, the name there already with the tag after it.
        ui.Press("tab");
        ui.Press("enter");
        Assert.Equal(
            [
                new RenameInstance("Bass"),
                new SetAuthor(Me, "CC"),
                new SavePatch(Path.Combine(sandbox.Root, "Bass CC.calmsynth")),
            ],
            link.Sent);
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(3, 0, null, null)));
        ui.Wait(50);
        ui.Expect("Saved.");
    }

    [Fact]
    public void APatchAlreadyThePlayersIsSavedWithNothingElseSent()
    {
        using var sandbox = new IndexSandbox();
        var (ui, link) = Start(sandbox, Patch("Sub", Me, "CC"));
        using var _ui = ui;
        ui.Press("ctrl+s");
        ui.Press("tab");
        ui.Press("enter");
        Assert.Equal([new SavePatch(Path.Combine(sandbox.Root, "Sub CC.calmsynth"))], link.Sent);
    }

    [Fact]
    public void AnothersPatchAsksWhoseItIsAndKeepingThemKeepsTheirTag()
    {
        using var sandbox = new IndexSandbox();
        var (ui, link) = Start(sandbox, Patch("Brutal Drops", "StaticMaster", "SM"));
        using var _ui = ui;
        ui.Press("ctrl+s");
        ui.Expect("Author list Keep StaticMaster");
        Assert.Empty(link.Sent);
        ui.Press("enter");
        ui.Press("tab");
        ui.Press("enter");
        Assert.Equal([new SavePatch(Path.Combine(sandbox.Root, "Brutal Drops SM.calmsynth"))], link.Sent);
    }

    [Fact]
    public void AnothersPatchChangedToThePlayersTakesTheirAuthorAndTag()
    {
        using var sandbox = new IndexSandbox();
        var (ui, link) = Start(sandbox, Patch("Brutal Drops", "StaticMaster", "SM"));
        using var _ui = ui;
        ui.Press("ctrl+s");
        ui.Press("down");
        ui.Expect($"Change to {Me}");
        ui.Press("enter");
        ui.Press("tab");
        ui.Press("enter");
        Assert.Equal(
            [
                new SetAuthor(Me, "CC"),
                new SavePatch(Path.Combine(sandbox.Root, "Brutal Drops CC.calmsynth")),
            ],
            link.Sent);
    }

    [Fact]
    public void EscapeFromTheQuestionSavesNothing()
    {
        using var sandbox = new IndexSandbox();
        var (ui, link) = Start(sandbox, Patch("Brutal Drops", "StaticMaster", "SM"));
        using var _ui = ui;
        ui.Press("ctrl+s");
        ui.Press("escape");
        ui.Wait(50);
        Assert.Empty(link.Sent);
    }

    [Fact]
    public void WithNoAuthorSetAnothersPatchKeepsTheirsUnasked()
    {
        using var sandbox = new IndexSandbox();
        var (ui, link) = Start(sandbox, Patch("Brutal Drops", "StaticMaster", "SM"), author: null, tag: null);
        using var _ui = ui;
        ui.Press("ctrl+s");
        ui.Press("tab");
        ui.Press("enter");
        Assert.Equal([new SavePatch(Path.Combine(sandbox.Root, "Brutal Drops SM.calmsynth"))], link.Sent);
    }

    [Fact]
    public void SetAuthorAsksForBothAndAnEmptyBoxClearsIt()
    {
        using var sandbox = new IndexSandbox();
        var (ui, _) = Start(sandbox, Patch("Sub", null, null), author: null, tag: null);
        using var _ui = ui;
        ui.Press("ctrl+shift+p");
        ui.Type("set author");
        ui.Press("enter");
        ui.Drain();
        ui.Type(Me);
        ui.Press("tab");
        ui.Type("CC");
        ui.Press("enter");
        Assert.Equal((Me, "CC"), (Settings(ui).Author, Settings(ui).AuthorTag));
        ui.Press("ctrl+shift+p");
        ui.Type("set author");
        ui.Press("enter");
        ui.Drain();
        ui.Press("tab");
        ui.Press("ctrl+a");
        ui.Press("delete");
        ui.Press("enter");
        Assert.Equal((Me, (string?)null), (Settings(ui).Author, Settings(ui).AuthorTag));
    }

    [Fact]
    public void SetDescriptionHoldsTheDescriptionAndAnEmptyBoxClearsIt()
    {
        using var sandbox = new IndexSandbox();
        var described = Patch("Sub", null, null);
        var (ui, link) = Start(sandbox, described with { Patch = described.Patch with { Description = "One\nTwo" } });
        using var _ui = ui;
        ui.Press("ctrl+shift+p");
        ui.Type("set description");
        ui.Press("enter");
        ui.Drain();
        ui.Press("ctrl+end");
        ui.Press("enter");
        ui.Type("Three");
        ui.Press("tab");
        ui.Press("enter");
        Assert.Equal([new SetDescription("One\nTwo\nThree")], link.Sent);
        ui.Press("ctrl+shift+p");
        ui.Type("set description");
        ui.Press("enter");
        ui.Drain();
        ui.Press("ctrl+a");
        ui.Press("delete");
        ui.Press("tab");
        ui.Press("enter");
        Assert.Equal(new SetDescription(null), link.Sent[^1]);
    }

    [Theory]
    [InlineData(@"C:\Patches\Brutal Drops SM.calmsynth", "SM", "Brutal Drops")]
    [InlineData(@"C:\Patches\Brutal Drops sm.calmsynth", "SM", "Brutal Drops")]
    [InlineData(@"C:\Patches\Brutal Drops.calmsynth", "SM", "Brutal Drops")]
    [InlineData(@"C:\Patches\Brutal Drops SM.calmsynth", null, "Brutal Drops SM")]
    [InlineData(@"C:\Patches\SM.calmsynth", "SM", "SM")]
    public void ANameIsTheFilesWithoutTheTag(string path, string? tag, string name) =>
        Assert.Equal(name, PatchView.NameOfFile(TestPaths.Native(path), tag));
}

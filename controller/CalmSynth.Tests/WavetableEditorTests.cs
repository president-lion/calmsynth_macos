using Lightspeed.CalmSynth;
using Srui;
using Xunit;

namespace CalmSynth.Tests;

/// <summary>The wavetable editor: what a reader hears as a table is
/// opened, walked, and changed, with the plugin played by the test.</summary>
public sealed class WavetableEditorTests
{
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

    private const uint Table = 2;

    private static Module Wavetable() => new(Table, "wavetable 1", "wavetable", "", false, false, Voicing.PerVoice, false,
        [
            new Input("pitch", true, false, 0, "semitones", 1, true, Combines.Adds),
            new Input("frame", false, false, 0, "", 0.1f, true, Combines.Adds),
        ],
        [new Output("audio", true, true, -1, 1)],
        [new Setting("table", new TableValue("sine to square"))]);

    private static Module Output() => new(1, "output", "output", "", true, false, Voicing.Global, true,
        [new Input("audio", true, true, 0, "", 0, true, Combines.Adds)], [], []);

    private static PatchMessage Patch(ulong revision, params Module[] modules) => new(revision, new Patch(
        null, 0, modules, []));

    private static FrameMeasure Sine => new(1, 0.7071f, 0, 1, 1, 1, 1);
    private static FrameMeasure Square => new(0.9f, 0.8f, 0, 3.325f, 500, 999, 1);

    /// <summary>A table of a sine and a square, read with one frame's
    /// harmonics: the sine's one, or the square's first three.</summary>
    private static TableReading Reading(uint frame, uint undo = 0, params FrameMeasure[] frames) => new(
        "sine to square", frames.Length > 0 ? frames : [Sine, Square], undo,
        frame == 1 ? new FrameReading(1, [1], [0]) : new FrameReading(frame, [1, 0, 0.3333f], [0.25f, 0, 0]));

    /// <summary>The controller with one instance, the cursor on its
    /// wavetable oscillator.</summary>
    private static (ShellTestUi, FakeLink) Start(params Module[] more)
    {
        var link = new FakeLink();
        var ui = new ShellTestUi(CalmSynthProgram.Create(() => link));
        ui.Spawn(CalmSynthProgram.ProgramName);
        link.Heard.Enqueue(new LinkEvent.Arrived(1, new Hello(Framing.Version, "CalmSynth", "0.1.0", "a", "Bass", [])));
        link.Heard.Enqueue(new LinkEvent.Patched(1, Patch(0, [Output(), Wavetable(), .. more])));
        ui.Wait(50);
        ui.Press("tab");
        ui.Press("down");
        return (ui, link);
    }

    /// <summary>The plugin's answer to the request numbered.</summary>
    private static void Answer(ShellTestUi ui, FakeLink link, ulong id, TableReading? table = null, string? error = null)
    {
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(id, 0, error, null, table)));
        ui.Wait(50);
    }

    /// <summary>The editor open on the table, the first frame read.</summary>
    private static (ShellTestUi, FakeLink) Open(params Module[] more)
    {
        var (ui, link) = Start(more);
        ui.Press("alt+e");
        Answer(ui, link, 1, Reading(1));
        return (ui, link);
    }

    [Fact]
    public void AltEOpensTheTableOnceItHasBeenRead()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Expect("wavetable 1 (6)");
        ui.Press("alt+e");
        Assert.Equal(new ReadTable(Table, 1), Assert.Single(link.Sent));
        // Nothing until there is a table to show.
        ui.ExpectNoSpeech();
        Answer(ui, link, 1, Reading(1));
        ui.Expect("Wavetable sine to square Frames list brightness 1, peak 1, 1 harmonic 1 of 2");
    }

    /// <summary>The editor open on a table read as `reads`: a filter table's
    /// two frames as responses, or a shaper table's as curves.</summary>
    private static (ShellTestUi, FakeLink) OpenReadAs(TableReads reads)
    {
        var (ui, link) = Start();
        ui.Press("alt+e");
        var said = reads == TableReads.Response
            ? new[] { "low pass, -6.0 dB at the cutoff, falls 24 dB an octave", "band pass, peak 0.0 dB at 1 times" }
            : new[] { "clean, the sound as it is", "symmetric, slope 3 at the middle, peak 1" };
        var frame = new FrameReading(1, [1, 0.5f, 0], [0, 0, 0],
            reads == TableReads.Curve ? [.. Enumerable.Range(0, 17).Select(k => -1 + k / 8f)] : null);
        Answer(ui, link, 1, new TableReading("sweep", [Sine, Square], 0, frame, reads,
            reads == TableReads.Response ? 24 : null, said));
        return (ui, link);
    }

    [Fact]
    public void AFilterTablesFramesAreSaidAsResponsesAndItsHarmonicsInDecibels()
    {
        var (ui, link) = OpenReadAs(TableReads.Response);
        using var _ui = ui;
        ui.Expect("Filter table sweep Frames list low pass, -6.0 dB at the cutoff, falls 24 dB an octave 1 of 2");
        ui.Press("tab");
        ui.Expect("Harmonics list 1, 0.0417 times the cutoff, 0.0 dB");
        ui.Press("down");
        ui.Expect("2, 0.0833 times the cutoff, -6.0 dB");
        ui.Press("down");
        ui.Expect("3, 0.125 times the cutoff, nothing");
        // A harmonic's gain is set in dB.
        ui.Press("up");
        ui.Press("enter");
        ui.Expect("Gain in dB edit selected -6.02");
        ui.Press("ctrl+a");
        ui.Type("-12");
        ui.Press("enter");
        var edit = Assert.IsType<HarmonicEdit>(Assert.IsType<EditTable>(link.Sent[^1]).Edit);
        Assert.Equal(0.2512, edit.Amplitude, 3);
    }

    [Fact]
    public void AShaperTablesFramesAreSaidAsCurvesAndItsPointsRead()
    {
        var (ui, link) = OpenReadAs(TableReads.Curve);
        using var _ui = ui;
        ui.Expect("Shaper table sweep Frames list clean, the sound as it is 1 of 2");
        ui.Press("tab");
        ui.Expect("Points list at -1, -1");
        ui.Press("end");
        ui.Expect("at 1, 1");
        var sent = link.Sent.Count;
        ui.Press("enter");
        ui.Expect(WavetableEditor.PointsAreRead);
        ui.Press("delete");
        ui.Expect(WavetableEditor.PointsAreRead);
        Assert.Equal(sent, link.Sent.Count);
    }

    [Fact]
    public void ImportAudioSlicesAFileAndThenLinesItUpAndPlaysItThrough()
    {
        WavetableEditor.TestImportPath = @"C:\Samples\vox.wav";
        try
        {
            var (ui, link) = OpenReadAs(TableReads.Response);
            using var _ui = ui;
            ui.Press("ctrl+i");
            ui.Expect("Slicing list envelope, the vowels without the pitch, for speech and singing");
            ui.Press("tab");
            ui.Press("ctrl+a");
            ui.Type("64");
            ui.Press("enter");
            Assert.Equal(new EditTable(Table, new ImportEdit(@"C:\Samples\vox.wav", Slicing.Envelope, 64, null, 1024)), link.Sent[^1]);
            // Once the table is in, what follows it.
            var asked = link.Sent.Count;
            Answer(ui, link, (ulong)asked);
            Assert.Equal(new AfterImport(Table, @"C:\Samples\vox.wav", Slicing.Envelope, null, true, true), link.Sent[^1]);
        }
        finally
        {
            WavetableEditor.TestImportPath = null;
        }
    }

    [Fact]
    public void ImportAudioIsATablesNotAnOscillators()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("ctrl+i");
        ui.Expect("Import audio is a filter table's or a shaper table's; for an oscillator, cut a recording into frames.");
    }

    [Fact]
    public void AShaperTablesImportSlicesByTimeOrPitchAndDoesNotLineUp()
    {
        WavetableEditor.TestImportPath = @"C:\Samples\hit.wav";
        try
        {
            var (ui, link) = OpenReadAs(TableReads.Curve);
            using var _ui = ui;
            ui.Press("ctrl+i");
            ui.Expect("Slicing list by time, any sound");
            ui.Press("enter");
            Assert.Equal(new EditTable(Table, new ImportEdit(@"C:\Samples\hit.wav", Slicing.Time, 256)), link.Sent[^1]);
            Answer(ui, link, (ulong)link.Sent.Count);
            Assert.Equal(new AfterImport(Table, @"C:\Samples\hit.wav", Slicing.Time, null, false, true), link.Sent[^1]);
        }
        finally
        {
            WavetableEditor.TestImportPath = null;
        }
    }

    [Fact]
    public void OffAWavetableOscillatorAltEIsNotTheEditors()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("up");
        ui.Expect("output (1)");
        ui.Press("alt+e");
        Assert.Empty(link.Sent);
    }

    [Fact]
    public void ThePaletteOnAWavetableOscillatorHasItsEditorHere()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Spoken();
        // The context-menu key: what is about the module under the cursor comes first.
        ui.Press("applications");
        Assert.StartsWith("All list Edit wavetable, alt e", Assert.Single(ui.Spoken()));
        ui.Press("enter");
        Assert.Equal(new ReadTable(Table, 1), Assert.Single(link.Sent));
    }

    [Fact]
    public void ATableThatCannotBeReadSaysWhy()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("alt+e");
        Answer(ui, link, 1, error: "that module has no wavetable");
        ui.Expect("that module has no wavetable");
    }

    [Fact]
    public void TheFramesAndTheHarmonicsOfTheOneUnderTheCursorAreWalked()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("down");
        ui.Expect("brightness 3.33, peak 0.9, 500 harmonics 2 of 2");
        // Its harmonics are asked for, and arrive without a word: the cursor is not on them.
        Assert.Equal(new ReadTable(Table, 2), link.Sent[^1]);
        Answer(ui, link, 2, Reading(2));
        ui.ExpectNoSpeech();
        ui.Press("tab");
        ui.Expect("Harmonics list 1, 1, phase 0.25");
        ui.Press("down");
        ui.Expect("2, 0");
        // Typed digits find a harmonic by its number.
        ui.Type("3");
        ui.Expect("3, 0.3333");
        ui.Press("end");
        ui.Expect("1024, 0");
        // Enter on a frame goes to its harmonics.
        ui.Press("shift+tab");
        ui.Press("enter");
        ui.Expect("Harmonics list 1024, 0");
    }

    [Fact]
    public void AChangeByAKeyIsHeardAsTheLineUnderTheCursorOnceItIsReadBack()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("ctrl+d");
        Assert.Equal(new EditTable(Table, new DuplicateEdit(1)), link.Sent[^1]);
        ui.ExpectNoSpeech();
        // The plugin replies, sends the patch, and is asked for the table again.
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(2, 1, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, Patch(1, Output(), Wavetable())));
        ui.Wait(50);
        ui.ExpectNoSpeech();
        Assert.Equal(new ReadTable(Table, 1), link.Sent[^1]);
        Answer(ui, link, 3, Reading(1, 1, Sine, Sine, Square));
        ui.Expect("brightness 1, peak 1, 1 harmonic 1 of 3");

        // Normalize, which here changes nothing: the line is said all the same.
        ui.Press("ctrl+n");
        Assert.Equal(new EditTable(Table, new NormalizeEdit(false)), link.Sent[^1]);
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(4, 2, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, Patch(2, Output(), Wavetable())));
        ui.Wait(50);
        Answer(ui, link, 5, Reading(1, 2, Sine, Sine, Square));
        ui.Expect("brightness 1, peak 1, 1 harmonic 1 of 3");

        // Delete takes the frame under the cursor away.
        ui.Press("delete");
        Assert.Equal(new EditTable(Table, new RemoveEdit(1, 1)), link.Sent[^1]);
    }

    [Fact]
    public void AFrameMovedTakesTheCursorWithIt()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("ctrl+up");
        ui.Expect("Already first.");
        ui.Press("ctrl+down");
        Assert.Equal(new EditTable(Table, new MoveEdit(1, 2)), link.Sent[^1]);
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(2, 1, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, Patch(1, Output(), Wavetable())));
        ui.Wait(50);
        // The harmonics asked for are those of where the frame went.
        Assert.Equal(new ReadTable(Table, 2), link.Sent[^1]);
        Answer(ui, link, 3, new TableReading("sine to square", [Square, Sine], 1, new FrameReading(2, [1], [0])));
        ui.Expect("brightness 1, peak 1, 1 harmonic 2 of 2");
    }

    [Fact]
    public void AFormulaIsTypedInADialogAndTheListIsHeardOnceAsItBecame()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("ctrl+h");
        ui.Expect("Amplitude formula edit blank with help");
        ui.Type("1 / h");
        ui.Press("tab");
        ui.Expect("Phase formula edit blank with help");
        ui.Press("tab");
        ui.Expect("Snippets list Shapes sine alt s");
        ui.Press("tab");
        ui.Expect("Second table: none button");
        ui.Press("tab");
        // The whole table, from its first frame to its last.
        ui.Expect("First frame edit selected 1");
        ui.Press("tab");
        ui.Expect("Last frame edit selected 2");
        ui.Press("enter");
        Assert.Equal(new EditTable(Table, new FormulaEdit(TableAbout.Harmonics, 1, 2, "1 / h")), link.Sent[^1]);
        // Held until the table has been read back.
        ui.ExpectNoSpeech();
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(2, 1, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, Patch(1, Output(), Wavetable())));
        ui.Wait(50);
        ui.ExpectNoSpeech();
        Answer(ui, link, 3, Reading(1, 1, Square, Square));
        ui.Expect("Frames list brightness 3.33, peak 0.9, 500 harmonics 1 of 2");

        // The formula is there to mend when the dialog is opened again.
        ui.Press("ctrl+h");
        ui.Expect("Amplitude formula edit selected 1 / h with help");
    }

    [Fact]
    public void ASnippetIsPutInTheFormulasBoxesByEnterAndTheBoxReadsIt()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("ctrl+h");
        ui.Type("1 / h");
        ui.Press("tab");
        ui.Type("rand");
        // The snippets are beside the formulas' boxes: after them, and before the frames.
        ui.Press("tab");
        ui.Expect("Snippets list Shapes sine alt s");
        // Typed letters find one by its name.
        ui.Type("pu");
        ui.Expect("pulse, a quarter wide");
        // Enter puts its formulas in the boxes, both, and goes to the first, which reads it.
        ui.Press("enter");
        ui.Expect("Amplitude formula edit selected 4 / (pi * h) * sin(pi * h * 0.25) with help");
        ui.Press("tab");
        ui.Expect("Phase formula edit selected 0.25 with help");
        // Control+Z in a box brings back what it held.
        ui.Press("ctrl+z");
        ui.Expect("rand");
        ui.Press("ctrl+y");
        ui.Expect("0.25");
        ui.Press("enter");
        Assert.Equal(new EditTable(Table, new FormulaEdit(
            TableAbout.Harmonics, 1, 2, "4 / (pi * h) * sin(pi * h * 0.25)", "0.25")), link.Sent[^1]);
    }

    [Fact]
    public void ASnippetThatChangesWhatIsThereLeavesThePhaseFormulaBlank()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("ctrl+h");
        ui.Press("tab");
        ui.Type("0.25");
        // Alt+S goes to the snippets from anywhere in the dialog.
        ui.Press("alt+s");
        ui.Expect("Snippets list Shapes sine alt s");
        ui.Type("dull");
        // Into another group: it is said.
        ui.Expect("Filtering dull by 6 dB an octave");
        ui.Press("enter");
        ui.Expect("Amplitude formula edit selected a * db(-6 * log2(h)) with help");
        ui.Press("tab");
        ui.Expect("Phase formula edit blank with help");
        ui.Press("enter");
        Assert.Equal(new EditTable(Table, new FormulaEdit(TableAbout.Harmonics, 1, 2, "a * db(-6 * log2(h))")), link.Sent[^1]);
    }

    [Fact]
    public void AWaveFormulaHasItsOwnSnippets()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("ctrl+f");
        ui.Press("tab");
        ui.Expect("Snippets list Shapes sine alt s");
        ui.Press("end");
        ui.Expect("With the second table morphing to the second table, over the frames");
        ui.Press("left");
        ui.Expect("Changing over the frames sync sweep of the first frame, over the frames");
        ui.Press("enter");
        ui.Expect("Wave formula edit selected wave(x * (1 + 3 * z), 1) with help");
        // Enter in the box is still OK's.
        ui.Press("enter");
        Assert.Equal(new EditTable(Table, new FormulaEdit(TableAbout.Wave, 1, 2, "wave(x * (1 + 3 * z), 1)")), link.Sent[^1]);
    }

    [Fact]
    public void TheSnippetsAreInGroupsThatRightAndLeftGoBy()
    {
        var (ui, _) = Open();
        using var _ui = ui;
        ui.Press("ctrl+h");
        ui.Press("alt+s");
        ui.Expect("Snippets list Shapes sine alt s");
        ui.Press("right");
        ui.Expect("Shapes over the frames saw dulling to a sine, over the frames");
        ui.Press("right");
        ui.Expect("Filtering keep the first 32 harmonics");
        ui.Press("left");
        ui.Expect("Shapes over the frames saw dulling to a sine, over the frames");
        // Down and Up go an item at a time, across the groups.
        ui.Press("up");
        ui.Expect("Shapes a formant about the eighth harmonic");
        ui.Press("up");
        ui.Expect("only the octaves, each 6 dB down");
    }

    [Fact]
    public void ASnippetOverTheFramesOnAOneFrameRangeMakesSixtyFour()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("ctrl+h");
        ui.Press("alt+s");
        ui.Press("tab");
        ui.Press("tab");
        ui.Press("tab");
        ui.Type("1");
        ui.Spoken();
        // A shape of one frame leaves the range as it is.
        ui.Press("alt+s");
        ui.Spoken();
        ui.Press("enter");
        ui.Expect("Amplitude formula edit selected h == 1 with help");
        ui.Press("alt+s");
        ui.Press("right");
        ui.Spoken();
        ui.Press("enter");
        ui.Expect("Last frame 64, for a formula over the frames.",
            "Amplitude formula edit selected 1 / h ^ (1 + 2 * z) with help");
        ui.Press("enter");
        Assert.Equal(new EditTable(Table, new FormulaEdit(TableAbout.Harmonics, 1, 64, "1 / h ^ (1 + 2 * z)", "0")), link.Sent[^1]);
    }

    [Fact]
    public void AFilterTableOffersResponsesAndAShaperTableCurves()
    {
        var (ui, link) = OpenReadAs(TableReads.Response);
        using (ui)
        {
            ui.Press("ctrl+h");
            ui.Press("tab");
            ui.Press("tab");
            ui.Expect("Snippets list Filters low pass, 12 dB an octave alt s");
            ui.Type("comb, g");
            ui.Expect("Combs comb, glassy and ringing");
            ui.Press("enter");
            ui.Expect("Amplitude formula edit selected 0.03 / sqrt(1.9409 - 1.94 * cos(tau * r)) / sqrt(1 + (r / 12) ^ 4) with help");
            // A response leaves the phases as they are.
            ui.Press("enter");
            Assert.Equal(new EditTable(Table, new FormulaEdit(TableAbout.Harmonics, 1, 2,
                "0.03 / sqrt(1.9409 - 1.94 * cos(tau * r)) / sqrt(1 + (r / 12) ^ 4)")), link.Sent[^1]);
        }
        (ui, link) = OpenReadAs(TableReads.Curve);
        using (ui)
        {
            ui.Press("ctrl+f");
            ui.Press("tab");
            ui.Expect("Snippets list Curves straight through alt s");
            ui.Type("so");
            ui.Expect("soft clip");
            ui.Press("enter");
            ui.Expect("Wave formula edit selected tanh(3 * u) / tanh(3) with help");
        }
    }

    [Fact]
    public void AFormulaRefusedSaysWhyAndThenWhereThePlayerIs()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("ctrl+f");
        ui.Expect("Wave formula edit blank with help");
        ui.Type("sin(tau * q)");
        ui.Press("enter");
        Assert.Equal(new EditTable(Table, new FormulaEdit(TableAbout.Wave, 1, 2, "sin(tau * q)")), link.Sent[^1]);
        Answer(ui, link, 2, error: "there is no q in a wave formula");
        ui.Expect("there is no q in a wave formula", "Frames list brightness 1, peak 1, 1 harmonic 1 of 2");
    }

    [Fact]
    public void ASecondTableIsChosenFromThePatchAndSentWithTheFormulasThatReadIt()
    {
        var other = Wavetable() with { Id = 3, Name = "wavetable 2", Settings = [new Setting("table", new TableValue("vowels"))] };
        var (ui, link) = Open(other);
        using var _ui = ui;
        ui.Press("ctrl+h");
        ui.Type("if(a2 > 0.001, a, 0)");
        ui.Press("tab");
        ui.Press("tab");
        ui.Press("tab");
        ui.Expect("Second table: none button");
        ui.Press("enter");
        ui.Expect("list None");
        ui.Press("down");
        // Every other module with a table, by its name and its table's.
        ui.Expect("wavetable 2, vowels");
        ui.Press("down");
        ui.Expect("From a file");
        ui.Press("up");
        ui.Press("enter");
        ui.Expect("Second table: wavetable 2 button");
        ui.Press("tab");
        ui.Press("enter");
        Assert.Equal(new EditTable(Table, new FormulaEdit(TableAbout.Harmonics, 1, 2, "if(a2 > 0.001, a, 0)",
            With: new SecondTableOfModule(3))), link.Sent[^1]);

        // Kept, and sent only with a formula that reads it.
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(2, 1, null, null)));
        Answer(ui, link, 3, Reading(1, 1));
        ui.Press("ctrl+f");
        ui.Type("sin(tau * x)");
        ui.Press("tab");
        ui.Press("tab");
        ui.Expect("Second table: wavetable 2 button");
        ui.Press("tab");
        ui.Press("enter");
        Assert.Equal(new EditTable(Table, new FormulaEdit(TableAbout.Wave, 1, 2, "sin(tau * x)")), link.Sent.Last(sent => sent is EditTable));
    }

    [Fact]
    public void ASecondTableIsAFileOpenedWhereThisKindOfTableWasLast()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        WavetableEditor.TestSecondPath = TestPaths.Native(@"C:\Tables\vowels.wav");
        try
        {
            ui.Press("ctrl+f");
            ui.Type("wave2(x + 0.2 * w)");
            ui.Press("tab");
            ui.Press("tab");
            ui.Press("enter");
            ui.Expect("list None");
            ui.Press("end");
            ui.Press("enter");
            ui.Expect("Second table: vowels button");
            ui.Press("tab");
            ui.Press("enter");
            Assert.Equal(new EditTable(Table, new FormulaEdit(TableAbout.Wave, 1, 2, "wave2(x + 0.2 * w)",
                With: new SecondTableFromFile(TestPaths.Native(@"C:\Tables\vowels.wav")))), link.Sent[^1]);
        }
        finally
        {
            WavetableEditor.TestSecondPath = null;
        }
    }

    [Fact]
    public void ARangeThatIsNotOneKeepsTheDialogOpenAndSaysWhy()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("ctrl+f");
        ui.Type("x");
        ui.Press("tab");
        ui.Press("tab");
        ui.Press("tab");
        ui.Type("3");
        ui.Press("enter");
        ui.Expect("Last frame: a whole number from 3 to 1024.");
        Assert.Single(link.Sent);
    }

    [Fact]
    public void FramesAreSortedByAMeasureOrAFormula()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("ctrl+t");
        ui.Expect("Sort by list brightness");
        ui.Press("down");
        ui.Expect("level");
        ui.Press("tab");
        ui.Expect("Greatest first check box not checked");
        ui.Press("space");
        ui.Press("enter");
        Assert.Equal(new EditTable(Table, new SortEdit(1, 2, "rms", true)), link.Sent[^1]);
    }

    [Fact]
    public void ControlShiftNNormalizesEachFrame()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("ctrl+shift+n");
        Assert.Equal(new EditTable(Table, new NormalizeEdit(true)), link.Sent[^1]);
    }

    [Fact]
    public void ThePatchIsResampledForALengthThatIsRemembered()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        // Serum's bar to begin with: 2 minims, tempo synced, the whole table to its peak.
        ui.Press("ctrl+r");
        ui.Expect("Length edit selected 2");
        ui.Press("enter");
        Assert.Equal(new EditTable(Table, new ResampleEdit(2, true, 256, 0.8f)), link.Sent[^1]);
        Answer(ui, link, 2, error: "the patch played nothing, so the table is as it was");
        // Seconds, by the check box off, and left at the patch's level.
        ui.Press("ctrl+r");
        ui.Type("3.9");
        ui.Press("tab");
        ui.Expect("Tempo sync, length in minims check box checked");
        ui.Press("space");
        ui.Press("tab");
        ui.Press("tab");
        ui.Press("tab");
        ui.Expect("Normalize list whole table");
        ui.Press("down");
        ui.Press("enter");
        Assert.Equal(new EditTable(Table, new ResampleEdit(3.9, false, 256, 0.8f, null, ResampleNormalize.Off)), link.Sent[^1]);
        Answer(ui, link, 3, error: "the patch played nothing, so the table is as it was");
        ui.Press("ctrl+r");
        ui.Expect("Length edit selected 3.9");
        ui.Press("tab");
        ui.Expect("Tempo sync, length in minims check box not checked");
        ui.Press("tab");
        ui.Press("tab");
        ui.Press("tab");
        ui.Expect("Normalize list off");
    }

    [Fact]
    public void AResampleTakesAPreRollThatIsRemembered()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("ctrl+r");
        ui.Press("tab");
        ui.Press("tab");
        ui.Press("tab");
        ui.Expect("Pre-roll seconds edit selected 0");
        ui.Type("3.5");
        ui.Press("enter");
        Assert.Equal(new EditTable(Table, new ResampleEdit(2, true, 256, 0.8f, 3.5)), link.Sent[^1]);
        Answer(ui, link, 2, error: "the patch played nothing, so the table is as it was");
        ui.Press("ctrl+r");
        ui.Press("tab");
        ui.Press("tab");
        ui.Press("tab");
        ui.Expect("Pre-roll seconds edit selected 3.5");
        ui.Type("soon");
        ui.Press("enter");
        ui.Expect("Pre-roll seconds: a number of seconds, such as 3.5, or a range to draw from, such as 2-8.");
    }

    [Fact]
    public void APreRollIsSecondsNothingOrARangeDrawnFrom()
    {
        Assert.Equal((3.5, false), WavetableEditor.PreRollOf("3.5"));
        Assert.Equal((0.0, false), WavetableEditor.PreRollOf(" "));
        var drawn = WavetableEditor.PreRollOf("2-8", new Random(7));
        Assert.NotNull(drawn);
        Assert.True(drawn.Value.Drawn);
        Assert.InRange(drawn.Value.Seconds, 2, 8);
        Assert.Null(WavetableEditor.PreRollOf("8-2"));
        Assert.Null(WavetableEditor.PreRollOf("61"));
        Assert.Null(WavetableEditor.PreRollOf("-1"));
    }

    [Fact]
    public void F2RenamesTheTableAndSaysSoOnceItIsDone()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("f2");
        ui.Expect("Name edit selected sine to square");
        ui.Type("vowel a");
        ui.Press("enter");
        Assert.Equal(new EditTable(Table, new RenameEdit("vowel a")), link.Sent[^1]);
        // Nothing until the plugin has renamed it: not the frames first.
        ui.ExpectNoSpeech();
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(2, 1, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, Patch(1, Output(), Wavetable())));
        ui.Wait(50);
        ui.Expect("Renamed.");
        Assert.Equal(new ReadTable(Table, 1), link.Sent[^1]);
        Answer(ui, link, 3, Reading(1, 1) with { Name = "vowel a" });
        ui.Expect("Frames list brightness 1, peak 1, 1 harmonic 1 of 2");

        // The name it has is the one in the box, and left as it is nothing is asked.
        ui.Press("f2");
        ui.Expect("Name edit selected vowel a");
        var sent = link.Sent.Count;
        ui.Press("enter");
        Assert.Equal(sent, link.Sent.Count);
        ui.Expect("Frames list brightness 1, peak 1, 1 harmonic 1 of 2");

        // A name of nothing keeps the dialog open.
        ui.Press("f2");
        ui.Press("backspace");
        ui.Press("enter");
        ui.Expect("Name: a name has something in it.");
        Assert.Equal(sent, link.Sent.Count);
    }

    [Fact]
    public void AHarmonicIsSetInADialogAndSilencedByDelete()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("tab");
        ui.Expect("Harmonics list 1, 1");
        ui.Press("down");
        ui.Press("enter");
        ui.Expect("Amplitude edit selected 0");
        ui.Type("0.5");
        ui.Press("tab");
        ui.Expect("Phase edit selected 0");
        ui.Type("0.25");
        ui.Press("enter");
        Assert.Equal(new EditTable(Table, new HarmonicEdit(1, 2, 0.5, 0.25)), link.Sent[^1]);
        Answer(ui, link, 2, error: "busy");
        ui.Press("up");
        ui.Press("delete");
        Assert.Equal(new EditTable(Table, new HarmonicEdit(1, 1, 0, 0)), link.Sent[^1]);
    }

    [Fact]
    public void UndoSaysWhenThereIsNothingAndAsksWhenThereIs()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("ctrl+z");
        ui.Expect("Nothing to undo.");
        Assert.Single(link.Sent);
        link.Heard.Enqueue(new LinkEvent.Patched(1, Patch(1, Output(), Wavetable())));
        ui.Wait(50);
        Answer(ui, link, 2, Reading(1, undo: 1));
        ui.Press("ctrl+z");
        Assert.Equal(new EditTable(Table, new UndoEdit()), link.Sent[^1]);
    }

    [Fact]
    public void HearingAFramePutsTheOscillatorThereAndPlaysTheNote()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("down");
        ui.Press("ctrl+p");
        Assert.Equal(new SetRest(Table, 1, 1), link.Sent[^2]);
        var played = Assert.IsType<Play>(link.Sent[^1]);
        Assert.Equal([new PlayedNote(0, 48, 0.8f), new PlayedNote(0.75, 48, null)], played.Notes);
        ui.ExpectNoSpeech();
    }

    [Fact]
    public void TheEditorClosesWhenItsModuleGoes()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        link.Heard.Enqueue(new LinkEvent.Patched(1, Patch(1, Output())));
        ui.Wait(50);
        ui.Expect("Bass tree view output (1)");
    }

    [Fact]
    public void TheCommandsAreInThePaletteFromEitherList()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("tab");
        ui.Press("ctrl+shift+p");
        ui.Type("normalize each");
        ui.Press("enter");
        Assert.Equal(new EditTable(Table, new NormalizeEdit(true)), link.Sent[^1]);
    }

    [Fact]
    public void FlatteningAsksItsSlopeAmountAndWidthAndRefusesOneOutOfRange()
    {
        var (ui, link) = Open();
        using var _ui = ui;
        ui.Press("ctrl+shift+p");
        ui.Type("flatten");
        ui.Press("enter");
        ui.Expect("Slope in dB an octave edit selected -6");
        ui.Press("tab");
        ui.Type("2");
        ui.Press("enter");
        ui.Expect("Amount: from 0 to 1.");
        var sent = link.Sent.Count;
        ui.Press("shift+tab");
        ui.Type("-3");
        ui.Press("tab");
        ui.Type("0.5");
        ui.Press("enter");
        Assert.Equal(sent + 1, link.Sent.Count);
        Assert.Equal(new EditTable(Table, new FlattenEdit(1, 2, -3, 0.5, 0.5)), link.Sent[^1]);
    }

    [Fact]
    public void LinesAreSaidToFourFigures()
    {
        Assert.Equal("silent", WavetableEditor.FrameLine(new FrameMeasure(0, 0, 0, 0, 0, 0, 0)));
        Assert.Equal("0.3333", WavetableEditor.Short(1.0 / 3));
        Assert.Equal("1235", WavetableEditor.Short(1234.567));
        Assert.Equal("0.0001235", WavetableEditor.Short(0.000123456));
        Assert.Equal("7, 0", WavetableEditor.HarmonicLine(null, 7));
        // A phase a rounding short of a whole turn is no phase.
        Assert.Equal("1, 0.5", WavetableEditor.HarmonicLine(new FrameReading(1, [0.5f], [0.99996f]), 1));
    }
}

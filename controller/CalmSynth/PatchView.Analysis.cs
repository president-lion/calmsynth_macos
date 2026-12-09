using System.Globalization;
using System.Text;
using Srui;

namespace Lightspeed.CalmSynth;

/// <summary>The analysis commands (docs/controller/dialogs.md, section
/// 11): each runs one of the command line's measures, on the instance or
/// on files, in the background, and shows what it said as a tree. The
/// last report is kept, to be shown again, saved, and opened again.</summary>
internal sealed partial class PatchView
{
    /// <summary>What runs the command line; the command line itself where
    /// none is given.</summary>
    internal ICommandLine? CommandLine { get; set; }

    /// <summary>The last report, which Show report opens again.</summary>
    private Report? _report;

    /// <summary>The measure running: its job, the report's title, and what
    /// it has said so far.</summary>
    private (IJob Job, string Title, StringBuilder Said)? _measuring;

    private bool _compareAlign = true;
    private bool _compareLevel = true;

    /// <summary>The instance, as a report names it.</summary>
    private string Named => _tree?.Name ?? "the patch";

    /// <summary>A step as --notes takes it: the key's number and the seconds held.</summary>
    private static string Step(byte key, double held) =>
        $"{key}:{held.ToString("0.###", CultureInfo.InvariantCulture)}";

    // ── The commands ──

    /// <summary>Analyze: the patch played at a note, measured.</summary>
    private void Analyze() =>
        AskNoteAndSeconds(null, (key, held) =>
            Measure($"Analysis of {Named} at {KeyNames.Name(key)}", "Analysing.",
                ["analyze", "--notes", Step(key, held), "--tree"]));

    /// <summary>Partials: the partials of the patch played at a note.</summary>
    private void Partials() =>
        AskNoteAndSeconds(null, (key, held) =>
            Measure($"Partials of {Named} at {KeyNames.Name(key)}", "Analysing.",
                ["partials", "--notes", Step(key, held), "--tree"]));

    /// <summary>Movement: the movement within the patch played at a note.</summary>
    private void Movement() =>
        AskNoteAndSeconds(null, (key, held) =>
            Measure($"Movement of {Named} at {KeyNames.Name(key)}", "Analysing.",
                ["movement", "--notes", Step(key, held), "--tree"]));

    /// <summary>Tap: the input or output under the cursor, heard as the
    /// patch plays a note, and then the sound measured.</summary>
    private void Tap()
    {
        if (TapOf(Cursor) is not var (text, said))
        {
            App.Announce("Stand on an input or an output to tap it.");
            return;
        }
        AskNoteAndSeconds(null, (key, held) =>
            Measure($"Tap of {said} in {Named} at {KeyNames.Name(key)}", "Tapping.",
                ["analyze", "--tap", text, "--notes", Step(key, held), "--tree"]));
    }

    /// <summary>A port as --tap names it, "osc 1 pitch in", and as the
    /// report's title says it; null off a port.</summary>
    private (string Text, string Said)? TapOf(PatchNode? node)
    {
        if (node is null || ModuleOf(node) is not { } module)
            return null;
        switch (node.Part)
        {
            case Part.Input when node.Port < module.Inputs.Count:
            {
                var said = $"{module.Name} {module.Inputs[(int)node.Port].Shown}";
                return ($"{said} in", said);
            }
            case Part.Output when node.Port < module.Outputs.Count:
            {
                var said = $"{module.Name} {module.Outputs[(int)node.Port].Name}";
                return ($"{said} out", said);
            }
            default:
                return null;
        }
    }

    /// <summary>Compare: a recording, then the note and seconds, with
    /// whether the two are lined up and brought to one loudness.</summary>
    private void Compare() => PickRecording(target =>
    {
        CheckBox? align = null;
        CheckBox? level = null;
        AskNoteAndSeconds(dialog =>
        {
            align = new CheckBox(dialog, "Line up the starts", _compareAlign);
            level = new CheckBox(dialog, "Match loudness", _compareLevel);
        }, (key, held) =>
        {
            _compareAlign = align?.Checked ?? true;
            _compareLevel = level?.Checked ?? true;
            var arguments = new List<string> { "compare", "--against", target, "--notes", Step(key, held), "--tree" };
            if (!_compareAlign)
                arguments.Add("--no-align");
            if (!_compareLevel)
                arguments.Add("--no-level");
            Measure($"{Named} against {Path.GetFileName(target)} at {KeyNames.Name(key)}", "Comparing.", arguments);
        });
    });

    /// <summary>Differ: a recording, then the one it is compared with; the
    /// first is called the patch in what is said.</summary>
    private void Differ() => PickRecording(first => PickRecording(target =>
        Measure($"{Path.GetFileName(first)} against {Path.GetFileName(target)}", "Comparing.",
            ["differ", first, "--against", target, "--tree"], onInstance: false)));

    /// <summary>Show report: the last report again.</summary>
    private void ShowLastReport()
    {
        if (_report is { } report)
            ShowReport(report);
        else
            App.Announce(_measuring is null ? "No report yet." : "Still measuring.");
    }

    /// <summary>Open report: a saved report, shown.</summary>
    private void OpenReport()
    {
        if (Files is null)
        {
            App.Announce("Files cannot be browsed here.");
            return;
        }
        Files.PushOpenFile(Folder(Settings.ReportFolder), path =>
        {
            if (path is null)
                return;
            Settings.ReportFolder = Path.GetDirectoryName(path);
            if (Report.Read(path) is not { } report)
            {
                App.Announce($"{Path.GetFileName(path)} is not a report.");
                return;
            }
            _report = report;
            AfterClosing(() => ShowReport(report));
        });
    }

    /// <summary>A recording from the file browser, from where the fit's
    /// targets were last chosen; the tests' target where one is set.</summary>
    private void PickRecording(Action<string> then)
    {
        if (TestTargetPath is { } test)
        {
            then(test);
            return;
        }
        if (Files is null)
        {
            App.Announce("Files cannot be browsed here.");
            return;
        }
        Files.PushOpenFile(Folder(Settings.FitFolder ?? Settings.RenderFolder), path =>
        {
            if (path is null)
                return;
            Settings.FitFolder = Path.GetDirectoryName(path);
            AfterClosing(() => then(path));
        });
    }

    // ── Running ──

    /// <summary>Runs the command line with the arguments, on the instance
    /// unless told not to, and says it has begun; the report comes on the
    /// ticker.</summary>
    private void Measure(string title, string doing, IReadOnlyList<string> arguments, bool onInstance = true)
    {
        if (_measuring is not null)
        {
            App.Announce("Still measuring; wait for it.");
            return;
        }
        var runner = CommandLine;
        if (runner is null)
        {
            if (Fitting.FindCommandLine(Settings.CommandLine) is not { } exe)
            {
                App.Announce($"{Fitting.CommandLineName} is not found.");
                return;
            }
            runner = new ProcessCommandLine(exe);
        }
        var all = new List<string>();
        if (onInstance)
        {
            if (InstanceName is not { } instance)
            {
                App.Announce("The instance has no name to measure it by.");
                return;
            }
            all.AddRange(["--instance", instance]);
        }
        all.AddRange(arguments);
        IJob job;
        try
        {
            job = runner.Run(all);
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            App.Announce($"The command line did not start: {error.Message}");
            return;
        }
        _measuring = (job, title, new StringBuilder());
        App.Announce(doing);
    }

    /// <summary>Takes up what the measure has said, on the ticker, and
    /// shows the report when it ends: at once, or, with a dialog open, when
    /// the player asks for it.</summary>
    private void TakeMeasure()
    {
        if (_measuring is not var (job, title, said))
            return;
        while (job.TryRead(out var line))
            said.AppendLine(line);
        if (!job.Ended)
            return;
        _measuring = null;
        var failure = job.Failure;
        job.Dispose();
        if (failure is not null)
        {
            var first = failure.Split('\n')[0].Trim();
            App.Announce($"Not measured: {first}");
            return;
        }
        if (Report.Parse(title, said.ToString()) is not { } report)
        {
            App.Announce("Not measured: the command line gave no report.");
            return;
        }
        _report = report;
        if (App.HasOpenDialog)
            App.Announce("Measured; the report is ready.");
        else
            ShowReport(report);
    }

    /// <summary>The report as a tree, with Save report beside it.</summary>
    private void ShowReport(Report report)
    {
        var dialog = App.OpenDialog();
        var tree = new TreeView(dialog, report.Title, report.Tree());
        var save = new Button(dialog, "Save report");
        save.Activated += () => SaveReport(report);
        tree.Focus();
        dialog.AnnounceOpened();
    }

    /// <summary>Writes the report as JSON where the player says, named for
    /// its title.</summary>
    private void SaveReport(Report report)
    {
        if (Files is null)
        {
            App.Announce("Files cannot be browsed here.");
            return;
        }
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string(report.Title.Select(c => invalid.Contains(c) ? ' ' : c).ToArray()) + ".json";
        Files.PushSaveFile(Folder(Settings.ReportFolder), name, path =>
        {
            if (path is null)
                return;
            if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                path += ".json";
            Settings.ReportFolder = Path.GetDirectoryName(path);
            try
            {
                File.WriteAllText(path, report.Json());
                App.Announce("Saved.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                App.Announce($"Not saved: {error.Message}");
            }
        });
    }
}

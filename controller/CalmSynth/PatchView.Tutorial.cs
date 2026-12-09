using System.Text;
using System.Text.Json;
using Lightspeed.Core;
using Srui;

namespace Lightspeed.CalmSynth;

/// <summary>Guided tutorials (docs/controller/dialogs.md, section 12): a
/// factory tutorial opened from its file, read a line at a time, the
/// player's patch checked against the tutorial's at each step by the
/// command line (docs/cli/tutorial.md), what is left said in a box.</summary>
internal sealed partial class PatchView
{
    /// <summary>For the tests, which have no file browser: the tutorial
    /// Open tutorial takes, without asking.</summary>
    internal static string? TestTutorialPath;

    /// <summary>A line of the tutorial: a step's text where Step is set,
    /// and whether that step starts afresh or from a shipped patch.</summary>
    private sealed record TutorialLine(string Text, bool Heading, int? Step, bool Starts);

    /// <summary>The tutorial open, and the line the player is on.</summary>
    private sealed class Tutorial(string path, string title, int steps, List<TutorialLine> lines)
    {
        public string Path { get; } = path;
        public string Title { get; } = title;
        public int Steps { get; } = steps;
        public List<TutorialLine> Lines { get; } = lines;
        public int At { get; set; }
        public TutorialLine Line => Lines[At];
    }

    private Tutorial? _tutorial;

    /// <summary>The command line running for the tutorial, what it has said,
    /// and what is done with it once it ends well.</summary>
    private (IJob Job, StringBuilder Said, Action<string> Then)? _guiding;

    private void AddTutorialCommands(CommandSet commands)
    {
        commands.Add(new Lightspeed.Core.Command
        {
            Name = "Open tutorial",
            Category = "Tutorial",
            Binding = KeyCombo.WithCtrl(Key.Char('g')),
            Execute = OpenTutorial,
        });
        commands.Add(new Lightspeed.Core.Command
        {
            Name = "Next in tutorial",
            Category = "Tutorial",
            Here = () => _tutorial is not null,
            Binding = KeyCombo.WithCtrl(Key.Enter),
            Execute = () => NextInTutorial(skip: false),
        });
        commands.Add(new Lightspeed.Core.Command
        {
            Name = "Skip tutorial step",
            Category = "Tutorial",
            Here = () => _tutorial is not null,
            Binding = KeyCombo.CtrlShift(Key.Enter),
            Execute = () => NextInTutorial(skip: true),
        });
        commands.Add(new Lightspeed.Core.Command
        {
            Name = "Tutorial hints",
            Category = "Tutorial",
            Here = () => _tutorial is not null,
            Binding = KeyCombo.WithCtrl(Key.Char('/')),
            Execute = TutorialHints,
        });
        commands.Add(new Lightspeed.Core.Command
        {
            Name = "Close tutorial",
            Category = "Tutorial",
            Here = () => _tutorial is not null,
            Execute = () =>
            {
                App.Announce(_tutorial is null ? "No tutorial is open." : $"Closed {_tutorial.Title}.");
                _tutorial = null;
            },
        });
    }

    /// <summary>Open tutorial: a tutorial's file, its lines read by the
    /// command line, and its first line said.</summary>
    private void OpenTutorial()
    {
        void Open(string path) =>
            Guide(["tutorial", "steps", path, "--json"], onInstance: false, "Opening.", said =>
            {
                if (ReadTutorial(path, said) is not { } tutorial)
                {
                    App.Announce("Not opened: the command line gave no tutorial.");
                    return;
                }
                _tutorial = tutorial;
                Arrive();
            });
        if (TestTutorialPath is { } test)
        {
            Open(test);
            return;
        }
        if (Files is null)
        {
            App.Announce("Files cannot be browsed here.");
            return;
        }
        Files.PushOpenFile(Folder(Settings.TutorialFolder), path =>
        {
            if (path is null)
                return;
            Settings.TutorialFolder = Path.GetDirectoryName(path);
            AfterClosing(() => Open(path));
        });
    }

    /// <summary>The tutorial as `tutorial steps --json` says it; null where
    /// it says none.</summary>
    private static Tutorial? ReadTutorial(string path, string said)
    {
        try
        {
            var root = JsonDocument.Parse(said).RootElement;
            var lines = new List<TutorialLine>();
            foreach (var line in root.GetProperty("lines").EnumerateArray())
                lines.Add(new TutorialLine(
                    line.GetProperty("text").GetString() ?? "",
                    line.TryGetProperty("heading", out var heading) && heading.GetBoolean(),
                    line.TryGetProperty("step", out var step) ? step.GetInt32() : null,
                    line.TryGetProperty("starts", out var starts) && starts.GetBoolean()));
            if (lines.Count == 0)
                return null;
            return new Tutorial(path, root.GetProperty("title").GetString() ?? "", root.GetProperty("steps").GetInt32(), lines);
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Says the line the player is on. A step that starts afresh
    /// or from a shipped patch has its patch put in place first.</summary>
    private void Arrive()
    {
        if (_tutorial is not { } tutorial)
            return;
        var line = tutorial.Line;
        if (line is { Step: { } step, Starts: true })
            Guide(["tutorial", "begin", tutorial.Path, Number(step)], onInstance: true, null,
                _ => App.Announce($"Patch replaced. {line.Text}"));
        else
            App.Announce(line.Text);
    }

    /// <summary>Next in tutorial: past a line that is no step's; past a
    /// step once the patch is the tutorial's, or with skip, the tutorial's
    /// patch put in place; otherwise what is left, in the hints box.</summary>
    private void NextInTutorial(bool skip)
    {
        if (_tutorial is not { } tutorial)
        {
            App.Announce("No tutorial is open; Ctrl+G opens one.");
            return;
        }
        if (tutorial.Line.Step is not { } step)
        {
            Advance();
            return;
        }
        if (skip)
        {
            Guide(["tutorial", "end", tutorial.Path, Number(step)], onInstance: true, null, _ => Advance());
            return;
        }
        Check(step, (done, _) =>
        {
            if (done)
                Advance();
            else
                ShowHints();
        });
    }

    /// <summary>On to the next line, said; at the last, the tutorial's end.</summary>
    private void Advance()
    {
        if (_tutorial is not { } tutorial)
            return;
        if (tutorial.At + 1 >= tutorial.Lines.Count)
        {
            App.Announce($"End of {tutorial.Title}.");
            return;
        }
        tutorial.At++;
        Arrive();
    }

    /// <summary>Tutorial hints: the line the player is on, and on a step,
    /// everything left to do, a line to each.</summary>
    private void TutorialHints()
    {
        if (_tutorial is not { } tutorial)
        {
            App.Announce("No tutorial is open; Ctrl+G opens one.");
            return;
        }
        if (tutorial.Line.Step is { } step)
            Check(step, (_, _) => ShowHints());
        else
            ShowHintsBox(tutorial, []);
    }

    /// <summary>The hints of the last check, in the box.</summary>
    private void ShowHints()
    {
        if (_tutorial is { } tutorial)
            ShowHintsBox(tutorial, _hints);
    }

    private List<string> _hints = [];

    private void ShowHintsBox(Tutorial tutorial, IReadOnlyList<string> hints)
    {
        var text = new StringBuilder(tutorial.Line.Text);
        if (tutorial.Line.Step is { } step)
        {
            text.Append("\n\n");
            if (hints.Count == 0)
                text.Append("Nothing left to do; Ctrl+Enter goes on.");
            else
                text.Append(string.Join("\n", hints));
        }
        var title = tutorial.Line.Step is { } number ? $"{tutorial.Title}, step {number} of {tutorial.Steps}" : tutorial.Title;
        App.ShowStatus(title, text.ToString());
    }

    /// <summary>Checks the patch against the tutorial's at the end of the
    /// step. Modules of the right kinds under other names are given the
    /// tutorial's, and the patch checked again, once.</summary>
    private void Check(int step, Action<bool, IReadOnlyList<string>> then, bool renamed = false)
    {
        if (_tutorial is not { } tutorial)
            return;
        Guide(["tutorial", "check", tutorial.Path, Number(step), "--json"], onInstance: true, null, said =>
        {
            if (ReadCheck(said) is not var (done, hints, renames))
            {
                App.Announce("Not checked: the command line gave no hints.");
                return;
            }
            if (!renamed && renames.Count > 0 && GiveNames(renames))
            {
                Check(step, then, renamed: true);
                return;
            }
            _hints = hints;
            then(done, hints);
        });
    }

    /// <summary>Gives modules the tutorial's names; whether any was sent.</summary>
    private bool GiveNames(IReadOnlyList<(string From, string To)> renames)
    {
        var any = false;
        foreach (var (from, to) in renames)
            if (_patch?.Modules.FirstOrDefault(m => m.Name == from) is { } module)
                any |= Send(new Rename(module.Id, to));
        return any;
    }

    private static (bool Done, List<string> Hints, List<(string From, string To)> Renames)? ReadCheck(string said)
    {
        try
        {
            var root = JsonDocument.Parse(said).RootElement;
            var hints = root.GetProperty("hints").EnumerateArray().Select(h => h.GetString() ?? "").ToList();
            var renames = root.TryGetProperty("renames", out var list)
                ? list.EnumerateArray()
                    .Select(r => (r.GetProperty("from").GetString() ?? "", r.GetProperty("to").GetString() ?? ""))
                    .ToList()
                : [];
            return (root.GetProperty("done").GetBoolean(), hints, renames);
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string Number(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Runs the command line for the tutorial, on the instance
    /// where asked, saying `doing` where given; what it says goes to `then`
    /// once it ends well, on the ticker.</summary>
    private void Guide(IReadOnlyList<string> arguments, bool onInstance, string? doing, Action<string> then)
    {
        if (_guiding is not null)
        {
            App.Announce("Still checking; wait for it.");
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
                App.Announce("The instance has no name to check it by.");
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
        _guiding = (job, new StringBuilder(), then);
        if (doing is not null)
            App.Announce(doing);
    }

    /// <summary>Takes up what the tutorial's command line has said, on the
    /// ticker, and hands it on when it ends.</summary>
    private void TakeGuide()
    {
        if (_guiding is not var (job, said, then))
            return;
        while (job.TryRead(out var line))
            said.AppendLine(line);
        if (!job.Ended)
            return;
        _guiding = null;
        var failure = job.Failure;
        job.Dispose();
        if (failure is not null)
        {
            App.Announce($"Tutorial: {failure.Split('\n')[0].Trim()}");
            return;
        }
        then(said.ToString());
    }
}

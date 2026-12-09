using System.Globalization;
using System.Text.Json;
using Lightspeed.Core;
using Srui;

namespace Lightspeed.CalmSynth;

/// <summary>The fitter in the controller (docs/controller/dialogs.md,
/// section 10): Ctrl+Space chooses what is fitted, each with its own
/// options; Ctrl+A sets the fit up and starts it; it runs on a copy of the
/// patch, says what it is doing, plays what it has come to as it comes
/// nearer, and is kept in the patch or not.</summary>
internal sealed partial class PatchView
{
    /// <summary>What is chosen for fitting, by node.</summary>
    private readonly Dictionary<string, FitPick> _picks = [];

    /// <summary>The flows whose makers' choices for fitting are taken up
    /// already, so that one left out stays out.</summary>
    private readonly HashSet<uint> _fitSeeded = [];

    /// <summary>The fit's setup as last set, kept for the next.</summary>
    private readonly List<FitTarget> _fitTargets = [];
    private double _fitMinutes = 3;
    private double _fitVolume = 25;
    private bool _fitWorst;
    private bool _fitLevel = true;

    /// <summary>The instance's name, which the command line finds it by.</summary>
    internal string? InstanceName { get; set; }

    /// <summary>A channel to play the fit's best on; none in a host without audio.</summary>
    internal Func<IAudioChannel?>? OpenAudio { get; set; }

    /// <summary>What starts a fit; the command line where none is given.</summary>
    internal IFitRunner? FitRunner { get; set; }

    /// <summary>For the tests, which have no file browser: the recording a
    /// new target takes, without asking.</summary>
    internal static string? TestTargetPath;

    /// <summary>The fit running, and what it has said.</summary>
    private Fit? _fit;

    private sealed class Fit
    {
        public required IJob Job { get; init; }
        public required Dialog Dialog { get; init; }
        public required ListBox Lines { get; init; }
        /// <summary>The list's lines, changed in place, so that a change
        /// is not read as a new list.</summary>
        public required List<ListItem> Items { get; init; }
        public required Button Keep { get; init; }
        public required Button Discard { get; init; }
        public required IReadOnlyList<FitPick> Picks { get; init; }
        public IAudioChannel? Audio { get; init; }
        /// <summary>Each number chosen as it stood when the fit began, to
        /// tell whether the player changed it while it ran.</summary>
        public required Dictionary<string, double> Began { get; init; }
        public int Budget { get; set; }
        public int Quarter { get; set; }
        public double? HeardFrom { get; set; }
        public double? Heard { get; set; }
        public DateTime LastSaid { get; set; } = DateTime.MinValue;
        /// <summary>The done line, once it has come.</summary>
        public JsonElement? Done { get; set; }
        public bool Keeping { get; set; }
    }

    /// <summary>Whether a node is chosen for fitting, said by the tree as
    /// checked.</summary>
    private void MarkPick(PatchNode node) =>
        node.Checked = _picks.ContainsKey(node.Key) || _picks.ContainsKey(node.Key + "<") ? true : null;

    /// <summary>Ctrl+Space: chooses the node under the cursor for fitting, or
    /// changes or takes back what was chosen, through its options.</summary>
    private void ChooseForFit()
    {
        if (Cursor is not { } node || ModuleOf(node) is not { } module)
        {
            App.Announce("Nothing here can be fitted.");
            return;
        }
        _picks.TryGetValue(node.Key, out var was);
        switch (node.Part)
        {
            case Part.Input when node.Port < module.Inputs.Count && !module.Inputs[(int)node.Port].Audio:
            {
                var input = module.Inputs[(int)node.Port];
                AskNumberPick(node, was as NumberPick, module.Name, input.Name, input.Unit, input.Rest);
                return;
            }
            case Part.Setting when module.Settings.FirstOrDefault(s => s.Name == node.Setting) is { } setting:
                switch (setting.Value)
                {
                    case NumberValue number:
                        AskNumberPick(node, was as NumberPick, module.Name, setting.Name, number.Unit, number.Value);
                        return;
                    case ChoiceValue choice:
                        AskChoicePick(node, was as ChoicePick, module.Name, setting.Name, choice.Options);
                        return;
                    case SwitchValue:
                        AskChoicePick(node, was as ChoicePick, module.Name, setting.Name, ["off", "on"]);
                        return;
                    case WholeValue whole when whole.Most - whole.Least < 16:
                        AskChoicePick(node, was as ChoicePick, module.Name, setting.Name,
                            [.. Enumerable.Range(0, (int)(whole.Most - whole.Least) + 1).Select(n => (whole.Least + n).ToString(CultureInfo.InvariantCulture))]);
                        return;
                    case TableValue:
                        AskTablePick(node, was as TablePick, module.Name);
                        return;
                }
                break;
            case Part.Connection when node.Link is { Modulation: { } modulation } link
                                      && _patch?.Modules.FirstOrDefault(m => m.Id == modulation) is { } through:
                AskDepthPick(node, through.Name, link);
                return;
        }
        App.Announce("This can't be fitted.");
    }

    /// <summary>Chooses what the makers of the flows shown here chose for
    /// fitting (a control's `fitted`, docs/engine/flows.md, section 8), each
    /// flow once: when the patch is loaded, or the flow inserted. A number
    /// control by its rest, an exposed input by the input's.</summary>
    private void SeedFitPicks(Patch patch)
    {
        var flows = patch.Modules.Where(m => m.Kind == "flow" && m.Flow == InFlow).Select(m => m.Id).ToList();
        foreach (var control in patch.Modules)
        {
            if (control is not { Flow: { } flow, Face: { Fit: { } fit } face } || !flows.Contains(flow) || _fitSeeded.Contains(flow))
                continue;
            var (module, part) = face.Kind == FaceKind.Exposed
                ? (patch.Modules.FirstOrDefault(m => m.Id == face.Exposes), face.Part)
                : (control, control.Inputs.FirstOrDefault()?.Name);
            var port = module?.Inputs.ToList().FindIndex(i => i.Name == part && !i.Audio) ?? -1;
            if (module is null || port < 0)
                continue;
            var input = module.Inputs[port];
            var key = $"m{module.Id}i{port}";
            var confidence = fit.Confidence switch { "low" => Confidence.Low, "high" => Confidence.High, _ => Confidence.Middle };
            _picks[key] = new NumberPick(key, module.Name, input.Name, input.Unit, fit.Lowest, fit.Highest,
                Math.Clamp(input.Rest, fit.Lowest, fit.Highest), confidence);
        }
        _fitSeeded.UnionWith(flows);
    }

    /// <summary>Where a number's range starts: by octaves either side for
    /// hertz and seconds, otherwise its own size either side.</summary>
    private static (double Low, double High) DefaultRange(string unit, double value)
    {
        if (value > 0 && unit is "Hz" or "seconds" or "ms" or "milliseconds")
            return (value / 4, value * 4);
        var reach = Math.Max(Math.Abs(value), 1);
        return (value - reach, value + reach);
    }

    private static bool Parse(string text, out double value, string unit = "") =>
        Values.TryParse(text, unit, out value);

    /// <summary>A number's options: lowest, highest, expected, confidence;
    /// and Leave out where it is chosen already.</summary>
    private void AskNumberPick(PatchNode node, NumberPick? was, string module, string what, string unit, double now)
    {
        var (low, high) = was is null ? DefaultRange(unit, now) : (was.Low, was.High);
        var dialog = App.OpenDialog();
        var lowest = new EditBox(dialog, "lowest", Fitting.Number(low));
        var highest = new EditBox(dialog, "highest", Fitting.Number(high));
        var expected = new EditBox(dialog, "expected", Fitting.Number(was?.Expected ?? now));
        var confidence = new ListBox(dialog, "confidence", ["low", "middle", "high"])
        {
            SelectedIndex = (int)(was?.Confidence ?? Confidence.Middle),
        };
        var ok = new Button(dialog, "Fit it");
        ok.Activated += () =>
        {
            if (!Parse(lowest.Text, out var l, unit) || !Parse(highest.Text, out var h, unit) || !Parse(expected.Text, out var e, unit))
            {
                App.Announce("Not a number.");
                return;
            }
            if (l >= h)
            {
                App.Announce("The lowest is under the highest.");
                return;
            }
            dialog.Close();
            _picks[node.Key] = new NumberPick(node.Key, module, what, unit, l, h, Math.Clamp(e, l, h), (Confidence)confidence.SelectedIndex);
            MarkPick(node);
        };
        LeaveOut(dialog, node, was);
        App.SetPrimary(ok);
        lowest.Focus();
        dialog.AnnounceOpened();
    }

    /// <summary>A modulation's depth: its minimum and its maximum, each a
    /// number of its own to the fit.</summary>
    private void AskDepthPick(PatchNode node, string modulation, PatchLink link)
    {
        var keys = (Min: node.Key + "<", Max: node.Key + ">");
        var wasLow = _picks.GetValueOrDefault(keys.Min) as NumberPick;
        var wasHigh = _picks.GetValueOrDefault(keys.Max) as NumberPick;
        var reach = Math.Max(Math.Max(Math.Abs(link.Minimum), Math.Abs(link.Maximum)), 1) * 2;
        var dialog = App.OpenDialog();
        var minLow = new EditBox(dialog, "minimum, lowest", Fitting.Number(wasLow?.Low ?? link.Minimum - reach));
        var minHigh = new EditBox(dialog, "minimum, highest", Fitting.Number(wasLow?.High ?? link.Minimum + reach));
        var maxLow = new EditBox(dialog, "maximum, lowest", Fitting.Number(wasHigh?.Low ?? link.Maximum - reach));
        var maxHigh = new EditBox(dialog, "maximum, highest", Fitting.Number(wasHigh?.High ?? link.Maximum + reach));
        var confidence = new ListBox(dialog, "confidence", ["low", "middle", "high"])
        {
            SelectedIndex = (int)(wasLow?.Confidence ?? Confidence.Middle),
        };
        var ok = new Button(dialog, "Fit it");
        ok.Activated += () =>
        {
            if (!Parse(minLow.Text, out var a) || !Parse(minHigh.Text, out var b)
                || !Parse(maxLow.Text, out var c) || !Parse(maxHigh.Text, out var d))
            {
                App.Announce("Not a number.");
                return;
            }
            if (a >= b || c >= d)
            {
                App.Announce("Each lowest is under its highest.");
                return;
            }
            dialog.Close();
            var sure = (Confidence)confidence.SelectedIndex;
            _picks[keys.Min] = new NumberPick(keys.Min, modulation, "minimum", "", a, b, Math.Clamp(link.Minimum, a, b), sure);
            _picks[keys.Max] = new NumberPick(keys.Max, modulation, "maximum", "", c, d, Math.Clamp(link.Maximum, c, d), sure);
            MarkPick(node);
        };
        if (wasLow is not null)
        {
            var leave = new Button(dialog, "Leave out");
            leave.Activated += () =>
            {
                dialog.Close();
                _picks.Remove(keys.Min);
                _picks.Remove(keys.Max);
                MarkPick(node);
            };
        }
        App.SetPrimary(ok);
        minLow.Focus();
        dialog.AnnounceOpened();
    }

    /// <summary>A setting's options: each the fit may try, all at first.</summary>
    private void AskChoicePick(PatchNode node, ChoicePick? was, string module, string setting, IReadOnlyList<string> options)
    {
        var dialog = App.OpenDialog();
        var items = options.Select(o => new ListItem(o) { Checked = was is null || was.Options.Contains(o) }).ToList();
        var list = new ListBox(dialog, "options to try", items, multiSelect: true, toggleWithSpace: true);
        var ok = new Button(dialog, "Fit it");
        ok.Activated += () =>
        {
            var tried = items.Where(i => i.Checked == true).Select(i => i.Value ?? "").ToList();
            if (tried.Count < 2)
            {
                App.Announce("Check two options or more.");
                return;
            }
            dialog.Close();
            _picks[node.Key] = new ChoicePick(node.Key, module, setting, tried);
            MarkPick(node);
        };
        LeaveOut(dialog, node, was);
        App.SetPrimary(ok);
        list.Focus();
        dialog.AnnounceOpened();
    }

    /// <summary>A table's options: frames, smoothing, whether the frames'
    /// levels may differ, and how much of each target it is solved from.</summary>
    private void AskTablePick(PatchNode node, TablePick? was, string module)
    {
        var dialog = App.OpenDialog();
        var frames = new EditBox(dialog, "frames", (was?.Frames ?? 8).ToString(CultureInfo.InvariantCulture));
        var smooth = new EditBox(dialog, "smoothing", Fitting.Number(was?.Smooth ?? 0.1));
        var levels = new CheckBox(dialog, "Frames' levels may differ", was?.Levels ?? false);
        var until = new EditBox(dialog, "solved from the first seconds, empty for all", was?.Until is { } u ? Fitting.Number(u) : "");
        var ok = new Button(dialog, "Fit it");
        ok.Activated += () =>
        {
            if (!int.TryParse(frames.Text.Trim(), out var f) || f < 1 || !Parse(smooth.Text, out var s) || s < 0)
            {
                App.Announce("Frames are a whole number from 1, smoothing a number from 0.");
                return;
            }
            double? seconds = null;
            if (until.Text.Trim().Length > 0)
            {
                if (!Parse(until.Text, out var t) || t <= 0)
                {
                    App.Announce("Not a number of seconds.");
                    return;
                }
                seconds = t;
            }
            dialog.Close();
            foreach (var other in _picks.Values.OfType<TablePick>().Where(t => t.Key != node.Key).ToList())
            {
                _picks.Remove(other.Key);
                if (_nodes.TryGetValue(other.Key, out var otherNode))
                    MarkPick(otherNode);
            }
            _picks[node.Key] = new TablePick(node.Key, module, f, s, levels.Checked, seconds);
            MarkPick(node);
        };
        LeaveOut(dialog, node, was);
        App.SetPrimary(ok);
        frames.Focus();
        dialog.AnnounceOpened();
    }

    private void LeaveOut(Dialog dialog, PatchNode node, FitPick? was)
    {
        if (was is null)
            return;
        var leave = new Button(dialog, "Leave out");
        leave.Activated += () =>
        {
            dialog.Close();
            _picks.Remove(node.Key);
            MarkPick(node);
        };
    }

    /// <summary>What the fit is given: a depth chosen counts as its minimum
    /// and maximum, and nothing chosen on a node now gone.</summary>
    private List<FitPick> Picks() => [.. _picks
        .Where(p => _nodes.ContainsKey(p.Key.EndsWith('<') || p.Key.EndsWith('>') ? p.Key[..^1] : p.Key))
        .Select(p => p.Value)];

    // ── Setting it up ──

    /// <summary>Ctrl+A: the fit's setup, then the fit.</summary>
    private void SetUpFit()
    {
        if (_fit is not null)
        {
            _fit.Lines.Focus();
            return;
        }
        var picks = Picks();
        if (picks.Count == 0)
        {
            App.Announce("Nothing is chosen to fit.");
            return;
        }
        var dialog = App.OpenDialog();
        _ = new ListBox(dialog, "to fit", [.. picks.Select(p => p.Said)]);
        var targets = new ListBox(dialog, "targets", [.. _fitTargets.Select(t => t.Said)]);
        var add = new Button(dialog, "Add target");
        var remove = new Button(dialog, "Remove target");
        var minutes = new EditBox(dialog, "minutes", Fitting.Number(_fitMinutes));
        var volume = new Slider(dialog, "volume", _fitVolume, 0, 100, 1, 10, "%");
        var worst = new CheckBox(dialog, "Fit the worst note", _fitWorst);
        var level = new CheckBox(dialog, "Match loudness", _fitLevel);
        var start = new Button(dialog, "Start");
        void Refresh() => targets.SetItems([.. _fitTargets.Select(t => t.Said)]);
        // With a target added, Start is what comes next.
        add.Activated += () => AddTarget(() =>
        {
            Refresh();
            start.Focus();
        });
        remove.Activated += () =>
        {
            if (targets.SelectedIndex is var i and >= 0 && i < _fitTargets.Count)
            {
                _fitTargets.RemoveAt(i);
                Refresh();
            }
        };
        start.Activated += () =>
        {
            if (_fitTargets.Count == 0)
            {
                App.Announce("Add a target first.");
                return;
            }
            if (!Parse(minutes.Text, out var m) || m <= 0)
            {
                App.Announce("Not a number of minutes.");
                return;
            }
            _fitMinutes = m;
            _fitVolume = volume.Number;
            _fitWorst = worst.Checked;
            _fitLevel = level.Checked;
            dialog.Close();
            AfterClosing(() => StartFit(picks));
        };
        App.SetPrimary(start);
        (_fitTargets.Count == 0 ? (Widget)add : start).Focus();
        dialog.AnnounceOpened();
    }

    /// <summary>A recording, then the note it is of: as --notes writes a
    /// step, "C4", or held for so long, "C4:0.95".</summary>
    private void AddTarget(Action then)
    {
        void Ask(string path)
        {
            var dialog = App.OpenDialog();
            var note = new EditBox(dialog, "note, and :seconds held", KeyNames.Name(Math.Clamp(Settings.RenderNote ?? 48, 0, 127)).Replace(" sharp", "#").Replace(" ", ""));
            var ok = new Button(dialog, "OK");
            ok.Activated += () =>
            {
                var text = note.Text.Trim();
                if (text.Length == 0)
                    return;
                dialog.Close();
                _fitTargets.Add(new FitTarget(text, path));
                then();
            };
            App.SetPrimary(ok);
            note.Focus();
            dialog.AnnounceOpened();
        }
        if (TestTargetPath is { } test)
        {
            Ask(test);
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
            AfterClosing(() => Ask(path));
        });
    }

    // ── Running ──

    private void StartFit(List<FitPick> picks)
    {
        var runner = FitRunner;
        if (runner is null)
        {
            if (Fitting.FindCommandLine(Settings.CommandLine) is not { } exe)
            {
                App.Announce($"{Fitting.CommandLineName} is not found.");
                return;
            }
            runner = new ProcessFitRunner(exe);
        }
        if (InstanceName is not { } instance)
        {
            App.Announce("The instance has no name to fit it by.");
            return;
        }
        var folder = Path.Combine(Path.GetTempPath(), "CalmSynth fit", instance);
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
            Directory.CreateDirectory(folder);
        }
        catch (IOException)
        {
        }
        var setup = Path.Combine(folder, "setup.json");
        File.WriteAllText(setup, Fitting.Setup(picks, _fitTargets, _fitMinutes, _fitWorst, _fitLevel, Fitting.Threads, folder));
        IJob job;
        try
        {
            job = runner.Start(instance, setup);
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            App.Announce($"The fit did not start: {error.Message}");
            return;
        }
        var dialog = App.OpenDialog();
        // A line for how far it has come, and one for each number chosen.
        var items = new List<ListItem> { new("starting") };
        items.AddRange(picks.OfType<NumberPick>().Select(p => new ListItem($"{p.Module} {p.What}")));
        var lines = new ListBox(dialog, "fit", items);
        var volume = new Slider(dialog, "volume", _fitVolume, 0, 100, 1, 10, "%");
        var keep = new Button(dialog, "Stop and keep");
        var discard = new Button(dialog, "Stop and discard");
        var audio = OpenAudio?.Invoke();
        if (audio is not null)
            audio.Volume = (float)(_fitVolume / 100);
        volume.Changed += () =>
        {
            _fitVolume = volume.Number;
            if (audio is not null)
                audio.Volume = (float)(volume.Number / 100);
        };
        var began = new Dictionary<string, double>();
        foreach (var pick in picks.OfType<NumberPick>())
            if (CurrentNumber(pick) is { } now)
                began[pick.Key] = now;
        var fit = new Fit
        {
            Job = job,
            Dialog = dialog,
            Lines = lines,
            Items = items,
            Keep = keep,
            Discard = discard,
            Picks = picks,
            Audio = audio,
            Began = began,
        };
        _fit = fit;
        keep.Activated += () =>
        {
            if (fit.Done is null)
            {
                fit.Keeping = true;
                job.Stop();
                App.Announce("Stopping; it keeps what it has found.");
                return;
            }
            KeepFit(fit);
        };
        discard.Activated += () =>
        {
            EndFit(fit);
            App.Announce("Discarded.");
        };
        dialog.Dismissed += () =>
        {
            if (_fit == fit)
                EndFit(fit);
        };
        lines.Focus();
        dialog.AnnounceOpened();
    }

    /// <summary>Takes up what the fit has said, on the ticker.</summary>
    private void TakeFit()
    {
        if (_fit is not { } fit)
            return;
        for (var i = 0; i < 64 && fit.Job.TryRead(out var line); i++)
        {
            JsonElement root;
            try
            {
                root = JsonDocument.Parse(line).RootElement.Clone();
            }
            catch (JsonException)
            {
                continue;
            }
            Heard(fit, root);
            if (_fit != fit)
                return;
        }
        if (fit.Job.Ended && fit.Done is null)
        {
            fit.Lines.SetItems(["The fit ended without a result."]);
            App.Announce("The fit ended without a result.");
            fit.Done = default(JsonElement);
        }
    }

    private static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static double? Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    /// <summary>A parameter as the running list says it: what it is doing,
    /// and where it is.</summary>
    private static string Favours(JsonElement p)
    {
        var unit = Text(p, "unit");
        var at = Fitting.Number(Num(p, "best") ?? 0) + (unit.Length > 0 ? " " + unit : "");
        return Text(p, "state") switch
        {
            "settled" => $"{Text(p, "name")}: settled near {at}",
            "little difference" => $"{Text(p, "name")}: makes little difference, {at}",
            _ => $"{Text(p, "name")}: searching, best {at}",
        };
    }

    private void Heard(Fit fit, JsonElement line)
    {
        switch (Text(line, "kind"))
        {
            case "started":
                fit.Budget = (int)(Num(line, "budget") ?? 0);
                break;
            case "choice":
                fit.Items[0].Value = $"trying options, {Num(line, "done"):0} of {Num(line, "of"):0}: {Text(line, "options")}";
                fit.Lines.Suppress();
                break;
            case "generation":
            {
                var evaluations = Num(line, "evaluations") ?? 0;
                var share = fit.Budget > 0 ? evaluations / fit.Budget : 0;
                if (Num(line, "heard") is { } heard)
                {
                    fit.HeardFrom ??= heard;
                    fit.Heard = heard;
                }
                fit.Items[0].Value = $"{Math.Min(100, share * 100):0} percent, heard {(fit.Heard is { } h ? $"{h:0.0} dB apart" : "not yet")}";
                if (line.TryGetProperty("parameters", out var ps) && ps.ValueKind == JsonValueKind.Array)
                {
                    var each = ps.EnumerateArray().Select(Favours).ToList();
                    for (var i = 0; i < each.Count && i + 1 < fit.Items.Count; i++)
                        fit.Items[i + 1].Value = each[i];
                }
                // The list changes every generation: it is read when the
                // player moves in it, and the fit speaks only at its quarters.
                fit.Lines.Suppress();
                var quarter = (int)Math.Floor(Math.Min(share, 0.99) * 4);
                if (quarter > fit.Quarter)
                {
                    fit.Quarter = quarter;
                    App.Announce($"{quarter * 25} percent; {(fit.Heard is { } q ? $"{q:0.0} dB apart" : "measuring")}.");
                }
                break;
            }
            case "listen":
            {
                var heard = Num(line, "heard") ?? 0;
                fit.Heard = heard;
                if (fit.Audio is { } audio && Text(line, "file") is { Length: > 0 } file)
                {
                    try
                    {
                        audio.Stop();
                        audio.Load(file);
                        audio.Play();
                    }
                    catch (Srui.Audio.AudioException)
                    {
                    }
                }
                if ((DateTime.UtcNow - fit.LastSaid).TotalSeconds >= 10)
                {
                    fit.LastSaid = DateTime.UtcNow;
                    App.Announce($"Nearer: {heard:0.0} dB apart.");
                }
                break;
            }
            case "done":
            {
                fit.Done = line;
                var items = new List<string>();
                if (line.TryGetProperty("notes", out var notes))
                    items.AddRange(notes.EnumerateArray().Select(n =>
                        $"{Text(n, "note")}: heard {Num(n, "heard_after"):0.0} dB apart, from {Num(n, "heard_before"):0.0}"));
                if (line.TryGetProperty("parameters", out var ps))
                    items.AddRange(ps.EnumerateArray().Select(p => $"{Text(p, "module")} {Text(p, "what")}: {Fitting.Number(Num(p, "value") ?? 0)}"));
                if (line.TryGetProperty("choices", out var cs))
                    items.AddRange(cs.EnumerateArray().Select(c => $"{Text(c, "module")} {Text(c, "setting")}: {Text(c, "option")}"));
                if (Text(line, "table") is { Length: > 0 })
                    items.Add("the table, fitted");
                fit.Lines.SetItems(items);
                fit.Keep.Name = "Keep";
                fit.Discard.Name = "Discard";
                if (fit.Keeping)
                {
                    KeepFit(fit);
                    return;
                }
                var first = items.FirstOrDefault() ?? "";
                App.Announce($"Done. {first}.");
                // Keeping it or not is what comes next; the list holds the rest.
                fit.Keep.Focus();
                break;
            }
            case "error":
                fit.Done = default(JsonElement);
                fit.Lines.SetItems([Text(line, "message")]);
                App.Announce($"The fit stopped: {Text(line, "message")}");
                break;
        }
    }

    /// <summary>A number chosen, as it stands in the patch now.</summary>
    private double? CurrentNumber(NumberPick pick)
    {
        if (_patch?.Modules.FirstOrDefault(m => m.Name == pick.Module) is not { } module)
            return null;
        if (module.Inputs.FirstOrDefault(i => i.Name == pick.What) is { } input)
            return input.Rest;
        if (module.Settings.FirstOrDefault(s => s.Name == pick.What)?.Value is NumberValue number)
            return number.Value;
        return null;
    }

    /// <summary>What the fit found, written into the patch: each number, each
    /// choice, and the table; asking first where the player changed a number
    /// while it ran.</summary>
    private void KeepFit(Fit fit)
    {
        if (fit.Done is not { ValueKind: JsonValueKind.Object } done)
        {
            EndFit(fit);
            App.Announce("Nothing was found to keep.");
            return;
        }
        var changed = fit.Picks.OfType<NumberPick>()
            .Where(p => fit.Began.TryGetValue(p.Key, out var was) && CurrentNumber(p) is { } now && Math.Abs(now - was) > 1e-6 * Math.Max(1, Math.Abs(was)))
            .Select(p => $"{p.Module} {p.What}")
            .ToList();
        if (changed.Count > 0 && !fit.Keeping)
        {
            fit.Keeping = true;
            App.Confirm($"You changed {Listed(changed)} while it ran. Keep the fit's?", () => KeepFit(fit));
            return;
        }
        var commands = new List<Command>();
        var said = new List<string>();
        if (done.TryGetProperty("choices", out var cs))
            foreach (var c in cs.EnumerateArray())
                if (_patch?.Modules.FirstOrDefault(m => m.Name == Text(c, "module")) is { } module
                    && module.Settings.FirstOrDefault(s => s.Name == Text(c, "setting")) is { } setting)
                {
                    var option = Text(c, "option");
                    SettingChange? change = setting.Value switch
                    {
                        ChoiceValue choice when choice.Options.ToList().IndexOf(option) is var i and >= 0 => new ChoiceChange((uint)i),
                        SwitchValue => new SwitchChange(option == "on"),
                        WholeValue when long.TryParse(option, out var n) => new WholeChange(n),
                        _ => null,
                    };
                    if (change is not null)
                        commands.Add(new SetSetting(module.Id, setting.Name, change));
                }
        if (done.TryGetProperty("parameters", out var ps))
            foreach (var p in ps.EnumerateArray())
            {
                var value = Num(p, "value") ?? 0;
                var name = Text(p, "module");
                if (name == "macro")
                {
                    said.Add($"set macro {Text(p, "what")} to {Fitting.Number(value)} in the host");
                    continue;
                }
                if (_patch?.Modules.FirstOrDefault(m => m.Name == name) is not { } module)
                    continue;
                var what = Text(p, "what");
                var port = module.Inputs.ToList().FindIndex(i => i.Name == what);
                if (port >= 0)
                    commands.Add(new SetRest(module.Id, (uint)port, (float)value));
                else if (module.Settings.Any(s => s.Name == what))
                    commands.Add(new SetSetting(module.Id, what, new NumberChange(value)));
            }
        if (Text(done, "table") is { Length: > 0 } table
            && fit.Picks.OfType<TablePick>().FirstOrDefault() is { } tablePick
            && _patch?.Modules.FirstOrDefault(m => m.Name == tablePick.Module) is { } oscillator)
            commands.Add(new LoadWavetable(oscillator.Id, table));
        EndFit(fit);
        foreach (var command in commands)
            Send(command);
        App.Announce(said.Count > 0 ? $"Kept; {string.Join("; ", said)}." : "Kept.");
    }

    private void EndFit(Fit fit)
    {
        if (_fit == fit)
            _fit = null;
        try
        {
            fit.Job.Stop();
        }
        finally
        {
            fit.Job.Dispose();
        }
        fit.Audio?.Stop();
        fit.Audio?.Dispose();
        if (fit.Dialog.IsOpen)
            fit.Dialog.Close();
    }
}

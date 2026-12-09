using System.Text.Json.Serialization;
using Lightspeed.Core;
using Lightspeed.Files;
using Srui;

// The loader reads this one attribute rather than scanning every type.
[assembly: ProgramAssembly(typeof(Lightspeed.CalmSynth.CalmSynthEntry))]

namespace Lightspeed.CalmSynth;

/// <summary>
/// CalmSynth - The interface to CalmSynth, a patch tree for every instance that connects
/// </summary>
public sealed class CalmSynthEntry : IProgramEntry
{
    /// <inheritdoc/>
    public IEnumerable<ProgramDefinition> Programs(ProgramServices services) =>
        new[] { CalmSynthProgram.Create(services.Index, services.ProgramsRoot) };
}

public static class CalmSynthProgram
{
    public const string ProgramName = "CalmSynth";

    /// <summary>The registration: what the launcher lists and what the
    /// shell builds an instance from. Tests call the overload with a link
    /// of their own and hand the result to <c>ShellTestUi</c>.</summary>
    public static ProgramDefinition Create(FileIndexService index) =>
        Create(() => new Link(Framing.SocketPath), index, () => new ClientLink(Framing.ClientSocketPath));

    /// <summary>The registration as the shell loads it from an install:
    /// its first tick puts the plugin the install carries in the CLAP
    /// folder (<see cref="PluginLink"/>; on the Mac, its bundles in
    /// Plug-Ins, <see cref="MacPlugins"/>). Ticked by the generation the
    /// shell registered, so a version that loaded and was refused never
    /// moves it; a new generation is a new assembly, with its own
    /// <c>_linked</c>, so an update or a rollback moves it on its first
    /// tick.</summary>
    public static ProgramDefinition Create(FileIndexService index, string programsRoot) =>
        Create(() => new Link(Framing.SocketPath), index, () => new ClientLink(Framing.ClientSocketPath),
            capabilities: [new Capability.Ticks(shell =>
            {
                if (_linked)
                    return;
                _linked = true;
                var install = Path.GetDirectoryName(typeof(CalmSynthProgram).Assembly.Location) ?? "";
                var trouble = OperatingSystem.IsMacOS()
                    ? MacPlugins.Put(programsRoot, install, MacPlugins.PlugInsFolder)
                    : PluginLink.Point(programsRoot, install, PluginLink.ClapFolder);
                if (trouble is not null)
                    shell.Announce(trouble);
            })]);

    private static bool _linked;

    internal static ProgramDefinition Create(
        Func<ILink> link, FileIndexService? index = null, Func<IClientLink>? clients = null,
        Func<string, Srui.Audio.DecodedAudio>? decode = null, IReadOnlyList<Capability>? capabilities = null) => new()
    {
        Capabilities = capabilities ?? [],
        Name = ProgramName,
        Tagline = "The interface to CalmSynth, a patch tree for every instance that connects",
        SettingsKey = "calmsynth",
        // One controller: it owns the socket every plugin connects to.
        SingleInstance = true,
        Build = context => _ = new Instance(context, link(), index, clients?.Invoke(), decode ?? Srui.Audio.Sound.Decode),
    };

    /// <summary>For the tests: what starts a fit, in place of the command line.</summary>
    internal static IFitRunner? TestFitRunner { get; set; }

    /// <summary>For the tests: what runs the command line for a report, in place of the command line.</summary>
    internal static ICommandLine? TestCommandLine { get; set; }

    /// <summary>An instance of CalmSynth connected to this controller: its
    /// connection, what it is called, and its patch.</summary>
    private sealed class Connected(int connection, string instance, string name, PatchView view)
    {
        public int Connection { get; } = connection;
        /// <summary>The name its hello gave it, which a client's requests
        /// name it by.</summary>
        public string Instance { get; } = instance;
        public string Name { get; } = name;
        public PatchView View { get; } = view;
        /// <summary>The patch as it last came, and how the instance last
        /// said it was running, for clients.</summary>
        public PatchMessage? Latest { get; set; }
        public Info? Info { get; set; }
        /// <summary>The flows opened from it, each a tree of its own beside
        /// it, numbering its requests from its own base.</summary>
        public List<PatchView> Flows { get; } = [];
        /// <summary>Where its trees are, in a program that has the
        /// controller built in and shows a tree only where it chooses
        /// (<see cref="EmbeddedController"/>); null while it shows none.</summary>
        public IWidgetContainer? Home { get; set; }
        public ulong NextFlowBase { get; set; } = FlowRequests;
        public IEnumerable<PatchView> Views => Flows.Prepend(View);

        /// <summary>The view a reply is for, by the number its request was
        /// sent under.</summary>
        public PatchView? ViewFor(ulong id) =>
            id < FlowRequests ? View : Flows.FirstOrDefault(flow => flow.RequestBase == id / FlowRequests * FlowRequests);
    }

    /// <summary>How far apart the numbers of an instance's views' requests
    /// start: the instance's own from 0, each flow opened from the next
    /// multiple, all below a client's.</summary>
    private const ulong FlowRequests = 1UL << 40;

    /// <summary>A client's request passed on to an instance: whose it was,
    /// its number there, and the reply once it has come, held until the
    /// patch after it has.</summary>
    private sealed class Relayed(int client, ulong id, Connected instance)
    {
        public int Client { get; } = client;
        public ulong Id { get; } = id;
        public Connected Instance { get; } = instance;
        public Reply? Reply { get; set; }
    }

    /// <summary>The controller while its task is open: it listens for as
    /// long as it lives, and each plugin that connects is a tree of its
    /// patch, named for the instance, so that Tab goes from one instance to
    /// the next. The listener's events are drained on a ticker, never
    /// pushed; the link holds no widget.</summary>
    internal sealed class Instance
    {
        private readonly ProgramContext _context;
        private readonly SruiApp _app;
        private readonly ILink _link;
        private readonly FileDialogs? _files;
        private readonly List<Connected> _instances = [];
        private readonly Label? _status;
        /// <summary>Whether the controller is built into another program
        /// (<see cref="EmbeddedController"/>), which says where each
        /// instance's tree goes: none is made as an instance arrives.</summary>
        private readonly bool _embedded;
        private readonly Func<CalmSynthSettings> _settings;
        private int _unnamed;
        private readonly IClientLink? _clients;
        /// <summary>Clients' requests on their way, by the number they were
        /// sent to the instance with: far above any the trees send, so the
        /// two never meet.</summary>
        private readonly Dictionary<ulong, Relayed> _relayed = [];
        private ulong _nextRelayed = 1UL << 48;

        private readonly Func<string, Srui.Audio.DecodedAudio> _decode;

        /// <summary>What the limiter caught, in every instance, for the
        /// safety dialog.</summary>
        private readonly SafetyLog _caught = new();

        private CalmSynthSettings Settings => _settings();

        /// <summary>The safety dialog, opened from any tree; a change in it
        /// goes to every instance at once.</summary>
        private void OpenSafety() =>
            _ = new SafetyDialog(_app, Settings, _caught, () =>
            {
                foreach (var instance in _instances)
                    instance.View.SendSafety(always: true);
            });

        /// <summary>Flows asked to be opened, opened at the next tick.</summary>
        private readonly Queue<(Connected Instance, uint Flow, IReadOnlyList<Kind> Catalogue)> _toOpen = new();

        /// <summary>Flows asked to be closed, closed at the next tick.</summary>
        private readonly Queue<(Connected Instance, PatchView View)> _toClose = new();

        /// <summary>A channel for a fit's best to be heard on.</summary>
        private IAudioChannel? OpenAudio()
        {
            try
            {
                return _context.OpenAudioChannel();
            }
            catch (Exception error) when (error is InvalidOperationException or Srui.Audio.AudioException)
            {
                return null;
            }
        }


        public Instance(
            ProgramContext context, ILink link, FileIndexService? index, IClientLink? clients,
            Func<string, Srui.Audio.DecodedAudio> decode, bool embedded = false,
            Func<CalmSynthSettings>? settings = null)
        {
            _decode = decode;
            _context = context;
            _app = context.App;
            _embedded = embedded;
            _settings = settings ?? (() => context.Settings(CalmSynthJsonContext.Default.CalmSynthSettings));
            Settings.MigrateCommandLine();
            _link = link;
            _clients = clients;
            if (clients is not null)
                context.Hosted.Closed += clients.Dispose;
            _files = index is null ? null : new FileDialogs(_app, index, context.Shell.Bindings);
            if (!embedded)
                _status = new Label(_app, "No instances connected");
            _app.StartTicker(20).Tick += Drain;
            context.Hosted.Closed += _link.Dispose;
        }

        /// <summary>Takes up what the listener has heard, a few at a time so
        /// that a busy plugin still yields to the keyboard.</summary>
        private void Drain()
        {
            // A flow asked to be opened, opened here and not where it was asked: a palette or
            // dialog open then would take the new tree into its layer, and its closing would
            // put the focus back where it was.
            while (_toOpen.TryDequeue(out var opening))
                OpenFlowNow(opening.Instance, opening.Flow, opening.Catalogue);
            // A flow closed, and the cursor back on its instance's tree, likewise here.
            while (_toClose.TryDequeue(out var closing))
            {
                if (!closing.Instance.Flows.Remove(closing.View))
                    continue;
                closing.View.RemoveTree();
                closing.Instance.View.Tree?.Focus();
            }
            var readings = new List<(Connected Instance, Reading Reading)>();
            for (var i = 0; i < 32 && _link.TryRead(out var heard); i++)
            {
                switch (heard)
                {
                    case LinkEvent.Read read when Find(read.Connection) is { } instance:
                        readings.Add((instance, read.Reading));
                        break;
                    case LinkEvent.Arrived arrived:
                        var name = arrived.Hello.Name ?? $"Instance {++_unnamed}";
                        var connection = arrived.Connection;
                        var view = new PatchView(
                            _app, message => _link.Send(connection, message), arrived.Hello.Catalogue,
                            _files, _context.Shell.Bindings, Settings, _decode);
                        view.InstanceName = arrived.Hello.Instance;
                        view.Tags = arrived.Hello.Tags;
                        view.OpenSafety = OpenSafety;
                        view.OpenAudio = OpenAudio;
                        view.FitRunner = TestFitRunner;
                        view.CommandLine = TestCommandLine;
                        var connected = new Connected(connection, arrived.Hello.Instance, name, view);
                        _instances.Add(connected);
                        view.OpenFlow = flow => OpenFlow(connected, flow, arrived.Hello.Catalogue);
                        if (!_embedded)
                            view.MakeTree(_app, name);
                        if (_status is not null)
                        {
                            _status.Hidden = true;
                            _status.Name = "No instances connected";
                        }
                        break;
                    case LinkEvent.Patched patched when Find(patched.Connection) is { } instance:
                        instance.Latest = patched.Patch;
                        foreach (var each in instance.Views.ToList())
                            each.Apply(patched.Patch.Patch, patched.Patch.Unsaved, patched.Patch.Revision);
                        AnswerClients(instance);
                        break;
                    case LinkEvent.RestsMoved moved when Find(moved.Connection) is { } instance:
                        foreach (var each in instance.Views)
                            each.MoveRests(moved.Rests);
                        if (instance.Latest is { } latest && instance.View.Patch is { } patch)
                            instance.Latest = latest with { Patch = patch };
                        break;
                    case LinkEvent.MacrosMoved macros when Find(macros.Connection) is { } instance:
                        foreach (var each in instance.Views)
                            each.MoveMacros(macros.Macros);
                        break;
                    case LinkEvent.Replied replied when _relayed.TryGetValue(replied.Reply.Id, out var relayed):
                        relayed.Reply = replied.Reply;
                        AnswerClients(relayed.Instance);
                        break;
                    case LinkEvent.Replied replied when Find(replied.Connection) is { } instance:
                        instance.ViewFor(replied.Reply.Id)?.Replied(replied.Reply);
                        break;
                    case LinkEvent.Informed informed when Find(informed.Connection) is { } instance:
                        instance.Info = informed.Info;
                        instance.View.Inform(informed.Info);
                        break;
                    case LinkEvent.Left left when Find(left.Connection) is { } gone:
                        foreach (var (id, relayed) in _relayed.Where(r => r.Value.Instance == gone).ToList())
                        {
                            _relayed.Remove(id);
                            _clients?.Send(relayed.Client, new ClientRefused($"{gone.Name} went before it replied"));
                        }
                        _instances.Remove(gone);
                        foreach (var flow in gone.Flows)
                            flow.RemoveTree();
                        gone.View.RemoveTree();
                        if (_status is not null)
                            _status.Hidden = _instances.Count > 0;
                        break;
                    // Shown and not announced: a plugin tries again every second.
                    case LinkEvent.Refused refused:
                        Trouble = $"A plugin was refused: {refused.Error}";
                        if (_status is not null)
                            _status.Name = Trouble;
                        break;
                    case LinkEvent.Failed failed:
                        Trouble = $"Could not listen: {failed.Error}";
                        if (_status is not null)
                            _status.Name = Trouble;
                        break;
                }
            }
            Say(readings);
            foreach (var instance in _instances)
                foreach (var each in instance.Views)
                {
                    each.TakeDecoded();
                    each.KeepView();
                }
            for (var i = 0; _clients is not null && i < 32 && _clients.TryRead(out var asked); i++)
                Serve(asked!);
        }

        /// <summary>A client's hello or request. A client's edits are not
        /// announced: the tree shows them as it shows any patch that
        /// arrives, and the player's cursor stays where it is.</summary>
        private void Serve(ClientEvent heard)
        {
            switch (heard)
            {
                case ClientEvent.Greeted greeted when greeted.Protocol != Framing.Version:
                    _clients!.Send(greeted.Client, new ClientRefused(
                        $"the client speaks protocol {greeted.Protocol}, and this controller {Framing.Version}"));
                    break;
                case ClientEvent.Greeted greeted:
                    _clients!.Send(greeted.Client, new InstanceList(_instances
                        .Where(instance => instance.Latest is not null)
                        .Select(instance => new ConnectedInstance(
                            instance.Instance, instance.Name, instance.Latest!, instance.Info))
                        .ToList()));
                    break;
                case ClientEvent.Asked asked:
                    var to = _instances.FirstOrDefault(i => i.Instance == asked.Request.Instance);
                    if (to is null)
                    {
                        _clients!.Send(asked.Client, new ClientRefused("that instance is no longer connected"));
                        break;
                    }
                    var id = _nextRelayed++;
                    _relayed[id] = new Relayed(asked.Client, asked.Request.Id, to);
                    if (!_link.Send(to.Connection, new Request(id, asked.Request.Command)))
                    {
                        _relayed.Remove(id);
                        _clients!.Send(asked.Client, new ClientRefused("the instance could not be reached"));
                    }
                    break;
                case ClientEvent.Left left:
                    foreach (var gone in _relayed.Where(r => r.Value.Client == left.Client).Select(r => r.Key).ToList())
                        _relayed.Remove(gone);
                    break;
            }
        }

        /// <summary>Sends clients the replies an instance has given them
        /// once the patch after each has come: a plugin replies before it
        /// sends the patch its request made.</summary>
        private void AnswerClients(Connected instance)
        {
            if (instance.Latest is not { } latest)
                return;
            foreach (var (id, relayed) in _relayed
                         .Where(r => r.Value.Instance == instance && r.Value.Reply is { } reply
                                     && reply.Revision <= latest.Revision)
                         .ToList())
            {
                _relayed.Remove(id);
                _clients?.Send(relayed.Client, new ClientReply(
                    instance.Instance, relayed.Reply! with { Id = relayed.Id }, latest));
            }
        }

        /// <summary>Says what probes read in one pass: a line for each
        /// probe, the latest reading of each of its voices in it.</summary>
        private void Say(List<(Connected Instance, Reading Reading)> readings)
        {
            if (readings.Count == 0)
                return;
            // An object made smaller than it says is said, as the kit had to change what was set,
            // and a launcher aimed at an object that is off, as it does nothing; the rest of an
            // object-based kit's are its room's happenings, kept for its room editor and not said.
            foreach (var (instance, reading) in readings.Where(r => r.Reading.Reads is "held" or "aims"))
            {
                var module = instance.View.Patch?.Modules.FirstOrDefault(m => m.Id == reading.Module);
                if (module is not null && KitLog.Say(reading, KitLog.Names(module)) is { } said)
                    _app.Announce($"{module.Name}: {said}");
            }
            readings.RemoveAll(r => r.Instance.View.TakeKitReading(r.Reading));
            readings.RemoveAll(r => r.Instance.View.TakeCodeReading(r.Reading));
            foreach (var (instance, reading) in readings.Where(r => r.Reading.Reads == Readings.Unsound))
            {
                var module = instance.View.Patch?.Modules.FirstOrDefault(m => m.Id == reading.Module);
                if (module is not null)
                    _app.Announce(Readings.SayUnsound(module));
            }
            // Kept in the safety dialog's history whether said or not.
            foreach (var (instance, reading) in readings.Where(r => r.Reading.Reads == Readings.Over))
            {
                var said = Readings.SayOver(instance.View.Patch?.Name ?? instance.Name, reading, !Settings.LimiterOff);
                _caught.Add(DateTime.Now, said);
                if (!Settings.SilenceLimiterWarnings)
                    _app.Announce(said);
            }
            var probes = _instances
                .SelectMany(instance => (instance.View.Patch?.Modules ?? [])
                    .Where(module => Readings.Reads(module) is not null)
                    .Select(module => new Readings.Placed(instance.View.Patch?.Name ?? instance.Name, module)))
                .ToList();
            foreach (var byProbe in readings.GroupBy(r => (r.Instance, r.Reading.Module)))
            {
                var probe = probes.FirstOrDefault(placed =>
                    placed.Probe.Id == byProbe.Key.Module
                    && byProbe.Key.Instance.View.Patch?.Modules.Contains(placed.Probe) == true);
                if (probe is null)
                    continue;
                var latest = byProbe
                    .GroupBy(r => r.Reading.Voice)
                    .Select(voice => voice.Last().Reading)
                    .OrderBy(reading => reading.Voice)
                    .ToList();
                _app.Announce(Readings.Say(probe, latest, probes));
            }
        }

        private void OpenFlow(Connected instance, uint flow, IReadOnlyList<Kind> catalogue) =>
            _toOpen.Enqueue((instance, flow, catalogue));

        /// <summary>A flow of an instance opened as a tree of its own, or
        /// the cursor taken to it where it is open already. It goes when the
        /// flow does, or the instance.</summary>
        private void OpenFlowNow(Connected instance, uint flow, IReadOnlyList<Kind> catalogue)
        {
            if (!_instances.Contains(instance))
                return;
            if (instance.Flows.FirstOrDefault(view => view.InFlow == flow) is { Tree: { } open })
            {
                open.Focus();
                return;
            }
            var view = new PatchView(
                _app, message => _link.Send(instance.Connection, message), catalogue,
                _files, _context.Shell.Bindings, Settings, _decode)
            {
                InFlow = flow,
                RequestBase = instance.NextFlowBase,
                TreeName = instance.View.TreeName,
            };
            instance.NextFlowBase += FlowRequests;
            view.InstanceName = instance.Instance;
            view.Tags = instance.View.Tags;
            view.OpenSafety = OpenSafety;
            view.OpenAudio = OpenAudio;
            view.FitRunner = TestFitRunner;
            view.CommandLine = TestCommandLine;
            view.OpenFlow = inner => OpenFlow(instance, inner, catalogue);
            view.CloseFlow = () => _toClose.Enqueue((instance, view));
            view.FlowGone = () =>
            {
                view.RemoveTree();
                instance.Flows.Remove(view);
            };
            instance.Flows.Add(view);
            var tree = view.MakeTree(instance.Home ?? _app, instance.Name);
            if (instance.Latest is { } latest)
                view.Apply(latest.Patch, latest.Unsaved, latest.Revision);
            tree.Focus();
        }

        private Connected? Find(int connection) =>
            _instances.FirstOrDefault(instance => instance.Connection == connection);

        // ── Built into another program ──

        /// <summary>The last thing that went wrong with listening or with
        /// a plugin connecting, which the label says in the controller's
        /// own window.</summary>
        internal string? Trouble { get; private set; }

        /// <summary>Whether an instance of that name, as its hello gave
        /// it, is connected.</summary>
        internal bool Has(string instance) => _instances.Any(i => i.Instance == instance);

        /// <summary>Puts an instance's tree, and after it the trees of the
        /// flows opened from it, in a container, taking them from wherever
        /// they were; each keeps its place in its patch. The tree, or null
        /// where no such instance is connected.</summary>
        internal PatchTree? Show(string instance, IWidgetContainer parent, string name)
        {
            if (_instances.FirstOrDefault(i => i.Instance == instance) is not { } found)
                return null;
            found.Home = parent;
            // Named as the program names it, whatever its patch is called.
            foreach (var view in found.Views)
                view.TreeName = name;
            var tree = found.View.MoveTree(parent, name);
            foreach (var flow in found.Flows)
                flow.MoveTree(parent, name);
            return tree;
        }

        /// <summary>The host's parameter the cursor of an instance's own
        /// tree is on, by name; null on a line that has none, or with no
        /// tree shown.</summary>
        internal string? Parameter(string instance) =>
            _instances.FirstOrDefault(i => i.Instance == instance)?.View.ParameterAtCursor;

        /// <summary>Whether the player is in one of an instance's trees.</summary>
        internal bool Focused(string instance) =>
            _instances.FirstOrDefault(i => i.Instance == instance)?.Views.Any(view => view.Tree is { IsFocused: true }) == true;

        /// <summary>Takes an instance's trees away; the instance stays
        /// connected, and its patch is kept.</summary>
        internal void Hide(string instance)
        {
            if (_instances.FirstOrDefault(i => i.Instance == instance) is not { } found)
                return;
            found.Home = null;
            foreach (var view in found.Views)
                view.RemoveTree();
        }
    }
}

/// <summary>The program's settings document. Source-generated JSON,
/// like every document in Lightspeed: no reflection over user data.</summary>
/// <summary>What a Shift held from one node to another does: connects
/// them, moves the first to the second, or swaps them (Rory, 5 November
/// 2026), chosen by comma, period, and slash.</summary>
public enum DragMode { Connect, Move, Swap }

public sealed class CalmSynthSettings
{
    public int Opened { get; set; }

    /// <summary>What Shift held from one node to another does, for every
    /// tree; not kept between runs, each starting at connect.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DragMode Drag { get; set; }

    /// <summary>Whether every tree shows only the sound: the modules a
    /// sound goes through on its way to the output as its roots, and every
    /// other inside the connection that leads to it (Rory, 3 December 2026).</summary>
    public bool SoundOnly { get; set; }

    /// <summary>Where a patch was last saved or opened.</summary>
    public string? PatchFolder { get; set; }
    /// <summary>How far Randomize moves each control towards what it draws,
    /// from 0 to 1, as the player last set it.</summary>
    public double? RandomizeAmount { get; set; }
    /// <summary>Whether Randomize keeps a roll that is silent where the
    /// patch was heard; never one far louder.</summary>
    public bool RandomizeMayBeSilent { get; set; }

    /// <summary>Where flow files were last saved or inserted from.</summary>
    public string? FlowFolder { get; set; }

    /// <summary>Where a Serum preset was last imported from.</summary>
    public string? SerumFolder { get; set; }

    /// <summary>Where DX7 sysex was last imported from.</summary>
    public string? Dx7Folder { get; set; }

    /// <summary>Where a MIDI clip was last imported from.</summary>
    public string? ClipFolder { get; set; }

    /// <summary>The patch, Serum preset, or DX7 sysex last opened,
    /// imported, or stepped to, which the next and previous patch step on
    /// from among the files of its kind in its folder.</summary>
    public string? Browsed { get; set; }

    /// <summary>How loud a file under the cursor in Open patch's dialog is
    /// previewed, as the player last set it with Ctrl+Up and Ctrl+Down: 0,
    /// off, where it starts, then -24, -12, and -6 dB, and 4, as loud as the
    /// patch is (Rory, 1 December 2026).</summary>
    public int PreviewLevel { get; set; }

    /// <summary>The octave of the C a preview plays, as the player last set
    /// it with Ctrl+Left and Ctrl+Right; 3 until set.</summary>
    public int? PreviewOctave { get; set; }

    /// <summary>Where the browsed file is DX7 sysex, the voice of it, from
    /// 1, which the next and previous patch step on from through the
    /// file's voices before the folder's other files.</summary>
    public int? BrowsedVoice { get; set; }

    /// <summary>Where a wavetable was last opened.</summary>
    public string? WavetableFolder { get; set; }

    /// <summary>The code folder: where .ccm files were last opened or
    /// saved; not the library folder (Rory, 4 November 2026).</summary>
    public string? CodeFolder { get; set; }

    /// <summary>The library folder: where the plugin reads the files code's
    /// <c>#! use</c> lines name from, after a loaded .ccm file's own
    /// folder.</summary>
    public string? LibraryFolder { get; set; }

    /// <summary>Where a filter table's and a shaper table's tables were last
    /// opened or saved in the editor, apart from the oscillators'; the
    /// oscillators' folder until they have been.</summary>
    public string? FilterTableFolder { get; set; }
    public string? ShaperTableFolder { get; set; }

    /// <summary>The key the wavetable editor plays a frame at and
    /// resamples the patch at, as MIDI numbers keys; C 3 until it is set.</summary>
    public int? WavetableNote { get; set; }

    /// <summary>Where a rendering of a patch was last saved.</summary>
    public string? RenderFolder { get; set; }

    /// <summary>The key a patch was last rendered at, as MIDI numbers
    /// keys; C 3 until it is set.</summary>
    public int? RenderNote { get; set; }

    /// <summary>Where a sample was last opened: not the sample folder,
    /// which only says where samples are kept (Rory, 30 September 2026).</summary>
    public string? SampleOpenFolder { get; set; }

    /// <summary>The sample folder: a sample in it is saved by its path
    /// within it, so a project finds its samples on any machine where the
    /// folder holds them.</summary>
    public string? SampleFolder { get; set; }

    /// <summary>Who the player is, in full, credited in a patch they save
    /// (Rory, 5 October 2026): "Rory A. Michie (CalmComputers)".</summary>
    public string? Author { get; set; }

    /// <summary>The short tag the player's patch files end with, "CC",
    /// after the patch's name and a space.</summary>
    public string? AuthorTag { get; set; }

    /// <summary>Where the command line (calmsynth.exe; calmsynth on the
    /// Mac) is, which runs a fit; beside the
    /// controller, then on the path, where unset
    /// (<see cref="Fitting.FindCommandLine"/>).</summary>
    public string? CommandLine { get; set; }

    /// <summary>Whether <see cref="MigrateCommandLine"/> has run.</summary>
    public bool CommandLineMigrated { get; set; }

    /// <summary>Once, when the package began to carry the command line
    /// (10 November 2026): a path set before then to a copy fetched
    /// separately is forgotten, so the one built with the controller is
    /// used and the two cannot drift apart. A path into a cargo build
    /// folder - a <c>target\release</c> or <c>target\debug</c> - is someone
    /// building it from source, and stays. A path set after this has run
    /// is the player's own choice and is kept.</summary>
    public void MigrateCommandLine()
    {
        if (CommandLineMigrated)
            return;
        CommandLineMigrated = true;
        if (CommandLine is { Length: > 0 } path && !IsCargoBuild(path))
            CommandLine = null;
    }

    private static bool IsCargoBuild(string path)
    {
        var folder = Path.GetDirectoryName(path.Replace('\\', '/'));
        var profile = Path.GetFileName(folder);
        return (string.Equals(profile, "release", StringComparison.OrdinalIgnoreCase)
                || string.Equals(profile, "debug", StringComparison.OrdinalIgnoreCase))
               && string.Equals(Path.GetFileName(Path.GetDirectoryName(folder)), "target", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Where a fit's target was last chosen from.</summary>
    public string? FitFolder { get; set; }

    /// <summary>Where a report was last saved or opened.</summary>
    public string? ReportFolder { get; set; }

    /// <summary>Where a tutorial was last opened.</summary>
    public string? TutorialFolder { get; set; }

    /// <summary>The safety dialog's (Alt+L; docs/controller/dialogs.md,
    /// section 14): whether what the limiter catches goes unsaid, kept in
    /// the dialog's history either way; whether every instance's limiter is
    /// off; and where every instance plays its level tone.</summary>
    public bool SilenceLimiterWarnings { get; set; }
    public bool LimiterOff { get; set; }
    public Tone LevelTone { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(CalmSynthSettings))]
public sealed partial class CalmSynthJsonContext : JsonSerializerContext
{
}

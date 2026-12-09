using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lightspeed.CalmSynth;
using Srui;
using Xunit;

namespace CalmSynth.Tests;

/// <summary>The protocol, read against the Rust side's fixtures: every
/// sample message reads as a message and writes back as the same JSON.</summary>
public sealed class ProtocolTests
{
    internal static string Fixtures([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "protocol", "fixtures"));

    public static IEnumerable<object[]> Names() =>
        Directory.GetFiles(Fixtures(), "*.json").Select(path => new object[] { Path.GetFileNameWithoutExtension(path) });

    /// <summary>The hello the Rust side writes, whose protocol is the
    /// plugin's.</summary>
    internal static string HelloFixture() => File.ReadAllText(Path.Combine(Fixtures(), "hello.json"));

    [Fact]
    public void TheControllerSpeaksThePluginsProtocol()
    {
        // The controller's version was once left behind the plugin's, and every plugin was refused.
        var hello = Assert.IsType<Hello>(JsonSerializer.Deserialize(HelloFixture(), ProtocolJsonContext.Default.FromPlugin));
        Assert.Equal(Framing.Version, hello.Protocol);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void EveryFixtureReadsAndWritesBackTheSame(string name)
    {
        var text = File.ReadAllText(Path.Combine(Fixtures(), name + ".json"));
        string again;
        if (name is "client-hello" or "client-request")
        {
            var message = JsonSerializer.Deserialize(text, ProtocolJsonContext.Default.FromClient);
            Assert.NotNull(message);
            again = JsonSerializer.Serialize(message, ProtocolJsonContext.Default.FromClient);
        }
        else if (name.StartsWith("client", StringComparison.Ordinal))
        {
            var message = JsonSerializer.Deserialize(text, ProtocolJsonContext.Default.ToClient);
            Assert.NotNull(message);
            again = JsonSerializer.Serialize(message, ProtocolJsonContext.Default.ToClient);
        }
        else if (name.StartsWith("request", StringComparison.Ordinal))
        {
            var message = JsonSerializer.Deserialize(text, ProtocolJsonContext.Default.FromController);
            Assert.NotNull(message);
            again = JsonSerializer.Serialize(message, ProtocolJsonContext.Default.FromController);
        }
        else
        {
            var message = JsonSerializer.Deserialize(text, ProtocolJsonContext.Default.FromPlugin);
            Assert.NotNull(message);
            again = JsonSerializer.Serialize(message, ProtocolJsonContext.Default.FromPlugin);
        }
        Assert.True(Same(JsonNode.Parse(text), JsonNode.Parse(again)), $"{name} wrote back as {again}");
    }

    [Fact]
    public void AModulateRequestIsWhatTheFixtureHolds()
    {
        var text = File.ReadAllText(Path.Combine(Fixtures(), "request-modulate.json"));
        var request = Assert.IsType<Request>(JsonSerializer.Deserialize(text, ProtocolJsonContext.Default.FromController));
        Assert.Equal(new Modulate(new End(2, 0), new End(1, 0), -0.5f, 0.5f), request.Command);
    }

    /// <summary>Two JSON trees alike, numbers compared by value: Rust writes
    /// 0.0 where .NET writes 0.</summary>
    private static bool Same(JsonNode? a, JsonNode? b) => (a, b) switch
    {
        (null, null) => true,
        (JsonObject x, JsonObject y) => x.Count == y.Count
            && x.All(pair => y.TryGetPropertyValue(pair.Key, out var other) && Same(pair.Value, other)),
        (JsonArray x, JsonArray y) => x.Count == y.Count && x.Zip(y).All(pair => Same(pair.First, pair.Second)),
        (JsonValue x, JsonValue y) when x.TryGetValue<double>(out var m) && y.TryGetValue<double>(out var n) => m == n,
        (JsonValue x, JsonValue y) => x.ToJsonString() == y.ToJsonString(),
        _ => false,
    };
}

/// <summary>The listener, over a real socket, with the test as a plugin.</summary>
public sealed class LinkTests
{
    private static byte[] Frame(string json)
    {
        var body = System.Text.Encoding.UTF8.GetBytes(json);
        var framed = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(framed, (uint)body.Length);
        body.CopyTo(framed, 4);
        return framed;
    }

    private static LinkEvent Next(ILink link)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < until)
        {
            if (link.TryRead(out var heard) && heard is not null)
                return heard;
            Thread.Sleep(5);
        }
        throw new TimeoutException("the link heard nothing");
    }

    [Fact]
    public void APluginSaysHelloSendsItsPatchAndHearsARequest()
    {
        var path = Path.Combine(Path.GetTempPath(), $"calmsynth-controller-{Environment.ProcessId}.sock");
        using var link = new Link(path);
        using var plugin = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            try { plugin.Connect(new UnixDomainSocketEndPoint(path)); break; }
            catch (SocketException) when (DateTime.UtcNow < until) { Thread.Sleep(10); }
        }
        plugin.Send(Frame(JsonNode.Parse(ProtocolTests.HelloFixture())!.ToJsonString()));
        plugin.Send(Frame("""{"type":"patch","revision":0,"patch":{"velocity_add":0,"modules":[],"connections":[]}}"""));
        var arrived = Assert.IsType<LinkEvent.Arrived>(Next(link));
        Assert.Equal("Bass", arrived.Hello.Name);
        var patched = Assert.IsType<LinkEvent.Patched>(Next(link));
        Assert.Empty(patched.Patch.Patch.Modules);

        Assert.True(link.Send(arrived.Connection, new Request(1, new SetSetting(1, "polyphony", new ChoiceChange(9)))));
        var header = new byte[4];
        var got = 0;
        while (got < 4) got += plugin.Receive(header, got, 4 - got, SocketFlags.None);
        var body = new byte[BinaryPrimitives.ReadUInt32LittleEndian(header)];
        got = 0;
        while (got < body.Length) got += plugin.Receive(body, got, body.Length - got, SocketFlags.None);
        var json = JsonNode.Parse(body)!;
        Assert.Equal("request", (string?)json["type"]);
        Assert.Equal("set_setting", (string?)json["command"]!["kind"]);
        Assert.Equal("polyphony", (string?)json["command"]!["setting"]);

        plugin.Close();
        Assert.IsType<LinkEvent.Left>(Next(link));
    }

    [Fact]
    public void AClientSaysHelloAsksAndHearsWhatItIsSent()
    {
        var path = Path.Combine(Path.GetTempPath(), $"calmsynth-client-{Environment.ProcessId}.sock");
        using var link = new ClientLink(path);
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            try { client.Connect(new UnixDomainSocketEndPoint(path)); break; }
            catch (SocketException) when (DateTime.UtcNow < until) { Thread.Sleep(10); }
        }
        client.Send(Frame(File.ReadAllText(Path.Combine(ProtocolTests.Fixtures(), "client-hello.json"))));
        client.Send(Frame(File.ReadAllText(Path.Combine(ProtocolTests.Fixtures(), "client-request.json"))));
        ClientEvent NextEvent()
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                if (link.TryRead(out var heard) && heard is not null)
                    return heard;
                Thread.Sleep(5);
            }
            throw new TimeoutException("the client link heard nothing");
        }
        var greeted = Assert.IsType<ClientEvent.Greeted>(NextEvent());
        Assert.Equal(Framing.Version, greeted.Protocol);
        var asked = Assert.IsType<ClientEvent.Asked>(NextEvent());
        Assert.Equal(("4f3a9c2e1b7d6a58", 7UL, (Command)new SetRest(1, 0, 12)),
            (asked.Request.Instance, asked.Request.Id, asked.Request.Command));

        Assert.True(link.Send(greeted.Client, new ClientRefused("no")));
        var header = new byte[4];
        var got = 0;
        while (got < 4) got += client.Receive(header, got, 4 - got, SocketFlags.None);
        var body = new byte[BinaryPrimitives.ReadUInt32LittleEndian(header)];
        got = 0;
        while (got < body.Length) got += client.Receive(body, got, body.Length - got, SocketFlags.None);
        var json = JsonNode.Parse(body)!;
        Assert.Equal(("refused", "no"), ((string?)json["type"], (string?)json["error"]));

        client.Close();
        Assert.IsType<ClientEvent.Left>(NextEvent());
    }

    [Fact]
    public void APluginOfAnotherProtocolIsRefusedAndSaysWhy()
    {
        var path = Path.Combine(Path.GetTempPath(), $"calmsynth-refused-{Environment.ProcessId}.sock");
        using var link = new Link(path);
        using var plugin = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            try { plugin.Connect(new UnixDomainSocketEndPoint(path)); break; }
            catch (SocketException) when (DateTime.UtcNow < until) { Thread.Sleep(10); }
        }
        var hello = JsonNode.Parse(ProtocolTests.HelloFixture())!;
        hello["protocol"] = Framing.Version + 1;
        plugin.Send(Frame(hello.ToJsonString()));
        var refused = Assert.IsType<LinkEvent.Refused>(Next(link));
        Assert.Contains($"protocol {Framing.Version + 1}", refused.Error);
    }
}

/// <summary>What a reader hears, with the link played by the test.</summary>
public sealed class ControllerTests
{
    private sealed class FakeLink : ILink
    {
        public Queue<LinkEvent> Heard { get; } = new();
        public List<(int, FromController)> Sent { get; } = [];
        public bool TryRead(out LinkEvent? item) => Heard.TryDequeue(out item);
        public bool Send(int connection, FromController message) { Sent.Add((connection, message)); return true; }
        public void Dispose() { }
    }

    private static (ShellTestUi, FakeLink) Start()
    {
        var link = new FakeLink();
        var ui = new ShellTestUi(CalmSynthProgram.Create(() => link));
        ui.Spawn(CalmSynthProgram.ProgramName);
        return (ui, link);
    }

    private sealed class FakeClients : IClientLink
    {
        public Queue<ClientEvent> Heard { get; } = new();
        public List<(int, ToClient)> Sent { get; } = [];
        public bool TryRead(out ClientEvent? item) => Heard.TryDequeue(out item);
        public bool Send(int client, ToClient message) { Sent.Add((client, message)); return true; }
        public void Dispose() { }
    }

    private static Hello Hello(string instance, string name) =>
        new(Framing.Version, "CalmSynth", "0.1.0", instance, name, [new Kind("lfo", "LFO", ["modulators"], "An LFO.")]);

    /// <summary>A client is told the instances, and its request goes to
    /// the one it names under a number of the controller's, and comes back
    /// under its own with the patch after it, once that patch has come;
    /// the reader hears nothing of it.</summary>
    [Fact]
    public void AClientsRequestIsPassedOnAndAnsweredWithThePatchAfterIt()
    {
        var link = new FakeLink();
        var clients = new FakeClients();
        using var ui = new ShellTestUi(CalmSynthProgram.Create(() => link, null, () => clients));
        ui.Spawn(CalmSynthProgram.ProgramName);
        ui.Expect("CalmSynth");
        link.Heard.Enqueue(new LinkEvent.Arrived(1, Hello("a", "Bass")));
        link.Heard.Enqueue(new LinkEvent.Patched(1, OnePatch()));
        clients.Heard.Enqueue(new ClientEvent.Greeted(5, Framing.Version));
        ui.Wait(50);
        var (to, listed) = Assert.Single(clients.Sent);
        Assert.Equal(5, to);
        var instance = Assert.Single(Assert.IsType<InstanceList>(listed).Instances);
        Assert.Equal(("a", "Bass", 0UL), (instance.Instance, instance.Name, instance.Patch.Revision));
        clients.Sent.Clear();

        var command = new SetRest(1, 0, 12);
        clients.Heard.Enqueue(new ClientEvent.Asked(5, new ClientRequest("a", 7, command)));
        ui.Wait(50);
        var (connection, sent) = Assert.Single(link.Sent);
        var request = Assert.IsType<Request>(sent);
        Assert.Equal((1, command), (connection, request.Command));
        Assert.True(request.Id >= 1UL << 48);

        // The reply comes before the patch it made; the client waits for both.
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(request.Id, 1, null, null)));
        ui.Wait(50);
        Assert.Empty(clients.Sent);
        link.Heard.Enqueue(new LinkEvent.Patched(1, OnePatch() with { Revision = 1 }));
        ui.Wait(50);
        var (_, answered) = Assert.Single(clients.Sent);
        var reply = Assert.IsType<ClientReply>(answered);
        Assert.Equal((7UL, 1UL, 1UL), (reply.Reply.Id, reply.Reply.Revision, reply.Patch.Revision));
        ui.ExpectNoSpeech();

        clients.Heard.Enqueue(new ClientEvent.Asked(5, new ClientRequest("gone", 8, command)));
        ui.Wait(50);
        Assert.IsType<ClientRefused>(clients.Sent[^1].Item2);
    }

    private static PatchMessage OnePatch() => new(0, new Patch(null, 0,
        [
            new Module(0, "output", "output", "", true, false, Voicing.Global, true,
                [new Input("audio", true, true, 0, "", 0, true, Combines.Adds)], [], []),
            new Module(1, "osc 1", "oscillator", "", false, false, Voicing.PerVoice, false,
                [new Input("pitch", true, false, 0, "semitones", 1, true, Combines.Adds)], [new Output("audio", true, true, -1, 1)], []),
        ],
        [new Connection(0, new End(1, 0), new End(0, 0), false, Combines.Adds)]));

    /// <summary>The empty controller has nothing focusable, so its label
    /// is not read: only the task's name. What it should say is for the
    /// design of the controller to settle.</summary>
    [Fact]
    public void WithNothingConnectedItSaysOnlyItsName()
    {
        var (ui, _) = Start();
        using var _ui = ui;
        ui.Expect("CalmSynth");
    }

    [Fact]
    public void AnInstanceThatConnectsIsATreeOfItsPatch()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        link.Heard.Enqueue(new LinkEvent.Arrived(1, Hello("a", "Bass")));
        link.Heard.Enqueue(new LinkEvent.Patched(1, OnePatch()));
        ui.Wait(50);
        ui.Press("tab");
        ui.Expect("Bass tree view osc 1 (4)");
    }

    [Fact]
    public void ARefusedRequestSaysWhy()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        link.Heard.Enqueue(new LinkEvent.Arrived(1, Hello("a", "Bass")));
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(4, 2, "there is no such module", null)));
        ui.Wait(50);
        ui.Expect("there is no such module");
    }

    [Fact]
    public void ControlIListsHowTheInstanceRuns()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        link.Heard.Enqueue(new LinkEvent.Arrived(1, Hello("a", "Bass")));
        link.Heard.Enqueue(new LinkEvent.Patched(1, OnePatch()));
        ui.Wait(50);
        ui.Press("tab");
        ui.Expect("Bass tree view osc 1 (4)");
        ui.Press("ctrl+i");
        ui.Expect("The instance hasn't said how it runs yet.");
        link.Heard.Enqueue(new LinkEvent.Informed(1, new Info(
            "REAPER 7.42", 48000, 512, 0, true, 8, 16, 3, 5_452_595, 750, 0.125f, 0.5f)));
        ui.Wait(50);
        ui.Press("ctrl+i");
        ui.Expect("Instance information list load 12.5 percent, worst block 50");
        ui.Press("down");
        ui.Expect("behind at most 0 milliseconds");
        ui.Press("down");
        ui.Expect("thread pool, 8 tasks");
        ui.Press("down");
        ui.Expect("3 of 16 voices sounding");
        ui.Press("down");
        ui.Expect("memory 5.2 megabytes");
        ui.Press("end");
        ui.Expect("no description");
        ui.Press("up");
        ui.Expect("no author");
        ui.Press("escape");
        var credited = OnePatch();
        link.Heard.Enqueue(new LinkEvent.Patched(1, credited with
        {
            Revision = credited.Revision + 1,
            Patch = credited.Patch with
            {
                Author = "StaticMaster", AuthorTag = "SM", Description = "Algorithm 5.\nLeft out: the wheel.",
            },
        }));
        ui.Wait(50);
        ui.Press("ctrl+i");
        ui.Press("end");
        ui.Expect("Left out: the wheel.");
        ui.Press("up");
        ui.Expect("Algorithm 5.");
        ui.Press("up");
        ui.Expect("description");
        ui.Press("up");
        ui.Expect("author StaticMaster, tag SM");
    }

    /// <summary>Falling behind by more than a driver holds is said once,
    /// with where in the sound the worst block fell, and not again until a
    /// second has passed without it; a slow block the quick ones make up,
    /// whatever its share of its time, is not said.</summary>
    [Fact]
    public void FallingBehindIsSaidOnceUntilASecondWithoutIt()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        Info Told(float worst, float debt, float? after, uint sounding) => new(
            "REAPER 7.42", 48000, 512, 0, true, 8, 16, sounding, 5_452_595, 750, 0.125f, worst,
            WorstAfter: after, WorstSounding: sounding, WorstDebt: debt);
        link.Heard.Enqueue(new LinkEvent.Arrived(1, Hello("a", "Bass")));
        link.Heard.Enqueue(new LinkEvent.Patched(1, OnePatch()));
        ui.Wait(50);
        // A block of 150 percent, made up at once: 5 ms behind at most, not said.
        link.Heard.Enqueue(new LinkEvent.Informed(1, Told(1.5f, 0.005f, 0.1f, 3)));
        ui.Wait(50);
        ui.ExpectNoSpeech();
        link.Heard.Enqueue(new LinkEvent.Informed(1, Told(1.5f, 0.012f, 0.25f, 3)));
        ui.Wait(50);
        ui.Expect("Bass: fell 12 milliseconds behind, 0.25 seconds into the sound, 3 voices.");
        // Still behind, a second later: not said again.
        link.Heard.Enqueue(new LinkEvent.Informed(1, Told(2.25f, 0.03f, 1.25f, 4)));
        ui.Wait(50);
        ui.ExpectNoSpeech();
        // A second without it, and then behind with nothing sounding.
        link.Heard.Enqueue(new LinkEvent.Informed(1, Told(0.4f, 0, null, 0)));
        ui.Wait(50);
        ui.ExpectNoSpeech();
        link.Heard.Enqueue(new LinkEvent.Informed(1, Told(1.04f, 0.011f, null, 0)));
        ui.Wait(50);
        ui.Expect("Bass: fell 11 milliseconds behind, with nothing sounding.");
    }

    /// <summary>The host input's ports are offered with what the host sent
    /// on each in the last second, and the instance's information says the
    /// same; another module's choices are offered as they are.</summary>
    [Fact]
    public void TheHostInputsPortsSayWhatTheyHear()
    {
        var info = new Info("REAPER 7.42", 48000, 512, 0, false, 1, 16, 0, 0, 750, 0.1f, 0.2f,
            Inputs: [0.5f, 0f, 1e-7f, 1f, 0f]);
        string[] ports = ["main", "sidechain 1", "sidechain 2", "sidechain 3", "channels 1 and 2"];
        var port = new Setting("port", new ChoiceValue(0, ports));
        Module Of(string kind) => new(5, "host input 1", kind, "", false, false, Voicing.Global, true, [], [], [port]);
        var warned = $"channels 1 and 2, {PatchView.Channels1And2Warning}";
        Assert.Equal(
            ["main, peak -6 dB", "sidechain 1, silent", "sidechain 2, silent", "sidechain 3, peak 0 dB",
             $"channels 1 and 2, silent, {PatchView.Channels1And2Warning}"],
            PatchView.HeardOptions(Of(PatchView.HostInputKind), port, ports, info));
        Assert.Equal(ports, PatchView.HeardOptions(Of("gain"), port, ports, info));
        Assert.Equal(
            ["main", "sidechain 1", "sidechain 2", "sidechain 3", warned],
            PatchView.HeardOptions(Of(PatchView.HostInputKind), port, ports, null));
        Assert.Contains(
            "inputs: main peak -6 dB, sidechain 1 silent, sidechain 2 silent, sidechain 3 peak 0 dB, channels 1 and 2 silent",
            PatchView.InfoLines(info, null));
        Assert.DoesNotContain(PatchView.InfoLines(info with { Inputs = null }, null), line => line.StartsWith("inputs"));
    }

    [Fact]
    public void AnInstanceThatLeavesTakesItsTreeWithIt()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        link.Heard.Enqueue(new LinkEvent.Arrived(1, Hello("a", "Bass")));
        link.Heard.Enqueue(new LinkEvent.Arrived(2, Hello("b", "Lead")));
        ui.Wait(50);
        link.Heard.Enqueue(new LinkEvent.Left(1, null));
        ui.Wait(50);
        ui.Press("tab");
        ui.Expect("Lead tree view empty");
    }
}

/// <summary>The patch tree: the staircase, the Shift gesture, Delete,
/// Enter, and the palette's commands, with the plugin played by the test.</summary>
public sealed partial class PatchTreeTests
{
    /// <summary>Each test begins with nothing from patches, and no
    /// favourite or recently used module.</summary>
    public PatchTreeTests()
    {
        File.Delete(RecentFromPatches.TestPath!);
        File.Delete(RecentFlows.TestPath!);
        File.Delete(KindLists.TestPath!);
    }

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

    private static Input Sound(string name) => new(name, true, true, 0, "", 0, true, Combines.Adds);
    private static Input Parameter(string name, float rest, string unit = "", float nudge = 0.1f, bool used = true) =>
        new(name, false, false, rest, unit, nudge, used, Combines.Adds);
    private static Output Out(string name, bool audio = true) => new(name, true, audio, -1, 1);

    private static Module Osc(uint id, string name, float pitch = 0) => new(id, name, "oscillator", "An oscillator.", false, false, Voicing.PerVoice, false,
        [Parameter("pitch", pitch, "semitones", 1), Parameter("phase", 0, "cycles")], [Out("audio") with { Description = "Its sound." }],
        [new Setting("shape", new ChoiceValue(0, ["sine", "saw"]), "Which wave it plays.")]);

    /// <summary>osc 1 into gain 1 into the voice sum into the output, and
    /// lfo 1 moving osc 1's pitch through a modulation.</summary>
    private static Patch ThePatch(params Module[] more) => ThePatch(null, more);

    private static Patch ThePatch(string? name, params Module[] more) => new(name, 0,
        [
            Osc(1, "osc 1"),
            Osc(2, "lfo 1"),
            new Module(3, "mod 1", "modulation", "", false, true, Voicing.Follow, false,
                [Sound("signal"), Parameter("minimum", -1), Parameter("maximum", 1)], [Out("out", audio: false)], []),
            new Module(4, "gain 1", "gain", "", false, false, Voicing.Follow, false,
                [Sound("audio"), Parameter("gain", 0.5f)], [Out("audio")], []),
            new Module(5, "voice sum", "voice sum", "", true, false, Voicing.Global, true, [Sound("audio")], [Out("audio")], []),
            new Module(6, "output", "output", "", true, false, Voicing.Global, true, [Sound("audio")], [], []),
            .. more,
        ],
        [
            new Connection(10, new End(1, 0), new End(4, 0), false, Combines.Adds),
            new Connection(11, new End(4, 0), new End(5, 0), false, Combines.Adds),
            new Connection(12, new End(5, 0), new End(6, 0), false, Combines.Adds),
            new Connection(13, new End(2, 0), new End(3, 0), false, Combines.Adds),
            new Connection(14, new End(3, 0), new End(1, 0), false, Combines.Adds),
        ]);

    /// <summary>The controller with one instance connected, focus on osc 1
    /// in the patch tree; `more` are modules after the usual. The roots are
    /// in the order of the sound, a module's modulators above it: lfo 1,
    /// osc 1, gain 1, voice sum, output, then `more` where nothing connects
    /// them, and the polyphony.</summary>
    private static (ShellTestUi, FakeLink) Start(params Module[] more)
    {
        var (ui, link) = StartOnTheFirst(more);
        ui.Press("down");
        return (ui, link);
    }

    /// <summary>As <see cref="Start"/>, with focus where Tab puts it, on
    /// the first of the roots, lfo 1.</summary>
    private static (ShellTestUi, FakeLink) StartOnTheFirst(params Module[] more)
    {
        var link = new FakeLink();
        var ui = new ShellTestUi(CalmSynthProgram.Create(() => link));
        ui.Spawn(CalmSynthProgram.ProgramName);
        link.Heard.Enqueue(new LinkEvent.Arrived(1,
            new Hello(Framing.Version, "CalmSynth", "0.1.0", "a", "Bass", [new Kind("lfo", "LFO", ["modulators"], "An LFO."), new Kind("gain", "Gain", ["mixing"], "Multiplies sound by its gain.")])));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(0, ThePatch(more))));
        ui.Wait(50);
        ui.Press("tab");
        return (ui, link);
    }

    /// <summary>A kit of two operators: its pitch, output, and count at the
    /// module's level, and each operator's ports and settings in a category
    /// named for it, spoken without the category's name inside it.</summary>
    private static Module Kit() => new(7, "fm 1", "classic FM", "", false, false, Voicing.PerVoice, false,
        [
            Parameter("pitch", 0, "semitones", 1),
            Parameter("operator 1 ratio", 3, "times") with { Category = "operator 1" },
            Parameter("operator 1 level", 0) with { Category = "operator 1" },
            Parameter("operator 2 ratio", 2, "times") with { Category = "operator 2" },
        ],
        [Out("audio"), Out("operator 1") with { Category = "operator 1" }],
        [
            new Setting("operators", new WholeValue(2, 1, 64)),
            new Setting("operator 1 shape", new ChoiceValue(0, ["sine", "saw"])) with { Category = "operator 1" },
        ]);

    /// <summary>A kit with pairs: a hardness in hertz, whose middle C is on the
    /// geometric line, and a level in decibels, on the straight one, each one
    /// line with its bass and treble inside; and a bass with no treble, which
    /// is left as it is.</summary>
    private static Module Paired() => new(7, "kit 1", "instrument", "A kit.", false, false, Voicing.PerVoice, true,
        [
            Parameter("pitch", 0, "semitones", 1),
            Parameter("bass hardness", 450, "Hz") with { Category = "exciter", Description = "How hard the hammer is at the bass end." },
            Parameter("treble hardness", 15000, "Hz") with { Category = "exciter" },
            Parameter("noise", 0.03f) with { Category = "exciter" },
            Parameter("bass level", -20, "dB") with { Category = "part" },
            Parameter("treble level", 3, "dB") with { Category = "part" },
            Parameter("bass drum", 1) with { Category = "part" },
        ],
        [Out("audio")], []);

    [Fact]
    public void ABassAndATrebleAreOneLineSayingMiddleCWithTheEndsInside()
    {
        var (ui, _) = Start(Paired());
        using var _ui = ui;
        ui.Press("end");
        ui.Expect("kit 1 (5)");
        ui.Press("right");
        ui.Expect("audio out");
        ui.Press("down");
        ui.Expect("pitch 0 semitones");
        ui.Press("down");
        ui.Expect("exciter (2)");
        ui.Press("right");
        // 450 Hz at A0 to 15 kHz at C8 on the geometric line, 450 * (15000 / 450) ^ (39 / 87),
        // which is 2167.1, said to three figures.
        ui.Expect("hardness 2170 Hz at C 4 (2)");
        ui.Press("right");
        ui.Expect("bass 450 Hz");
        ui.Press("down");
        ui.Expect("treble 15000 Hz");
        ui.Press("left");
        ui.Expect("hardness 2170 Hz at C 4 (2)");
        ui.Press("down");
        ui.Expect("noise 0.03");
        ui.Press("left");
        ui.Expect("exciter (2)");
        ui.Press("down");
        ui.Expect("part (2)");
        ui.Press("right");
        // -20 dB to 3 on the straight line: -20 + 23 * 39 / 87, which is -9.6897.
        ui.Expect("level -9.69 dB at C 4 (2)");
        ui.Press("down");
        ui.Expect("bass drum 1");
    }

    /// <summary>A distortion whose minimixer's auto gain, an input that is a
    /// choice, rests on measured.</summary>
    private static Module Shaper(float autoGain = 1) => new(7, "dist 1", "distortion", "", false, false, Voicing.Follow, false,
        [
            Parameter("drive", 6, "dB", 1),
            Parameter("minimixer auto gain", autoGain, "", 1) with { Category = "minimixer", Options = ["off", "measured", "static"] },
        ],
        [Out("audio")], []);

    [Fact]
    public void AnInputThatIsAChoiceIsSaidChosenAndNudgedByItsOptions()
    {
        var (ui, link) = Start(Shaper());
        using var _ui = ui;
        ui.Press("end");
        ui.Expect("dist 1 (5)");
        ui.Press("right");
        ui.Expect("audio out");
        ui.Press("down");
        ui.Expect("drive 6 dB");
        ui.Press("down");
        ui.Expect("voicing follows its inputs");
        ui.Press("down");
        ui.Expect("minimixer (1)");
        ui.Press("right");
        ui.Expect("auto gain measured");
        // A nudge is the next option, whatever the step.
        ui.Press("ctrl+right");
        ui.Press("ctrl+up");
        Assert.Equal(new SetRest(7, 1, 2), link.Sent[^1]);
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, ThePatch(Shaper(2)))));
        ui.Wait(50);
        ui.Expect("static");
        ui.Press("ctrl+up");
        ui.Expect("The last option.");
        // Chosen from its options, each the value it is.
        ui.Press("enter");
        ui.Press("home");
        ui.Press("enter");
        Assert.Equal(new SetRest(7, 1, 0), link.Sent[^1]);
    }

    [Fact]
    public void PortsInACategoryAreUnderItAndSpokenWithoutItsName()
    {
        var (ui, _) = Start(Kit());
        using var _ui = ui;
        ui.Press("end");
        ui.Expect("fm 1 (7)");
        ui.Press("right");
        ui.Expect("audio out");
        ui.Press("down");
        ui.Expect("pitch 0 semitones");
        ui.Press("down");
        ui.Expect("voicing per voice");
        ui.Press("down");
        ui.Expect("operators 2");
        ui.Press("down");
        ui.Expect("operator 1 (4)");
        ui.Press("right");
        ui.Expect("operator 1 out");
        ui.Press("down");
        ui.Expect("ratio 3 times");
        ui.Press("down");
        ui.Expect("level 0");
        ui.Press("down");
        ui.Expect("shape sine");
        ui.Press("left");
        ui.Expect("operator 1 (4)");
        ui.Press("down");
        ui.Expect("operator 2 (1)");
        ui.Press("left");
        ui.Expect("fm 1 (7)");
    }

    [Fact]
    public void ShiftOnACategorySaysItIsNotAPort()
    {
        var (ui, link) = Start(Kit());
        using var _ui = ui;
        ui.Press("end");
        ui.Press("right");
        ui.Press("down");
        ui.Press("down");
        ui.Press("down");
        ui.Press("down");
        ui.Expect("operator 1 (4)");
        ui.Down(KeyCombo.WithShift(Key.Shift));
        ui.Expect("Not a port; the ports are inside.");
        Assert.Empty(link.Sent);
    }

    [Fact]
    public void TheTreeIsWalkedAsAStaircase()
    {
        var (ui, _) = StartOnTheFirst();
        using var _ui = ui;
        ui.Expect("Bass tree view lfo 1 (6)");
        ui.Press("down");
        ui.Expect("osc 1 (6)");
        ui.Press("right");
        ui.Expect("audio out (1)");
        ui.Press("right");
        ui.Expect("gain 1 audio");
        ui.Press("right");
        ui.Expect("audio in (1)");
        ui.Press("left");
        ui.Expect("gain 1 (5)");
    }

    [Fact]
    public void AModulationIsOneConnection()
    {
        var (ui, _) = Start();
        using var _ui = ui;
        ui.Press("right");
        ui.Press("down");
        ui.Expect("pitch 0 semitones (1)");
        ui.Press("right");
        ui.Expect("lfo 1, adds -1 to 1 semitones");
        ui.Press("right");
        ui.Expect("audio out (1)");
        ui.Press("left");
        ui.Expect("lfo 1 (6)");
    }

    [Fact]
    public void DeleteSendsTheRightRequestAndACoreModuleIsKept()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("right");
        ui.Press("down");
        ui.Press("right");
        ui.Press("delete");
        Assert.Equal(new RemoveConnection(14), link.Sent[^1]);
        ui.Press("left");
        ui.Press("left");
        ui.Press("left");
        ui.Press("delete");
        Assert.Equal(new RemoveModule(1), link.Sent[^1]);
        ui.Press("end");
        ui.Press("delete");
        ui.Expect("output is always there; it cannot be deleted.");
        Assert.Equal(2, link.Sent.Count);
    }

    [Fact]
    public void ShiftHeldFromOnePortToAnotherConnectsThem()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        // lfo 1's output, then with Shift held to gain 1's gain input.
        ui.Press("up");
        ui.Press("right");
        ui.Down(KeyCombo.WithShift(Key.Shift));
        ui.Press("shift+left");
        ui.Press("shift+down");
        ui.Press("shift+down");
        ui.Press("shift+right");
        ui.Press("shift+down");
        ui.Press("shift+down");
        ui.Expect("gain 0.5");
        ui.Up(KeyCombo.Plain(Key.Shift));
        Assert.Equal(new Connect(new End(2, 0), new End(4, 1)), Assert.Single(link.Sent));
    }

    [Fact]
    public void ARestTheHostMovedChangesItsLineAndSaysNothing()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("right");
        ui.Press("down");
        ui.Expect("pitch 0 semitones (1)");
        link.Heard.Enqueue(new LinkEvent.RestsMoved(1, [new RestMoved(1, 0, 12), new RestMoved(4, 1, 0.25f)]));
        ui.Wait(50);
        ui.ExpectNoSpeech();
        ui.Press("up");
        ui.Press("down");
        ui.Expect("pitch 12 semitones (1)");
        // No patch came, so nothing was asked of the plugin.
        Assert.Empty(link.Sent);
    }

    [Fact]
    public void EnterEditsARestAndASetting()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("right");
        ui.Press("down");
        ui.Press("enter");
        ui.Press("ctrl+a");
        ui.Type("12");
        ui.Press("enter");
        Assert.Equal(new SetRest(1, 0, 12), link.Sent[^1]);
        // The plugin has not answered, so the reading is held until a key: that key reads the
        // arrival back in the tree, where it now is.
        ui.Press("end");
        ui.Expect("Bass tree view meta in");
        ui.Press("up");
        ui.Expect("shape sine");
        ui.Press("enter");
        ui.Press("down");
        ui.Press("enter");
        Assert.Equal(new SetSetting(1, "shape", new ChoiceChange(1)), link.Sent[^1]);
    }

    [Fact]
    public void InsertFreeAsksWhichKindAndLandsOnTheNewModule()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("ctrl+shift+p");
        ui.Type("insert free");
        ui.Press("enter");
        // The kinds are in their categories: Enter opens the first, and takes its first kind.
        ui.Press("enter");
        ui.Press("enter");
        Assert.Equal(new Insert(new Free(), "lfo"), link.Sent[^1]);
        // Nothing is read on the way back to the tree: the old module is not where the player
        // is going.
        ui.ExpectNoSpeech();
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, 9)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, ThePatch(Osc(9, "free osc 1")))));
        ui.Wait(50);
        // Back in the tree from the dialog, once, on the new module.
        ui.Expect("Bass tree view free osc 1 (6)");
    }

    [Fact]
    public void AnInsertRefusedSaysWhyAndReadsWhereThePlayerIs()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("ctrl+f");
        ui.Press("enter");
        ui.Press("enter");
        ui.ExpectNoSpeech();
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 0, "the synthesizer is busy; try again", null)));
        ui.Wait(50);
        ui.Expect("the synthesizer is busy; try again", "Bass tree view osc 1 (6)");
    }

    [Fact]
    public void TheKindsAreATreeOfTagsAndAltSpaceSaysWhatAKindIsAltShiftSpaceShowingIt()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("ctrl+f");
        ui.Expect("tree view all modules (2)");
        ui.Press("down");
        ui.Expect("mixing (1)");
        ui.Press("enter");
        ui.Expect("Gain");
        ui.Press("alt+space");
        ui.Expect("Multiplies sound by its gain.");
        ui.Press("alt+shift+space");
        ui.Expect("edit read only multi line Multiplies sound by its gain.");
        ui.Press("escape");
        Assert.Empty(link.Sent);
        ui.Press("enter");
        Assert.Equal(new Insert(new Free(), "gain"), Assert.Single(link.Sent));
    }

    /// <summary>The kinds of the tests of the list by tag: two choruses, an
    /// Airwindows reverb, and two filters, each tagged by what it does,
    /// what kind of effect, and where it came from.</summary>
    private static readonly Kind[] Tagged = [
        new Kind("chorus", "chorus", ["effects", "modulation effects", "CalmSynth"], "A chorus.", ["Origin: CalmSynth", "Inputs: 1 sound, 3 parameters"]),
        new Kind("chorus (Surge XT)", "chorus (Surge XT)", ["effects", "modulation effects", "Surge XT"], "Surge's chorus."),
        new Kind("Galactic (Airwindows)", "Galactic", ["effects", "reverb", "ambience", "Airwindows"], "A huge reverb."),
        new Kind("ladder high pass", "ladder high pass", ["filters", "CalmSynth"], "A ladder's high pass."),
        new Kind("Korg 35 low pass", "Korg 35 low pass", ["filters", "Surge XT"], "Korg 35's low pass."),
    ];

    private static readonly Tag[] TagsOfTagged = [
        new Tag("effects", "Effects on a whole sound.", true),
        new Tag("filters", "Filters.", true),
        new Tag("modulation effects", "Chorus and the like.", false),
        new Tag("reverb", "Reverbs.", false),
        new Tag("Surge XT", "Ported from Surge XT.", false),
    ];

    private static (ShellTestUi Ui, FakeLink Link) StartTagged()
    {
        File.Delete(KindLists.TestPath!);
        var link = new FakeLink();
        var ui = new ShellTestUi(CalmSynthProgram.Create(() => link));
        ui.Spawn(CalmSynthProgram.ProgramName);
        link.Heard.Enqueue(new LinkEvent.Arrived(1, new Hello(Framing.Version, "CalmSynth", "0.1.0", "a", "Bass", Tagged, TagsOfTagged)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(0, ThePatch())));
        ui.Wait(50);
        ui.Press("tab");
        ui.Press("down");
        return (ui, link);
    }

    /// <summary>The top of the list is what kinds do, and every kind;
    /// inside a tag, its kinds, then the tags that would narrow them, each
    /// with how many it would leave; a tag's lines are made as it is
    /// entered, and its count said once (Rory, 9 November 2026).</summary>
    [Fact]
    public void TheKindsAreFoundByTagEachTagSayingHowManyItHolds()
    {
        var (ui, link) = StartTagged();
        using var _ui = ui;
        ui.Press("ctrl+f");
        ui.Expect("tree view all modules (5)");
        ui.Press("down");
        ui.Expect("effects (3)");
        ui.Press("right");
        ui.Expect("chorus");
        ui.Press("down");
        ui.Expect("chorus (Surge XT)");
        ui.Press("down");
        ui.Expect("Galactic");
        ui.Press("down");
        ui.Expect("Airwindows (1)");
        foreach (var tag in new[] { "ambience (1)", "CalmSynth (1)", "modulation effects (2)", "reverb (1)", "Surge XT (1)" })
        {
            ui.Press("down");
            ui.Expect(tag);
        }
        ui.Press("up");
        ui.Expect("reverb (1)");
        // Into a tag within a tag, and out again, the count said as it was.
        ui.Press("right");
        ui.Expect("Galactic");
        ui.Press("left");
        ui.Expect("reverb (1)");
        ui.Press("left");
        ui.Expect("effects (3)");
        // Enter enters a tag as Right does, and takes a kind.
        ui.Press("down");
        ui.Expect("filters (2)");
        ui.Press("enter");
        ui.Expect("ladder high pass");
        ui.Press("down");
        ui.Press("enter");
        Assert.Equal(new Insert(new Free(), "Korg 35 low pass"), Assert.Single(link.Sent));
    }

    /// <summary>Right on a kind goes to the first of the tags after the
    /// kinds, so that tags below a long list are a key away; typeahead
    /// searches what is beside the cursor, then inside it, then outward.</summary>
    [Fact]
    public void RightOnAKindGoesToTheTagsAndTypeaheadSearchesInwardThenOut()
    {
        var (ui, _) = StartTagged();
        using var _ui = ui;
        ui.Press("ctrl+f");
        ui.Press("down");
        ui.Press("right");
        ui.Expect("chorus");
        ui.Press("right");
        ui.Expect("Airwindows (1)");
        ui.Type("g");
        ui.Expect("Galactic");
        // Nothing in effects or the tags inside it begins "gl".
        ui.Type("l");
        ui.ExpectNoSpeech();
        // Searched inward, then out: Korg 35 is no effect, so it is found
        // from the top, in the first branch holding it, all modules.
        ui.Wait(2000);
        ui.Type("k");
        ui.Expect("Korg 35 low pass");
        ui.Press("left");
        ui.Expect("all modules (5)");
        ui.Press("down");
        ui.Expect("effects (3)");
        // At the top, a tag before a kind, and a kind where no tag is called so.
        ui.Type("f");
        ui.Expect("filters (2)");
        ui.Wait(2000);
        ui.Type("k");
        ui.Expect("Korg 35 low pass");
        ui.Press("left");
        ui.Expect("all modules (5)");
    }

    /// <summary>Tab reaches a box saying what the line under the cursor is,
    /// with the kind's details after its description, a fact to a line; a
    /// tag's says what it means and how many it holds.</summary>
    [Fact]
    public void TabReachesWhatTheLineIsWithItsDetails()
    {
        var (ui, _) = StartTagged();
        using var _ui = ui;
        ui.Press("ctrl+f");
        ui.Press("down");
        ui.Press("tab");
        ui.Expect("edit read only multi line Effects on a whole sound.");
        ui.Press("shift+tab");
        ui.Press("right");
        ui.Press("tab");
        ui.Expect("edit read only multi line A chorus.");
        ui.Press("down");
        ui.Expect("blank");
        ui.Press("down");
        ui.Expect("Origin: CalmSynth");
        ui.Press("down");
        ui.Expect("Inputs: 1 sound, 3 parameters");
    }

    /// <summary>Ctrl+D makes a kind a favourite, kept for every instance,
    /// and favourites are a tag at the top and within any other; Ctrl+F
    /// searches what is beside the cursor, by titles, descriptions, and
    /// tags, what it finds a tag of its own, entered at once.</summary>
    [Fact]
    public void FavouritesAreATagAndASearchIsATagOfItsOwn()
    {
        var (ui, link) = StartTagged();
        using var _ui = ui;
        ui.Press("ctrl+f");
        ui.Press("right");
        ui.Expect("chorus");
        ui.Press("ctrl+d");
        ui.Expect("Added to favourites.");
        ui.Press("ctrl+d");
        ui.Expect("Removed from favourites.");
        ui.Press("ctrl+d");
        ui.Press("escape");
        ui.Press("ctrl+f");
        ui.Expect("tree view favourites (1)");
        ui.Press("down");
        ui.Expect("all modules (5)");
        ui.Press("end");
        ui.Expect("filters (2)");
        // Searched within effects, for what its description says.
        ui.Press("up");
        ui.Press("right");
        ui.Press("ctrl+f");
        ui.Type("huge");
        ui.Press("enter");
        ui.Expect("tree view Galactic");
        ui.Press("left");
        ui.Expect("search: huge (1)");
        ui.Press("enter");
        ui.Press("enter");
        Assert.Equal(new Insert(new Free(), "Galactic (Airwindows)"), Assert.Single(link.Sent));
        Assert.Equal(["Galactic (Airwindows)"], KindLists.Load().Recent);
        // At the top a kind is found in the first branch holding it:
        // recently used, then favourites, then all modules.
        ui.Press("ctrl+f");
        ui.Expect("tree view recently used (1)");
        ui.Type("g");
        ui.Expect("Galactic");
        ui.Press("left");
        ui.Expect("recently used (1)");
        ui.Wait(2000);
        ui.Type("c");
        ui.Expect("chorus");
        ui.Press("left");
        ui.Expect("favourites (1)");
        // Both are the tree's commands, so the palette reaches them from the dialog.
        ui.Press("right");
        ui.Press("ctrl+shift+p");
        ui.Type("toggle favourite");
        ui.Press("enter");
        ui.Expect("Removed from favourites.", "tree view chorus");
    }

    [Fact]
    public void AltSpaceSaysWhatTheModuleThePlayerIsInIsAndAltShiftSpaceShowsIt()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("alt+space");
        ui.Expect("An oscillator.");
        // A part with a description of its own says that.
        ui.Press("right");
        ui.Press("alt+space");
        ui.Expect("Its sound.");
        ui.Press("end");
        ui.Press("up");
        ui.Press("alt+space");
        ui.Expect("Which wave it plays.");
        ui.Press("alt+shift+space");
        ui.Expect("edit read only multi line Which wave it plays.");
        ui.Press("escape");
        // One without says what its module is.
        ui.Press("home");
        ui.Press("down");
        ui.Press("alt+space");
        ui.Expect("An oscillator.");
        Assert.Empty(link.Sent);
    }

    /// <summary>An input a setting has labelled, as Twist's engine labels
    /// harmonics, is shown and described by its label; commands still name
    /// its port.</summary>
    [Fact]
    public void AnInputIsShownByTheLabelItsEngineGivesIt()
    {
        var twist = new Module(7, "twist 1", "twist (Surge XT)", "", false, false, Voicing.PerVoice, false,
            [new Input("harmonics", false, false, 0.5f, "", 0.05f, true, Combines.Adds, "Which bank of waves plays.", Label: "bank")],
            [Out("audio")], []);
        var (ui, link) = Start(twist);
        using var _ui = ui;
        ui.Press("end");
        ui.Expect("twist 1 (4)");
        ui.Press("right");
        ui.Expect("audio out");
        ui.Press("down");
        ui.Expect("bank 0.5");
        ui.Press("alt+space");
        ui.Expect("Which bank of waves plays.");
        ui.Press("ctrl+up");
        Assert.Equal(new SetRest(7, 0, 0.55f), link.Sent[^1]);
    }

    [Fact]
    public void ReplaceAsksForAKindFromTheTree()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("ctrl+r");
        ui.Press("down");
        ui.Press("enter");
        ui.Press("enter");
        Assert.Equal(new Replace(1, "gain"), Assert.Single(link.Sent));
    }

    [Fact]
    public void CtrlCCopiesTheModuleThePlayerIsInToAFile()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        // From a part of osc 1 as from osc 1 itself.
        ui.Press("right");
        ui.Press("ctrl+c");
        var copy = Assert.IsType<CopyModule>(Assert.Single(link.Sent));
        Assert.Equal(1u, copy.Module);
        Assert.EndsWith(".calmsynth", copy.Path);
        Directory.Delete(Path.GetDirectoryName(copy.Path)!, recursive: true);
    }

    [Fact]
    public void TheVelocityAddIsFirstAndAWholeNumberFromMinus127To127()
    {
        var (ui, link) = StartOnTheFirst();
        using var _ui = ui;
        // Above the first module, and not where Tab lands.
        ui.Press("up");
        ui.Expect("MIDI velocity add 0");
        ui.Press("ctrl+down");
        Assert.Equal(new SetVelocityAdd(-1), link.Sent[^1]);
        ui.Press("enter");
        ui.Press("ctrl+a");
        ui.Type("200");
        ui.Press("enter");
        ui.Expect("A whole number from -127 to 127.");
        ui.Press("ctrl+a");
        ui.Type("-20");
        ui.Press("enter");
        Assert.Equal(new SetVelocityAdd(-20), link.Sent[^1]);
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, ThePatch() with { VelocityAdd = -20 })));
        ui.Wait(50);
        // Heard as the value alone, as a nudged node's arrival is.
        ui.Expect("-20");
        ui.Press("down");
        ui.Press("up");
        ui.Expect("MIDI velocity add -20");
    }

    [Fact]
    public void AMacroIsSetOnItsModuleInItsRangeAndTheHostsMovesAreNotSaid()
    {
        var speed = new Module(7, "speed", "macro", "", false, false, Voicing.Global, true,
            [], [Out("value", audio: false)],
            [new Setting("macro", new WholeValue(1, 1, 1024)), new Setting("range", new ChoiceValue(1, ["0 to 1", "-1 to 1"]))]);
        var (ui, link) = Start(speed);
        using var _ui = ui;
        // In the middle of the host's travel, which is 0 from -1 to 1.
        link.Heard.Enqueue(new LinkEvent.MacrosMoved(1, [new MacroValue(1, 0.5f)]));
        ui.Wait(50);
        // The macros at the top, below the note, which this patch has not.
        ui.Press("home");
        ui.Press("down");
        ui.Expect("speed (5)");
        ui.Press("right");
        ui.Press("down");
        ui.Expect("value 0");
        // A nudge is a twentieth, sent where the host has it, and said when it comes back.
        ui.Press("ctrl+up");
        Assert.Equal(new SetMacro(1, 0.525f), link.Sent[^1]);
        link.Heard.Enqueue(new LinkEvent.MacrosMoved(1, [new MacroValue(1, 0.525f)]));
        ui.Wait(50);
        ui.Expect("0.05");
        // The host moving it is no news.
        link.Heard.Enqueue(new LinkEvent.MacrosMoved(1, [new MacroValue(1, 1f)]));
        ui.Wait(50);
        ui.ExpectNoSpeech();
        ui.Press("ctrl+up");
        ui.Expect("1 is the most.");
        ui.Press("enter");
        ui.Press("ctrl+a");
        ui.Type("2");
        ui.Press("enter");
        ui.Expect("From -1 to 1.");
        ui.Press("ctrl+a");
        ui.Type("-1");
        ui.Press("enter");
        Assert.Equal(new SetMacro(1, 0f), link.Sent[^1]);
    }

    /// <summary>A note as the plugin gives it: its bend range, and how its
    /// notes become voices, in their category, poly with 16 voices, or mono
    /// with glide, with the settings not in use as said.</summary>
    private static Module Note(uint id, bool mono = false)
    {
        string[] polyphonies = ["mono with glide", "mono retriggering", "1 voice", .. Enumerable.Range(2, 63).Select(n => $"{n} voices")];
        string[] held = ["all", .. Enumerable.Range(1, 64).Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture))];
        static Setting In(Setting setting, bool unused = false, double nudge = 0) =>
            setting with { Category = "polyphony", Unused = unused, Nudge = nudge };
        return new Module(id, "note", "note", "", true, false, Voicing.PerVoice, false, [], [Out("velocity", audio: false)],
        [
            new Setting("bend range", new NumberValue(2, "semitones")),
            In(new Setting("polyphony", new ChoiceValue(mono ? 0u : 17u, polyphonies))),
            In(new Setting("notes held", new ChoiceValue(0, held)), unused: mono),
            In(new Setting("smart glide", new ChoiceValue(0, ["off", "retargeting", "nearest", "from the last note"])), unused: mono),
            In(new Setting("chord window", new NumberValue(50, "milliseconds")), unused: true, nudge: 1),
            In(new Setting("glide by", new ChoiceValue(0, ["time", "rate"])), unused: !mono),
            In(new Setting("glide time", new NumberValue(0.1, "seconds")), unused: !mono, nudge: 0.01),
            In(new Setting("glide rate", new NumberValue(24, "semitones per second")), unused: true, nudge: 1),
            In(new Setting("glide halfway", new NumberValue(0.5, "")), unused: !mono, nudge: 0.05),
            In(new Setting("glide always", new SwitchValue(false)), unused: !mono),
            In(new Setting("release hold", new NumberValue(0, "milliseconds")), nudge: 1),
            In(new Setting("old notes", new ChoiceValue(0, ["as the polyphony suits", "ring out", "fade out"]))),
            In(new Setting("spares", new WholeValue(8, 1, 32))),
            In(new Setting("fade time", new NumberValue(3, "milliseconds")), nudge: 0.5),
        ]);
    }

    /// <summary>How the notes become voices is the note's, its settings in
    /// a category "polyphony" (docs/ideas.md, section 2.6), those not in use
    /// as the others stand not shown: a poly note's glide, and a mono note's
    /// notes held and smart glide.</summary>
    [Fact]
    public void ThePolyphonyIsTheNotesAndShowsWhatIsInUse()
    {
        var (ui, link) = Start(Note(7));
        using var _ui = ui;
        // The note is the first root, after the velocity add.
        ui.Press("home");
        ui.Press("down");
        ui.Expect("note (4)");
        ui.Press("right");
        ui.Expect("velocity out");
        ui.Press("down");
        ui.Press("down");
        ui.Expect("bend range 2 semitones");
        ui.Press("down");
        ui.Expect("polyphony (7)");
        ui.Press("right");
        ui.Expect("polyphony 16 voices");
        ui.Press("down");
        ui.Expect("notes held all");
        ui.Press("down");
        ui.Expect("smart glide off");
        // The chord window and the glide are not in use: on to the release hold.
        ui.Press("down");
        ui.Expect("release hold 0 milliseconds");
        // A number nudged by what its setting says, to the note.
        ui.Press("ctrl+up");
        Assert.Equal(new SetSetting(7, "release hold", new NumberChange(1)), link.Sent[^1]);
        ui.Press("down");
        ui.Expect("old notes as the polyphony suits");
        ui.Press("down");
        ui.Expect("spares 8");
        ui.Press("ctrl+up");
        Assert.Equal(new SetSetting(7, "spares", new WholeChange(9)), link.Sent[^1]);
        ui.Press("down");
        ui.Expect("fade time 3 milliseconds");
        ui.Press("ctrl+up");
        Assert.Equal(new SetSetting(7, "fade time", new NumberChange(3.5)), link.Sent[^1]);
        // The list of polyphonies starts with mono.
        ui.Press("home");
        ui.Press("enter");
        ui.Press("home");
        ui.Expect("mono with glide");
        ui.Press("enter");
        Assert.Equal(new SetSetting(7, "polyphony", new ChoiceChange(0)), link.Sent[^1]);
    }

    [Fact]
    public void AMonoNoteShowsItsGlide()
    {
        var (ui, link) = Start(Note(7, mono: true));
        using var _ui = ui;
        ui.Press("home");
        ui.Press("down");
        ui.Press("right");
        ui.Press("end");
        ui.Expect("polyphony (9)");
        ui.Press("right");
        ui.Expect("polyphony mono with glide");
        ui.Press("down");
        ui.Expect("glide by time");
        ui.Press("down");
        ui.Expect("glide time 0.1 seconds");
        ui.Press("ctrl+up");
        Assert.Equal(new SetSetting(7, "glide time", new NumberChange(0.11)), link.Sent[^1]);
        ui.Press("down");
        ui.Expect("glide halfway 0.5");
        ui.Press("ctrl+down");
        Assert.Equal(new SetSetting(7, "glide halfway", new NumberChange(0.45)), link.Sent[^1]);
        ui.Press("down");
        ui.Expect("glide always off");
        ui.Press("down");
        ui.Expect("release hold 0 milliseconds");
    }

    [Fact]
    public void EachInsertHasItsKey()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        // On osc 1: beside it; with two inputs, nothing is before it.
        ui.Press("ctrl+e");
        ui.Press("down");
        ui.Press("enter");
        ui.Press("enter");
        Assert.Equal(new Insert(new Beside(1), "gain"), link.Sent[^1]);
        ui.Press("ctrl+b");
        Assert.Single(link.Sent);
        // On osc 1's output connection to gain 1: between.
        ui.Press("right");
        ui.Press("right");
        // Gain now heads "recently used", at the top; then lfo will.
        ui.Press("ctrl+t");
        ui.Press("down");
        ui.Press("enter");
        ui.Press("enter");
        Assert.Equal(new Insert(new Between(10), "lfo"), link.Sent[^1]);
        ui.Press("ctrl+f");
        ui.Press("enter");
        ui.Press("enter");
        Assert.Equal(new Insert(new Free(), "lfo"), link.Sent[^1]);
        // On gain 1's audio input: before. And before its gain, a parameter, which the new
        // module then modulates.
        ui.Press("right");
        ui.Press("ctrl+b");
        ui.Press("enter");
        ui.Press("enter");
        Assert.Equal(new Insert(new Before(4, 0), "lfo"), link.Sent[^1]);
        ui.Press("down");
        ui.Press("ctrl+b");
        ui.Press("enter");
        ui.Press("enter");
        Assert.Equal(new Insert(new Before(4, 1), "lfo"), link.Sent[^1]);
    }

    /// <summary>Insert before on a meta in asks for a kind and inserts it by
    /// a meta connection with the module (Rory, 29 November 2026).</summary>
    [Fact]
    public void InsertBeforeAMetaPortInsertsByAMetaConnection()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        // osc 1's last line is its meta in.
        ui.Press("right");
        ui.Press("end");
        ui.Expect("meta in");
        ui.Press("ctrl+b");
        ui.Press("down");
        ui.Press("enter");
        ui.Press("enter");
        Assert.Equal(new Insert(new Meta(1), "gain"), Assert.Single(link.Sent));
    }

    [Fact]
    public void InsertBeforeAnOutputGoesBeforeTheConnectionsLeavingIt()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        // On osc 1's output.
        ui.Press("right");
        ui.Press("ctrl+b");
        ui.Press("enter");
        ui.Press("enter");
        Assert.Equal(new Insert(new Leaving(1, 0), "lfo"), Assert.Single(link.Sent));
    }

    [Fact]
    public void ControlArrowsNudgeByTheInputsStepAndCountFromWhatWasSent()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("right");
        ui.Press("down");
        // Pitch nudges by a semitone; the second counts from the first,
        // though no patch has come back between them.
        ui.Press("ctrl+up");
        ui.Press("ctrl+up");
        Assert.Equal([new SetRest(1, 0, 1), new SetRest(1, 0, 2)], link.Sent);
        // Phase by a tenth, and tenths stay tenths.
        ui.Press("down");
        ui.Press("ctrl+down");
        ui.Press("ctrl+down");
        ui.Press("ctrl+down");
        Assert.Equal(new SetRest(1, 1, -0.3f), link.Sent[^1]);
        // Nothing to nudge on a module or a choice.
        ui.Press("left");
        ui.Press("ctrl+up");
        ui.Press("right");
        ui.Press("end");
        ui.Press("ctrl+up");
        Assert.Equal(5, link.Sent.Count);
    }

    [Fact]
    public void ANudgeAnsweredCountsFromThePatchAfterItWhateverThePatchHolds()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("right");
        ui.Press("down");
        ui.Press("ctrl+up");
        Assert.Equal(new SetRest(1, 0, 1), link.Sent[^1]);
        // Answered, and the patch after it has the pitch elsewhere, as one set
        // by other means would: the next nudge counts from there, and not from
        // what was sent (Rory, 17 October 2026: it counted from the old value
        // until the controller was restarted).
        var patch = ThePatch();
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 2, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(2,
            patch with { Modules = [Osc(1, "osc 1", pitch: 7), .. patch.Modules.Skip(1)] })));
        ui.Wait(50);
        ui.Press("ctrl+up");
        Assert.Equal(new SetRest(1, 0, 8), link.Sent[^1]);
    }

    [Fact]
    public void ControlLeftAndRightScaleTheNudgeStepByFives()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("right");
        ui.Press("down");
        ui.Press("ctrl+right");
        ui.Expect("Step 5 semitones, 5 times.");
        ui.Press("ctrl+up");
        Assert.Equal(new SetRest(1, 0, 5), link.Sent[^1]);
        ui.Press("ctrl+right");
        ui.Press("ctrl+right");
        ui.Expect("25 times is the largest step.");
        // A fifth of a tenth on the phase.
        ui.Press("ctrl+left");
        ui.Press("ctrl+left");
        ui.Press("down");
        ui.Press("ctrl+left");
        ui.Expect("Step 0.02 cycles, a fifth.");
        ui.Press("ctrl+down");
        Assert.Equal(new SetRest(1, 1, -0.02f), link.Sent[^1]);
        // Off a number, the factor alone.
        ui.Press("left");
        ui.Press("ctrl+left");
        ui.Expect("Step a twenty-fifth.");
    }

    [Fact]
    public void F3NamesTheInstanceAndTheTreeTakesTheName()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("f3");
        ui.Press("ctrl+a");
        ui.Type("Wobble");
        ui.Press("enter");
        Assert.Equal(new RenameInstance("Wobble"), link.Sent[^1]);
        // Nothing until the plugin has renamed it: not the old name first.
        ui.ExpectNoSpeech();
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, ThePatch("Wobble"))));
        ui.Wait(50);
        // Back on the tree once, by its new name.
        ui.Expect("Wobble tree view osc 1 (6)");
        ui.Input(Srui.InputKind.SpeakFocus);
        ui.Expect("Wobble tree view osc 1 (6)");
    }

    [Fact]
    public void EnterGoesRoundAModulesVoicingAndAFixedOneHasNone()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        // osc 1 plays per voice: its outputs, inputs, then its voicing.
        ui.Press("right");
        ui.Press("end");
        ui.Press("up");
        ui.Press("up");
        ui.Expect("voicing per voice");
        ui.Press("enter");
        Assert.Equal(new SetVoicing(1, Voicing.Global), link.Sent[^1]);
        // The output's voicing is its nature, and not shown.
        ui.Press("left");
        ui.Press("end");
        ui.Expect("output (1)");
        ui.Press("right");
        ui.Expect("audio in (1)");
        // Its only child: Down wraps onto it without a word.
        ui.Press("down");
        ui.ExpectNoSpeech();
    }

    [Fact]
    public void WithoutFilesSavingAndOpeningSaySoAndSendNothing()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("ctrl+s");
        ui.Expect("Files cannot be browsed here.");
        ui.Press("ctrl+o");
        ui.Expect("Files cannot be browsed here.");
        Assert.Empty(link.Sent);
    }

    [Fact]
    public void ANudgeIsHeardAsTheValueAloneAndADialogOpenedOnAParameterIsNotNamedForIt()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("right");
        ui.Press("down");
        ui.Press("ctrl+up");
        var patch = ThePatch();
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1,
            patch with { Modules = [Osc(1, "osc 1", pitch: 1), .. patch.Modules.Skip(1)] })));
        ui.Wait(50);
        ui.Expect("1 semitone");
        // The number box and the option list are the parameter's own.
        ui.Press("enter");
        ui.Expect("edit selected 1");
        ui.Press("escape");
        ui.Press("end");
        ui.Press("up");
        ui.Press("enter");
        ui.Expect("list sine");
    }

    [Fact]
    public void ACommandThatCannotActHereSaysWhy()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        // On osc 1, which has no input for sound: on a module, only its one input for sound.
        ui.Press("ctrl+b");
        ui.Expect("Can only insert before an input or an output.");
        ui.Press("ctrl+t");
        ui.Expect("Can only insert into a connection.");
        ui.Press("ctrl+down");
        ui.Expect("Can only nudge a number.");
        // Its pitch is modulated: a modulation is not a connection to insert into.
        ui.Press("right");
        ui.Press("down");
        ui.Press("right");
        ui.Press("ctrl+t");
        ui.Expect("Can't insert into a modulation.");
        ui.Press("ctrl+e");
        ui.Expect("Can only insert beside a module.");
        ui.Press("ctrl+r");
        ui.Expect("Can only replace a module.");
        ui.Press("ctrl+c");
        ui.Expect("Can only copy a module.");
        // The output: always there.
        ui.Press("left");
        ui.Press("left");
        ui.Press("end");
        ui.Press("ctrl+e");
        ui.Expect("Can't insert beside the output.");
        ui.Press("ctrl+r");
        ui.Expect("The output can't be replaced.");
        ui.Press("ctrl+c");
        ui.Expect("The output can't be copied.");
        Assert.Empty(link.Sent);
        // Its one audio input: before it, it can.
        ui.Press("ctrl+b");
        ui.Press("enter");
        ui.Press("enter");
        Assert.Equal(new Insert(new Before(6, 0), "lfo"), Assert.Single(link.Sent));
    }

    [Fact]
    public void WithNoKeyTrackingTheFrequencyIsShownAndThePitchIsNot()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        // osc 1 as the plugin has it with no key tracking: its pitch, which lfo 1 still moves,
        // not used, and its frequency used.
        var patch = ThePatch();
        var untracked = Osc(1, "osc 1") with
        {
            Inputs = [Parameter("pitch", 0, "semitones", 1, used: false), Parameter("phase", 0, "cycles"),
                Parameter("frequency", 2, "Hz", 1)],
        };
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1,
            patch with { Modules = [untracked, .. patch.Modules.Skip(1)] })));
        ui.Wait(50);
        ui.Press("right");
        ui.Press("down");
        ui.Expect("phase 0 cycles");
        ui.Press("down");
        ui.Expect("frequency 2 Hz");
        // From lfo 1, the connection into the pitch leads nowhere to be seen, and says so.
        ui.Press("left");
        ui.Press("up");
        ui.Press("right");
        ui.Press("right");
        ui.Expect("osc 1 pitch, adds -1 to 1 semitones, not used");
        ui.Press("right");
        ui.Expect("That input is not used as its module is set.");
    }

    [Fact]
    public void AModulationMadeByShiftAsksForItsRangeAndOperatorAtOnce()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("up");
        ui.Press("right");
        ui.Down(KeyCombo.WithShift(Key.Shift));
        ui.Press("shift+left");
        ui.Press("shift+down");
        ui.Press("shift+down");
        ui.Press("shift+right");
        ui.Press("shift+down");
        ui.Press("shift+down");
        ui.Up(KeyCombo.Plain(Key.Shift));
        Assert.Equal(new Connect(new End(2, 0), new End(4, 1)), Assert.Single(link.Sent));
        // The plugin makes a modulation between them.
        var patch = ThePatch();
        var modulation = new Module(7, "mod 2", "modulation", "", false, true, Voicing.Follow, false,
            [Sound("signal"), Parameter("minimum", 1), Parameter("maximum", 2)], [Out("out", audio: false)], []);
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, patch with
        {
            Modules = [.. patch.Modules, modulation],
            Connections = [.. patch.Connections,
                new Connection(15, new End(2, 0), new End(7, 0), false, Combines.Adds),
                new Connection(16, new End(7, 0), new End(4, 1), false, Combines.Multiplies)],
        })));
        ui.Wait(50);
        ui.Expect("minimum edit selected 1");
        ui.Press("tab");
        ui.Press("ctrl+a");
        ui.Type("4");
        ui.Press("tab");
        ui.Expect("operator list multiplies");
        ui.Press("up");
        ui.Press("enter");
        Assert.Equal([new SetRest(7, 2, 4), new SetCombines(16, Combines.Adds)], link.Sent.Skip(1));
    }

    [Fact]
    public void InsertBeforeAParameterAsksForTheModulationsRangeAtOnce()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        // On gain 1's gain: an LFO before it modulates it.
        ui.Press("down");
        ui.Press("right");
        ui.Press("down");
        ui.Press("down");
        ui.Expect("gain 0.5");
        ui.Press("ctrl+b");
        ui.Press("enter");
        ui.Press("enter");
        Assert.Equal(new Insert(new Before(4, 1), "lfo"), Assert.Single(link.Sent));
        ui.ExpectNoSpeech();
        // The plugin makes the LFO, and a modulation from it to the gain.
        var patch = ThePatch(Osc(9, "lfo 2"));
        var modulation = new Module(7, "mod 2", "modulation", "", false, true, Voicing.Follow, false,
            [Sound("signal"), Parameter("minimum", 0), Parameter("maximum", 1)], [Out("out", audio: false)], []);
        var made = patch with
        {
            Modules = [.. patch.Modules, modulation],
            Connections = [.. patch.Connections,
                new Connection(15, new End(9, 0), new End(7, 0), false, Combines.Adds),
                new Connection(16, new End(7, 0), new End(4, 1), false, Combines.Adds)],
        };
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, 9)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, made)));
        ui.Wait(50);
        // The modulation's dialog, as one made with Shift has, and not the tree on the way.
        ui.Expect("minimum edit selected 0");
        ui.Press("tab");
        ui.Press("ctrl+a");
        ui.Type("2");
        ui.Press("enter");
        Assert.Equal([new SetRest(7, 2, 2)], link.Sent.Skip(1));
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(2, 2, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(2, made)));
        ui.Wait(50);
        // Back in the tree, once, on the new module, which is above the gain it moves.
        ui.Expect("Bass tree view lfo 2 (6)");
        ui.Press("down");
        ui.Expect("gain 1 (5)");
    }

    [Fact]
    public void TheModulationsDialogSetsWhereItsModulatorIsLowestAndHighest()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("down");
        ui.Press("right");
        ui.Press("down");
        ui.Press("down");
        ui.Expect("gain 0.5");
        ui.Press("ctrl+b");
        ui.Press("enter");
        ui.Press("enter");
        // The modulation as the plugin sends it, with its settings.
        var patch = ThePatch(Osc(9, "lfo 2"));
        var modulation = new Module(7, "mod 2", "modulation", "", false, true, Voicing.Follow, false,
            [Sound("signal"), Parameter("minimum", 0), Parameter("maximum", 1)], [Out("out", audio: false)],
            [new Setting("lowest", new NumberValue(-69, "")), new Setting("highest", new NumberValue(58, ""))]);
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, 9)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, patch with
        {
            Modules = [.. patch.Modules, modulation],
            Connections = [.. patch.Connections,
                new Connection(15, new End(9, 0), new End(7, 0), false, Combines.Adds),
                new Connection(16, new End(7, 0), new End(4, 1), false, Combines.Adds)],
        })));
        ui.Wait(50);
        ui.Expect("minimum edit selected 0");
        // After the operator, before OK; one left alone is not sent.
        ui.Press("tab");
        ui.Press("tab");
        ui.Press("tab");
        ui.Expect("modulator lowest edit selected -69");
        // A note typed is its key as the note module counts it.
        ui.Press("ctrl+a");
        ui.Type("e2");
        ui.Press("tab");
        ui.Expect("modulator highest edit selected 58");
        ui.Press("tab");
        ui.Expect("OK button");
        ui.Press("enter");
        Assert.Equal([new SetSetting(7, "lowest", new NumberChange(-29))], link.Sent.Skip(1));
    }

    [Fact]
    public void InsertBeforeAnInputForSoundAsksNothing()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("down");
        ui.Press("right");
        ui.Press("down");
        ui.Expect("audio in (1)");
        ui.Press("ctrl+b");
        ui.Press("enter");
        ui.Press("enter");
        Assert.Equal(new Insert(new Before(4, 0), "lfo"), Assert.Single(link.Sent));
        // The plugin threads the new module into the sound: osc 1 into it, and it into gain 1.
        var patch = ThePatch(Osc(9, "lfo 2") with { Inputs = [Sound("audio")] });
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, 9)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, patch with
        {
            Connections = [.. patch.Connections.Where(c => c.Id != 10),
                new Connection(15, new End(1, 0), new End(9, 0), false, Combines.Adds),
                new Connection(16, new End(9, 0), new End(4, 0), false, Combines.Adds)],
        })));
        ui.Wait(50);
        ui.Expect("Bass tree view lfo 2 (5)");
    }

    [Fact]
    public void InsertBeforeAnInputThatTakesOneKindMakesItWithoutAsking()
    {
        // A wavetable oscillator's copy FM takes another's copies alone.
        var waves = new Module(9, "waves 1", "wavetable oscillator", "", false, false, Voicing.PerVoice, false,
            [Sound("copy FM") with { Takes = "wavetable" }], [Out("audio")], []);
        var (ui, link) = Start(waves);
        using var _ui = ui;
        ui.Press("end");
        ui.Press("right");
        ui.Press("down");
        ui.Expect("copy FM in");
        // No list of kinds: the insert is sent at once.
        ui.Press("ctrl+b");
        Assert.Equal(new Insert(new Before(9, 0), "wavetable"), Assert.Single(link.Sent));
    }

    private static readonly string OtherPatch = TestPaths.Native(@"C:\Patches\Other.calmsynth");

    /// <summary>A patch read from a file to choose from: the usual patch,
    /// lfo 1 into osc 1's pitch, osc 1 into gain 1 into the voice sum.</summary>
    private static Reply ReadOther(ulong id) => new(id, 0, null, null, Read: ThePatch());

    [Fact]
    public void WhileAPatchIsReadThatIsSaidAndTheTreeIsNotReadBeforeTheChooser()
    {
        PatchView.TestPatchPath = OtherPatch;
        try
        {
            var (ui, link) = Start();
            using var _ui = ui;
            ui.Press("ctrl+f");
            ui.Press("tab");
            ui.Press("tab");
            ui.Press("enter");
            ui.Expect("Reading Other. Cancel button");
            link.Heard.Enqueue(new LinkEvent.Replied(1, ReadOther(1)));
            ui.Wait(50);
            ui.Expect("Modules of Other multi select tree view osc 1, oscillator collapsed (2)");
            ui.Press("escape");
            ui.Expect("Bass tree view osc 1 (6)");
            // Read again and cancelled while reading: back on the tree, and a late answer opens
            // nothing.
            ui.Press("ctrl+f");
            ui.Press("tab");
            ui.Press("tab");
            ui.Press("enter");
            ui.Expect("Reading Other. Cancel button");
            ui.Press("escape");
            ui.Expect("Bass tree view osc 1 (6)");
            link.Heard.Enqueue(new LinkEvent.Replied(1, ReadOther(2)));
            ui.Wait(50);
            ui.ExpectNoSpeech();
        }
        finally
        {
            PatchView.TestPatchPath = null;
        }
    }

    [Fact]
    public void FromAPatchTheModulesChosenAreInsertedAndWhatChangedIsSaid()
    {
        PatchView.TestPatchPath = OtherPatch;
        try
        {
            var (ui, link) = Start();
            using var _ui = ui;
            ui.Press("ctrl+f");
            ui.Press("tab");
            ui.Press("tab");
            ui.Press("enter");
            ui.Wait(50);
            Assert.Equal(new ReadPatch(OtherPatch), Assert.Single(link.Sent));
            link.Heard.Enqueue(new LinkEvent.Replied(1, ReadOther(1)));
            ui.Wait(50);
            ui.Drain();
            // On gain 1, Shift+Space takes it and everything that feeds it, through the
            // modulation, but not the voice sum.
            ui.Press("down");
            ui.Press("down");
            ui.Expect("gain 1, Gain collapsed (2)");
            ui.Press("shift+space");
            ui.Expect("gain 1 and 2 more checked");
            ui.Press("enter");
            // Nothing until the plugin answers: not the tree as it was, as the chooser closes
            // (Rory, 5 October 2026).
            ui.ExpectNoSpeech();
            ui.Wait(50);
            ui.ExpectNoSpeech();
            Assert.Equal(new InsertFrom(OtherPatch, ["osc 1", "lfo 1", "gain 1"], new Free()), link.Sent[^1]);
            link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(2, 1, null, 9, Said: ["osc 1 is osc 2 here."])));
            link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, ThePatch(Osc(9, "osc 2")))));
            ui.Wait(50);
            ui.Expect("osc 1 is osc 2 here.", "Bass tree view osc 2 (6)");
        }
        finally
        {
            PatchView.TestPatchPath = null;
        }
    }

    /// <summary>Inserts osc 1 and gain 1 of the other patch, free, and
    /// answers as the plugin would, refused where there is an error.</summary>
    private static void InsertFromOther(ShellTestUi ui, FakeLink link, string? error = null)
    {
        ui.Press("ctrl+f");
        ui.Press("tab");
        ui.Press("tab");
        ui.Press("enter");
        ui.Wait(50);
        var reading = (ulong)link.Sent.Count;
        link.Heard.Enqueue(new LinkEvent.Replied(1, ReadOther(reading)));
        ui.Wait(50);
        // Checked out of order: gain 1, then osc 1.
        ui.Press("down");
        ui.Press("down");
        ui.Press("space");
        ui.Press("up");
        ui.Press("up");
        ui.Press("space");
        ui.Press("enter");
        ui.Wait(50);
        Assert.Equal(new InsertFrom(OtherPatch, ["osc 1", "gain 1"], new Free()), link.Sent[^1]);
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(reading + 1, 1, error, error is null ? 9 : null)));
        if (error is null)
            link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, ThePatch(Osc(9, "osc 2")))));
        ui.Wait(50);
        ui.Drain();
    }

    [Fact]
    public void WhatWasInsertedFromAPatchIsLastAmongTheKindsNamedForThePatchFirst()
    {
        PatchView.TestPatchPath = OtherPatch;
        try
        {
            var (ui, link) = Start();
            using var _ui = ui;
            InsertFromOther(ui, link);
            ui.Press("ctrl+f");
            ui.Drain();
            // Typing the patch's name finds it, the modules in the patch's order.
            ui.Type("oth");
            ui.Expect("Other osc 1, gain 1");
            ui.Press("alt+space");
            ui.Expect(OtherPatch);
            ui.Press("left");
            ui.Expect("From patches (1)");
            // Enter inserts it at once, with no file to pick and nothing to choose.
            ui.Press("right");
            ui.Press("enter");
            ui.Wait(50);
            Assert.Equal(new InsertFrom(OtherPatch, ["osc 1", "gain 1"], new Free()), link.Sent[^1]);
            // The same modules again are not a second entry.
            link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply((ulong)link.Sent.Count, 2, null, 10)));
            ui.Wait(50);
            Assert.Single(RecentFromPatches.Load());
            // In the form the command line reads (protocol::recent_from_patches_path).
            var json = JsonNode.Parse(File.ReadAllText(RecentFromPatches.TestPath!))!;
            Assert.Equal(OtherPatch, (string?)json["recent"]![0]!["path"]);
            Assert.Equal("gain 1", (string?)json["recent"]![0]!["modules"]![1]);
        }
        finally
        {
            PatchView.TestPatchPath = null;
        }
    }

    [Fact]
    public void AnInsertFromAPatchRefusedIsNotRecent()
    {
        PatchView.TestPatchPath = OtherPatch;
        try
        {
            var (ui, link) = Start();
            using var _ui = ui;
            InsertFromOther(ui, link, "nothing chosen takes sound in, to go between");
            Assert.Empty(RecentFromPatches.Load());
        }
        finally
        {
            PatchView.TestPatchPath = null;
        }
    }

    [Fact]
    public void ShiftEnterOnARecentEntryChoosesAgainWithItsModulesChecked()
    {
        RecentFromPatches.Record(OtherPatch, ["lfo 1", "gain 1"]);
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("ctrl+f");
        ui.Type("oth");
        ui.Expect("Other lfo 1, gain 1");
        ui.Press("shift+enter");
        ui.Wait(50);
        Assert.Equal(new ReadPatch(OtherPatch), Assert.Single(link.Sent));
        link.Heard.Enqueue(new LinkEvent.Replied(1, ReadOther(1)));
        ui.Wait(50);
        ui.Drain();
        // osc 1 added to the two already checked.
        ui.Press("space");
        ui.Press("enter");
        ui.Wait(50);
        Assert.Equal(new InsertFrom(OtherPatch, ["osc 1", "lfo 1", "gain 1"], new Free()), link.Sent[^1]);
    }

    [Fact]
    public void ARecentEntryWhoseModuleHasGoneIsForgottenAndThatIsSaid()
    {
        RecentFromPatches.Record(OtherPatch, ["lfo 1", "gain 1"]);
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("ctrl+f");
        ui.Type("oth");
        ui.Press("enter");
        ui.Wait(50);
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 0, "that patch has no module called lfo 1", null)));
        ui.Wait(50);
        ui.Expect("that patch has no module called lfo 1. Entry removed.", "Bass tree view osc 1 (6)");
        Assert.Empty(RecentFromPatches.Load());
    }

    [Fact]
    public void DeleteTakesARecentEntryOutAndTheCategoryGoesWithTheLast()
    {
        RecentFromPatches.Record(OtherPatch, ["gain 1"]);
        RecentFromPatches.Record(OtherPatch, ["lfo 1", "gain 1"]);
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("ctrl+f");
        ui.Type("oth");
        ui.Expect("Other lfo 1, gain 1");
        ui.Press("delete");
        ui.Expect("Removed.", "Other gain 1");
        Assert.Equal(["gain 1"], Assert.Single(RecentFromPatches.Load()).Modules);
        ui.Press("delete");
        ui.Expect("Removed.", "modulators (1)");
        Assert.Empty(RecentFromPatches.Load());
        // Delete on a kind does nothing.
        ui.Press("delete");
        ui.ExpectNoSpeech();
        Assert.Empty(link.Sent);
    }

    [Fact]
    public void ASerumPresetIsImportedByOpenPatch()
    {
        const string preset = @"C:\Presets\Wobble.fxp";
        PatchView.TestOpenPath = preset;
        try
        {
            var (ui, link) = Start();
            using var _ui = ui;
            ui.Press("ctrl+o");
            ui.Wait(50);
            Assert.Equal(new ImportSerum(preset), Assert.Single(link.Sent));
        }
        finally
        {
            PatchView.TestOpenPath = null;
        }
    }

    /// <summary>A folder of Serum presets, with a patch and a text file
    /// that are not stepped to, and the first preset imported from it.</summary>
    /// <summary>Open patch's dialog previews the file under the cursor
    /// once the preview is turned up from off, each file in place of the
    /// last, and stops as the dialog goes (Rory, 1 December 2026).</summary>
    [Fact]
    public void TheOpenDialogPreviewsTheFileUnderTheCursor()
    {
        using var sandbox = new IndexSandbox();
        var bass = sandbox.File("Bass.calmsynth", "");
        var lead = sandbox.File("Lead.fxp", "");
        sandbox.File("notes.txt", "");
        Poll.Until(() => sandbox.Index.Lookup(lead) == Lightspeed.Core.PathState.File, "the index to see the files");
        var link = new FakeLink();
        using var ui = new ShellTestUi(CalmSynthProgram.Create(() => link, sandbox.Index));
        ui.Spawn(CalmSynthProgram.ProgramName);
        var settings = ui.Shell.Settings.Get("calmsynth", CalmSynthJsonContext.Default.CalmSynthSettings);
        settings.PatchFolder = sandbox.Root;
        settings.Browsed = null;
        link.Heard.Enqueue(new LinkEvent.Arrived(1,
            new Hello(Framing.Version, "CalmSynth", "0.1.0", "a", "Bass", [new Kind("lfo", "LFO", ["modulators"], "An LFO.")])));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(0, ThePatch())));
        ui.Wait(50);
        ui.Press("tab");
        ui.Press("ctrl+o");
        // Off at first: on a patch, and nothing is asked.
        Assert.Empty(link.Sent);
        ui.Press("ctrl+up");
        ui.Expect("Preview -24 dB");
        Assert.Equal(new Preview(bass, 1, 48, 0.0631f), link.Sent[^1]);
        ui.Press("ctrl+up");
        ui.Expect("Preview -12 dB");
        Assert.Equal(new SetPreviewGain(0.2512f), link.Sent[^1]);
        ui.Press("down");
        Assert.Equal(new Preview(lead, 1, 48, 0.2512f), link.Sent[^1]);
        ui.Press("ctrl+right");
        ui.Expect("Octave 4");
        Assert.Equal(new Preview(lead, 1, 60, 0.2512f), link.Sent[^1]);
        // A file that does not open is not played, and what was sounding stops.
        ui.Press("down");
        Assert.Equal(new StopPreview(), link.Sent[^1]);
        ui.Press("up");
        var sent = link.Sent.Count;
        ui.Press("enter");
        ui.Wait(50);
        Assert.Equal(new StopPreview(), link.Sent[sent]);
        Assert.Equal(new ImportSerum(lead), link.Sent[^1]);
        Assert.Equal(2, settings.PreviewLevel);
        Assert.Equal(4, settings.PreviewOctave);
    }

    /// <summary>The dialog's Find, Ctrl+F, previews the file under its
    /// cursor with the same keys, and the pane's again once it has closed
    /// (Rory, 3 December 2026).</summary>
    [Fact]
    public void TheOpenDialogsFindPreviewsTheFileUnderItsCursor()
    {
        using var sandbox = new IndexSandbox();
        var bass = sandbox.File("Bass.calmsynth", "");
        var lead = sandbox.File("Lead.fxp", "");
        Poll.Until(() => sandbox.Index.Lookup(lead) == Lightspeed.Core.PathState.File, "the index to see the files");
        var link = new FakeLink();
        using var ui = new ShellTestUi(CalmSynthProgram.Create(() => link, sandbox.Index));
        ui.Spawn(CalmSynthProgram.ProgramName);
        var settings = ui.Shell.Settings.Get("calmsynth", CalmSynthJsonContext.Default.CalmSynthSettings);
        settings.PatchFolder = sandbox.Root;
        settings.Browsed = null;
        settings.PreviewLevel = 1;
        link.Heard.Enqueue(new LinkEvent.Arrived(1,
            new Hello(Framing.Version, "CalmSynth", "0.1.0", "a", "Bass", [new Kind("lfo", "LFO", ["modulators"], "An LFO.")])));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(0, ThePatch())));
        ui.Wait(50);
        ui.Press("tab");
        ui.Press("ctrl+o");
        Assert.Equal(new Preview(bass, 1, 48, 0.0631f), link.Sent[^1]);
        // Find open and nothing under its cursor: what was sounding stops.
        ui.Press("ctrl+f");
        Assert.Equal(new StopPreview(), link.Sent[^1]);
        ui.Type("Lead");
        ui.UntilHeard(heard => heard.Contains("complete"), "the find result");
        Assert.Equal(new Preview(lead, 1, 48, 0.0631f), link.Sent[^1]);
        ui.Press("ctrl+up");
        ui.Expect("Preview -12 dB");
        Assert.Equal(new SetPreviewGain(0.2512f), link.Sent[^1]);
        ui.Press("ctrl+right");
        ui.Expect("Octave 4");
        Assert.Equal(new Preview(lead, 1, 60, 0.2512f), link.Sent[^1]);
        // Picked, the pane's cursor is on it, and it is not begun again.
        var sent = link.Sent.Count;
        ui.Press("enter");
        ui.Wait(50);
        Assert.Equal(sent, link.Sent.Count);
    }

    private static (ShellTestUi, FakeLink, string) Imported(params string[] presets)
    {
        var folder = Path.Combine(Path.GetTempPath(), $"calmsynth-step-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        foreach (var name in presets.Append("Other.calmsynth").Append("notes.txt"))
            File.WriteAllText(Path.Combine(folder, name), "");
        PatchView.TestOpenPath = Path.Combine(folder, presets[0]);
        try
        {
            var (ui, link) = Start();
            ui.Press("ctrl+o");
            ui.Wait(50);
            link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, null)));
            link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, ThePatch())));
            ui.Wait(50);
            ui.Drain();
            link.Sent.Clear();
            return (ui, link, folder);
        }
        finally
        {
            PatchView.TestOpenPath = null;
        }
    }

    [Fact]
    public void ControlBracketsStepThroughTheFolderInReadingOrderAndRoundTheEnds()
    {
        var (ui, link, folder) = Imported("A.fxp", "B 10.fxp", "b 2.fxp");
        using var _ui = ui;
        ulong id = 1;
        void Step(string key, string name)
        {
            ui.Press(key);
            ui.Expect(name);
            ui.Wait(50);
            Assert.Equal(new ImportSerum(Path.Combine(folder, name + ".fxp")), Assert.Single(link.Sent));
            link.Sent.Clear();
            id++;
            link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(id, id, null, null)));
            link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(id, ThePatch())));
            ui.Wait(50);
            // Named as the key was pressed, the tree is not read again.
            ui.ExpectNoSpeech();
        }
        Step("ctrl+rightbracket", "b 2");
        Step("ctrl+rightbracket", "B 10");
        Step("ctrl+rightbracket", "A");
        Step("ctrl+leftbracket", "B 10");
    }

    [Fact]
    public void StepsTakenWhileOneLoadsLoadOnlyTheNewest()
    {
        var (ui, link, folder) = Imported("A.fxp", "B.fxp", "C.fxp");
        using var _ui = ui;
        // Each name cuts the one before it short.
        ui.Press("ctrl+rightbracket");
        ui.Expect("B");
        ui.Press("ctrl+rightbracket");
        ui.Expect("C");
        ui.Press("ctrl+rightbracket");
        ui.Expect("A");
        ui.Wait(50);
        Assert.Equal(new ImportSerum(Path.Combine(folder, "B.fxp")), Assert.Single(link.Sent));
        link.Sent.Clear();
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(2, 2, null, null, Said: ["B's report."])));
        ui.Wait(50);
        Assert.Equal(new ImportSerum(Path.Combine(folder, "A.fxp")), Assert.Single(link.Sent));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(2, ThePatch())));
        ui.Wait(50);
        ui.ExpectNoSpeech();
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(3, 3, null, null, Said: ["A's report."])));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(3, ThePatch())));
        ui.Wait(50);
        ui.Expect("A's report.");
    }

    [Fact]
    public void AStepAsksFirstOverUnsavedChanges()
    {
        var (ui, link, folder) = Imported("A.fxp", "B.fxp");
        using var _ui = ui;
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(2, ThePatch(), Unsaved: true)));
        ui.Wait(50);
        ui.Drain();
        ui.Press("ctrl+rightbracket");
        ui.Expect("Load B? Unsaved changes are lost. Yes button alt y");
        ui.Press("escape");
        ui.Drain();
        Assert.Empty(link.Sent);
        ui.Press("ctrl+rightbracket");
        ui.Drain();
        ui.Press("enter");
        ui.Wait(50);
        Assert.Equal(new ImportSerum(Path.Combine(folder, "B.fxp")), Assert.Single(link.Sent));
    }

    [Fact]
    public void AStepWithNothingToStepToIsRefused()
    {
        var (fresh, _) = Start();
        using (fresh)
        {
            fresh.Press("ctrl+rightbracket");
            fresh.Expect("No folder to browse.");
        }
        var (ui, link, _) = Imported("Alone.fxp");
        using var _ui = ui;
        ui.Press("ctrl+leftbracket");
        ui.Expect("Only one preset in the folder.");
        Assert.Empty(link.Sent);
    }

    /// <summary>A bank dump of 32 voices with these names, the rest
    /// "VOICE n".</summary>
    internal static byte[] Bank(params string[] names)
    {
        var data = new byte[4096];
        for (var k = 0; k < 32; k++)
        {
            var name = (k < names.Length ? names[k] : $"VOICE {k + 1}").PadRight(10);
            System.Text.Encoding.ASCII.GetBytes(name, 0, 10, data, k * 128 + 118);
        }
        var sum = data.Aggregate(0, (total, b) => total + b);
        return [0xF0, 0x43, 0x00, 0x09, 0x20, 0x00, .. data, (byte)(-sum & 0x7F), 0xF7];
    }

    /// <summary>A single voice dump of a voice with this name.</summary>
    internal static byte[] Single(string name)
    {
        var data = new byte[155];
        System.Text.Encoding.ASCII.GetBytes(name.PadRight(10), 0, 10, data, 145);
        return [0xF0, 0x43, 0x00, 0x00, 0x01, 0x1B, .. data, 0, 0xF7];
    }

    [Fact]
    public void Dx7SysexIsReadForItsVoicesNames()
    {
        Assert.Equal(["E.PIANO 1", "VOICE 2"], Dx7Sysex.Names(Bank("E.PIANO  1")).Take(2));
        Assert.Equal(32, Dx7Sysex.Names(Bank()).Count);
        // Messages in order, single voices among banks, and something else left out.
        byte[] other = [0xF0, 0x7E, 0x00, 0x06, 0x01, 0xF7];
        Assert.Equal(33, Dx7Sysex.Names([.. Single("SOLO"), .. other, .. Bank()]).Count);
        Assert.Equal("SOLO", Dx7Sysex.Names([.. Single("SOLO"), .. Bank()])[0]);
        // With no sysex: a bank's data, or a voice's.
        Assert.Equal("VOICE 1", Dx7Sysex.Names(Bank()[6..4102])[0]);
        Assert.Equal("SOLO", Dx7Sysex.Names(Single("SOLO")[6..161])[0]);
        Assert.Empty(Dx7Sysex.Names([1, 2, 3]));
    }

    /// <summary>A folder of DX7 sysex, "A.syx" a bank and "B.syx" one voice,
    /// with a patch and a text file that are not stepped to, and A
    /// imported from it.</summary>
    private static (ShellTestUi, FakeLink, string) ImportedDx7()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"calmsynth-dx7-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "A.syx"), Bank("BRASS   1", "STRINGS 1"));
        File.WriteAllBytes(Path.Combine(folder, "B.syx"), Single("SOLO"));
        File.WriteAllText(Path.Combine(folder, "Other.calmsynth"), "");
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "");
        PatchView.TestOpenPath = Path.Combine(folder, "A.syx");
        try
        {
            var (ui, link) = Start();
            ui.Press("ctrl+o");
            ui.Expect("BRASS 1");
            ui.Wait(50);
            Assert.Equal(new ImportDx7(Path.Combine(folder, "A.syx"), 1), Assert.Single(link.Sent));
            link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, null, Said: ["Algorithm 22."])));
            link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, ThePatch())));
            ui.Wait(50);
            ui.Drain();
            link.Sent.Clear();
            return (ui, link, folder);
        }
        finally
        {
            PatchView.TestOpenPath = null;
        }
    }

    [Fact]
    public void ControlBracketsStepThroughABanksVoicesAndOnToTheNextFile()
    {
        var (ui, link, folder) = ImportedDx7();
        using var _ui = ui;
        ulong id = 1;
        void Step(string key, string said, string file, uint voice)
        {
            ui.Press(key);
            ui.Expect(said);
            ui.Wait(50);
            Assert.Equal(new ImportDx7(Path.Combine(folder, file), voice), Assert.Single(link.Sent));
            link.Sent.Clear();
            id++;
            link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(id, id, null, null)));
            link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(id, ThePatch())));
            ui.Wait(50);
            ui.ExpectNoSpeech();
        }
        Step("ctrl+rightbracket", "STRINGS 1", "A.syx", 2);
        Step("ctrl+leftbracket", "BRASS 1", "A.syx", 1);
        // Back from the first voice, round to the last file's last voice.
        Step("ctrl+leftbracket", "B, SOLO", "B.syx", 1);
        // On from a single voice, to the next file's first.
        Step("ctrl+rightbracket", "A, BRASS 1", "A.syx", 1);
        Step("ctrl+leftbracket", "B, SOLO", "B.syx", 1);
        Step("ctrl+leftbracket", "A, VOICE 32", "A.syx", 32);
    }

    [Fact]
    public void ADx7FileWithNoVoiceGoesToThePluginWithNothingSaid()
    {
        var path = Path.Combine(Path.GetTempPath(), $"calmsynth-junk-{Environment.ProcessId}-{Guid.NewGuid():N}.syx");
        File.WriteAllBytes(path, [1, 2, 3]);
        PatchView.TestOpenPath = path;
        try
        {
            var (ui, link) = Start();
            using var _ui = ui;
            ui.Press("ctrl+o");
            ui.Wait(50);
            ui.ExpectNoSpeech();
            Assert.Equal(new ImportDx7(path, 1), Assert.Single(link.Sent));
        }
        finally
        {
            PatchView.TestOpenPath = null;
        }
    }

    [Fact]
    public void ReadingOrderTakesNumbersWholeAndIgnoresCase()
    {
        string[] names = ["bass 10", "Bass 2", "bass 02b", "Arp", "bass", "Bass 1"];
        Assert.Equal(["Arp", "bass", "Bass 1", "Bass 2", "bass 02b", "bass 10"],
            names.Order(Comparer<string>.Create(PatchView.InReadingOrder)));
    }

    [Fact]
    public void ControlNInitializesASavedPatchAtOnceAndAsksFirstOfAnUnsavedOne()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("ctrl+n");
        ui.Wait(50);
        Assert.Equal(new Initialize(), Assert.Single(link.Sent));
        link.Sent.Clear();
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, ThePatch())));
        ui.Wait(50);
        ui.Drain();

        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(2, ThePatch(), Unsaved: true)));
        ui.Wait(50);
        ui.Drain();
        ui.Press("ctrl+n");
        ui.Expect("Initialize? Unsaved changes are lost. Yes button alt y");
        ui.Press("escape");
        ui.Drain();
        Assert.Empty(link.Sent);
        ui.Press("ctrl+n");
        ui.Drain();
        ui.Press("enter");
        ui.Wait(50);
        Assert.Equal(new Initialize(), Assert.Single(link.Sent));
    }

    [Fact]
    public void TheInitPatchIsSetAndResetFromThePaletteAndEachSaid()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("ctrl+shift+p");
        ui.Type("set as init");
        ui.Press("enter");
        ui.Wait(50);
        Assert.Equal(new SetInitPatch(), Assert.Single(link.Sent));
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 0, null, null)));
        ui.Wait(50);
        ui.Expect("Set as init patch.");
        ui.Press("ctrl+shift+p");
        ui.Type("reset init");
        ui.Press("enter");
        ui.Wait(50);
        Assert.Equal(new ResetInitPatch(), link.Sent[^1]);
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(2, 0, null, null)));
        ui.Wait(50);
        ui.Expect("Init patch reset to the default wavetable sine.");
    }

    [Fact]
    public void EveryRecentEntryIsKeptUntilTheyAreClearedFromThePalette()
    {
        for (var n = 0; n < 40; n++)
            RecentFromPatches.Record(OtherPatch, [$"osc {n}"]);
        Assert.Equal(40, RecentFromPatches.Load().Count);
        var (ui, _) = Start();
        using var _ui = ui;
        ui.Press("ctrl+shift+p");
        ui.Type("clear from");
        ui.Press("enter");
        ui.Drain();
        // No is the answer to anything but Yes.
        ui.Press("escape");
        Assert.Equal(40, RecentFromPatches.Load().Count);
        ui.Press("ctrl+shift+p");
        ui.Type("clear from");
        ui.Press("enter");
        ui.Press("enter");
        ui.Expect("Cleared.", "Bass tree view osc 1 (6)");
        Assert.Empty(RecentFromPatches.Load());
        ui.Press("ctrl+shift+p");
        ui.Type("clear from");
        ui.Press("enter");
        ui.Expect("From patches is empty.", "Bass tree view osc 1 (6)");
    }

    [Fact]
    public void FromAPatchNothingCheckedTakesTheModuleUnderTheCursorAndReplaces()
    {
        PatchView.TestPatchPath = OtherPatch;
        try
        {
            var (ui, link) = Start();
            using var _ui = ui;
            // On osc 1: replace it with the other patch's gain 1 alone.
            ui.Press("ctrl+r");
            ui.Press("tab");
            ui.Press("tab");
            ui.Press("enter");
            ui.Wait(50);
            link.Heard.Enqueue(new LinkEvent.Replied(1, ReadOther(1)));
            ui.Wait(50);
            ui.Press("down");
            ui.Press("down");
            ui.Press("enter");
            ui.Wait(50);
            Assert.Equal(new ReplaceFrom(OtherPatch, ["gain 1"], 1), link.Sent[^1]);
        }
        finally
        {
            PatchView.TestPatchPath = null;
        }
    }

    [Fact]
    public void FromAPatchBeforeAParameterEachModulationIsAskedAboutInTurn()
    {
        PatchView.TestPatchPath = OtherPatch;
        try
        {
            var (ui, link) = Start();
            using var _ui = ui;
            // On gain 1's gain.
            ui.Press("down");
            ui.Press("right");
            ui.Press("down");
            ui.Press("down");
            ui.Expect("gain 0.5");
            ui.Press("ctrl+b");
            ui.Press("tab");
            ui.Press("tab");
            ui.Press("enter");
            ui.Wait(50);
            link.Heard.Enqueue(new LinkEvent.Replied(1, ReadOther(1)));
            ui.Wait(50);
            ui.Press("space");
            ui.Press("down");
            ui.Press("space");
            ui.Press("enter");
            ui.Wait(50);
            Assert.Equal(new InsertFrom(OtherPatch, ["osc 1", "lfo 1"], new Before(4, 1)), link.Sent[^1]);
            // Two oscillators, each through a modulation of its own to the gain.
            var patch = ThePatch(Osc(8, "osc 2"), Osc(9, "lfo 2"));
            Module Mod(uint id, string name) => new(id, name, "modulation", "", false, true, Voicing.Follow, false,
                [Sound("signal"), Parameter("minimum", 0), Parameter("maximum", 1)], [Out("out", audio: false)], []);
            var made = patch with
            {
                Modules = [.. patch.Modules, Mod(20, "mod 2"), Mod(21, "mod 3")],
                Connections = [.. patch.Connections,
                    new Connection(30, new End(8, 0), new End(20, 0), false, Combines.Adds),
                    new Connection(31, new End(20, 0), new End(4, 1), false, Combines.Adds),
                    new Connection(32, new End(9, 0), new End(21, 0), false, Combines.Adds),
                    new Connection(33, new End(21, 0), new End(4, 1), false, Combines.Adds)],
            };
            link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(2, 1, null, 8)));
            link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, made)));
            ui.Wait(50);
            ui.Expect("minimum edit selected 0");
            // The second, as the first closes.
            ui.Press("enter");
            ui.Expect("minimum edit selected 0");
            ui.Press("tab");
            ui.Press("ctrl+a");
            ui.Type("3");
            ui.Press("enter");
            Assert.Equal(new SetRest(21, 2, 3), link.Sent[^1]);
        }
        finally
        {
            PatchView.TestPatchPath = null;
        }
    }

    /// <summary>A patch made out of order: two oscillators into a filter into
    /// a gain into the voice sum and the output; an envelope on the filter's
    /// cutoff and another, through a modulation, on the gain; a probe on the
    /// filter; a delay from the gain back into the filter, delayed; and an
    /// LFO connected to nothing.</summary>
    private static Patch OutOfOrder(params Connection[] more)
    {
        Module Plain(uint id, string name, string kind, bool core = false) => new(id, name, kind, "", core, false,
            Voicing.Follow, true, [Sound("audio"), Parameter("amount", 0)], [Out("audio")], []);
        return new(null, 0,
        [
            Plain(0, "output", "output", core: true) with { Outputs = [] },
            Plain(1, "free lfo1", "oscillator"),
            Plain(2, "delay1", "delay"),
            Plain(3, "voice sum", "summed voices", core: true),
            Plain(4, "probe1", "probe") with { Outputs = [] },
            Plain(5, "gain1", "gain"),
            Plain(6, "env1", "envelope"),
            new Module(7, "mod1", "modulation", "", false, true, Voicing.Follow, false,
                [Sound("signal"), Parameter("minimum", 0), Parameter("maximum", 1)], [Out("out", audio: false)], []),
            Plain(8, "filter1", "filter"),
            Plain(9, "env2", "envelope"),
            Plain(10, "VA2", "oscillator"),
            Plain(11, "VA1", "oscillator"),
            Plain(12, "note", "note", core: true) with { Inputs = [] },
        ],
        [
            new Connection(1, new End(3, 0), new End(0, 0), false, Combines.Adds),
            new Connection(2, new End(5, 0), new End(3, 0), false, Combines.Adds),
            new Connection(3, new End(8, 0), new End(5, 0), false, Combines.Adds),
            new Connection(4, new End(6, 0), new End(7, 0), false, Combines.Adds),
            new Connection(5, new End(7, 0), new End(5, 1), false, Combines.Adds),
            new Connection(6, new End(9, 0), new End(8, 1), false, Combines.Adds),
            new Connection(7, new End(11, 0), new End(8, 0), false, Combines.Adds),
            new Connection(8, new End(10, 0), new End(8, 0), false, Combines.Adds),
            new Connection(9, new End(8, 0), new End(4, 0), false, Combines.Adds),
            new Connection(10, new End(5, 0), new End(2, 0), false, Combines.Adds),
            new Connection(11, new End(2, 0), new End(8, 0), true, Combines.Adds),
            .. more,
        ]);
    }

    [Fact]
    public void TheRootsAreInTheOrderOfTheSoundWithAModulesModulatorsAboveIt()
    {
        var link = new FakeLink();
        using var ui = new ShellTestUi(CalmSynthProgram.Create(() => link));
        ui.Spawn(CalmSynthProgram.ProgramName);
        link.Heard.Enqueue(new LinkEvent.Arrived(1, new Hello(Framing.Version, "CalmSynth", "0.1.0", "a", "Bass", [])));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(0, OutOfOrder())));
        ui.Wait(50);
        ui.Press("tab");
        // The note first; then each module after what feeds it, its sound before its
        // modulators, the oscillator made first, VA2, before the other; the probe and the delay, which lead nowhere but back, below what feeds
        // them; and the LFO nothing is connected to at the bottom.
        ui.Expect("Bass tree view note (1)");
        foreach (var root in new[]
                 {
                     "VA2 (4)", "VA1 (4)", "env2 (4)", "filter1 (4)", "probe1 (3)", "env1 (4)", "gain1 (4)",
                     "delay1 (4)", "voice sum (3)", "output (2)", "free lfo1 (4)",
                 })
        {
            ui.Press("down");
            ui.Expect(root);
        }
    }

    /// <summary>The out-of-order patch in a tree, the cursor on the note,
    /// showing only the sound.</summary>
    private static (ShellTestUi, FakeLink) StartSoundOnly(params Connection[] more)
    {
        var link = new FakeLink();
        var ui = new ShellTestUi(CalmSynthProgram.Create(() => link));
        ui.Spawn(CalmSynthProgram.ProgramName);
        link.Heard.Enqueue(new LinkEvent.Arrived(1, new Hello(Framing.Version, "CalmSynth", "0.1.0", "a", "Bass", [])));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(0, OutOfOrder(more))));
        ui.Wait(50);
        ui.Press("tab");
        ui.Press("f8");
        ui.Expect("Sound only.");
        return (ui, link);
    }

    [Fact]
    public void SoundOnlyShowsWhatASoundGoesThroughAndLonelyLast()
    {
        var (ui, _) = StartSoundOnly();
        using var _ui = ui;
        // The oscillators, the filter, and the delay, an effect; not the gain, the envelopes,
        // or the probe; and the LFO nothing is connected to in lonely.
        foreach (var root in new[] { "VA2 (4)", "VA1 (4)", "filter1 (4)", "delay1 (4)", "voice sum (3)", "output (2)", "lonely (1)" })
        {
            ui.Press("down");
            ui.Expect(root);
        }
        ui.Press("right");
        ui.Expect("free lfo1 (4)");
        ui.Press("left");
        ui.Expect("lonely (1)");
        // Everything again, and the cursor where it was but for lonely, which has gone.
        ui.Press("f8");
        ui.Expect("Everything.", "note (1)");
        ui.Press("down");
        ui.Expect("VA2 (4)");
        ui.Press("down");
        ui.Press("down");
        ui.Expect("env2 (4)");
    }

    [Fact]
    public void SoundOnlyHasAModuleInsideTheConnectionThatLeadsToIt()
    {
        var (ui, _) = StartSoundOnly();
        using var _ui = ui;
        ui.Type("fi");
        ui.Expect("filter1 (4)");
        ui.Press("right");
        ui.Expect("audio out (2)");
        ui.Press("right");
        ui.Expect("gain1 audio (1)");
        // Right goes to the module's own line, inside the connection, and Left back out.
        ui.Press("right");
        ui.Expect("gain1 (4)");
        ui.Press("left");
        ui.Expect("gain1 audio (1)");
        ui.Press("left");
        ui.Expect("audio out (2)");
        // Typed letters find the module itself, never the connection to it, however deep:
        // the envelope is inside the gain, inside the filter.
        ui.Type("env1");
        ui.Expect("env1 (4)");
        ui.Press("left");
        ui.Expect("env1, adds 0 to 1 (1)");
        ui.Press("left");
        ui.Expect("amount 0 (1)");
        ui.Press("left");
        ui.Expect("gain1 (4)");
    }

    [Fact]
    public void SoundOnlyPutsAModuleInsideTheConnectionItWasLastComeToBy()
    {
        // The envelope moves the filter and, with this, an oscillator: it is inside the first
        // connection the tree comes to, the oscillator's.
        var (ui, _) = StartSoundOnly(new Connection(12, new End(9, 0), new End(10, 1), false, Combines.Adds));
        using var _ui = ui;
        ui.Type("env2");
        ui.Expect("env2 (4)");
        ui.Press("left");
        ui.Press("left");
        ui.Press("left");
        ui.Expect("VA2 (4)");
        ui.Type("fi");
        ui.Press("right");
        ui.Press("down");
        ui.Press("down");
        ui.Expect("amount 0 (1)");
        ui.Press("right");
        ui.Expect("env2");
        // Come to from the filter, it is inside the filter's connection from then on.
        ui.Press("right");
        ui.Expect("env2 (4)");
        ui.Press("left");
        ui.Expect("env2 (1)");
        ui.Press("left");
        ui.Expect("amount 0 (1)");
        ui.Press("left");
        ui.Expect("filter1 (4)");
    }

    [Fact]
    public void SoundOnlyDeletingAModuleInsideAConnectionStandsOnThePort()
    {
        var (ui, link) = StartSoundOnly();
        using var _ui = ui;
        ui.Type("env2");
        ui.Expect("env2 (4)");
        ui.Press("delete");
        Assert.Equal(new RemoveModule(9), link.Sent[^1]);
        var patch = OutOfOrder();
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, patch with
        {
            Modules = [.. patch.Modules.Where(m => m.Id != 9)],
            Connections = [.. patch.Connections.Where(c => c.Id != 6)],
        })));
        ui.Wait(50);
        ui.Expect("amount 0");
    }

    [Fact]
    public void AModuleConnectedMovesBesideWhatItFeedsAndTheCursorStaysOnIt()
    {
        var link = new FakeLink();
        using var ui = new ShellTestUi(CalmSynthProgram.Create(() => link));
        ui.Spawn(CalmSynthProgram.ProgramName);
        link.Heard.Enqueue(new LinkEvent.Arrived(1, new Hello(Framing.Version, "CalmSynth", "0.1.0", "a", "Bass", [])));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(0, OutOfOrder())));
        ui.Wait(50);
        ui.Press("tab");
        ui.Type("Fr");
        ui.Expect("free lfo1 (4)");
        // Connected to VA2's amount, it is above the row of oscillators VA2 is in, and nothing
        // is said of the move.
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1,
            OutOfOrder(new Connection(12, new End(1, 0), new End(10, 1), false, Combines.Adds)))));
        ui.Wait(50);
        ui.ExpectNoSpeech();
        ui.Press("down");
        ui.Expect("VA2 (4)");
        ui.Press("down");
        ui.Expect("VA1 (4)");
        ui.Press("up");
        ui.Press("up");
        ui.Press("up");
        ui.Expect("note (1)");
    }

    /// <summary>Modules of one shape, a sound in, an amount, and a sound out;
    /// the output core, and the note core with nothing in.</summary>
    private static Module Shaped(uint id, string name, string kind = "gain") => new(id, name, kind, "", kind is "output" or "note",
        false, Voicing.Follow, true, kind == "note" ? [] : [Sound("audio"), Parameter("amount", 0)],
        kind == "output" ? [] : [Out("audio")], []);

    /// <summary>The roots of modules connected so, each (from, to, port):
    /// port 0 the sound, 1 the amount.</summary>
    private static string Rows(Module[] modules, params (uint From, uint To, uint Port)[] connections)
    {
        var links = connections.Select((c, i) =>
            new PatchLink((uint)i, new End(c.From, 0), new End(c.To, c.Port), Combines.Adds, false, null, 0, 0)).ToList();
        return string.Join(", ", PatchView.Ordered(modules, links, new Dictionary<uint, PatchLink>()).Select(m => m.Name));
    }

    [Fact]
    public void TheFirstMadeOscillatorsChainIsFirstWhicheverWasConnectedFirst()
    {
        Module[] modules =
        [
            Shaped(1, "osc a", "oscillator"), Shaped(2, "osc b", "oscillator"), Shaped(3, "gain a"), Shaped(4, "gain b"),
            Shaped(5, "filter", "filter"), Shaped(6, "output", "output"),
        ];
        // Osc b's gain into the filter before osc a's, and osc b past the filter to the output
        // before the filter is.
        Assert.Equal("osc a, osc b, gain a, gain b, filter, output",
            Rows(modules, (4, 5, 0), (3, 5, 0), (5, 6, 0), (2, 4, 0), (1, 3, 0)));
        Assert.Equal("osc a, osc b, gain a, filter, output",
            Rows([.. modules.Where(m => m.Id != 4)], (2, 6, 0), (5, 6, 0), (3, 5, 0), (1, 3, 0)));
    }

    [Fact]
    public void TheRootsAreInRowsTheOscillatorsBesideOneAnotherThenTheirVolumesThenTheirPans()
    {
        // Two strips into a mixer, each oscillator with an LFO on it, and a macro on B's volume.
        var modules = new[]
        {
            Shaped(0, "output", "output"), Shaped(1, "mixer"), Shaped(2, "pan A"), Shaped(3, "pan B"),
            Shaped(4, "volume A"), Shaped(5, "volume B"), Shaped(6, "osc A", "oscillator"),
            Shaped(7, "osc B", "oscillator"), Shaped(8, "lfo 1", "LFO"), Shaped(9, "lfo 2", "LFO"),
            Shaped(10, "macro 1", "macro"), Shaped(11, "note", "note"),
        };
        Assert.Equal(
            "note, macro 1, lfo 1, lfo 2, osc A, osc B, volume A, volume B, pan A, pan B, mixer, output",
            Rows(modules, (1, 0, 0), (2, 1, 0), (3, 1, 0), (4, 2, 0), (5, 3, 0), (6, 4, 0), (7, 5, 0),
                (8, 6, 1), (9, 7, 1), (10, 5, 1)));
    }

    /// <summary>The CS-80 CL's shape, which would not load (Rory, 6 November
    /// 2026: "The given key '5' was not present"): a flow sending its voices
    /// into the voice sum and taking the sum back for its effects is, as the
    /// tree shows it, a loop of undelayed connections, flow to voice sum to
    /// flow. The walk leaves out the end that closes it.</summary>
    [Fact]
    public void AFlowLoopingThroughTheVoiceSumIsOrdered()
    {
        var modules = new[]
        {
            Shaped(0, "output", "output"), Shaped(1, "note", "note"), Shaped(2, "voice sum", "summed voices"),
            Shaped(3, "CS-80", "flow"),
        };
        Assert.Equal("note, voice sum, CS-80, output", Rows(modules, (3, 2, 0), (2, 3, 0), (1, 3, 1), (3, 0, 0)));
    }

    [Fact]
    public void OperatorsSoundingIntoOthersAreARowAboveThemAsANetlist()
    {
        // Two stacks of two, the DX7's algorithm 5 in small: 2 into 1, 4 into 3.
        var modules = new[]
        {
            Shaped(0, "output", "output"), Shaped(1, "op 1", "oscillator"), Shaped(2, "op 2", "oscillator"),
            Shaped(3, "op 3", "oscillator"), Shaped(4, "op 4", "oscillator"),
        };
        Assert.Equal("op 2, op 4, op 1, op 3, output", Rows(modules, (1, 0, 0), (3, 0, 0), (2, 1, 0), (4, 3, 0)));
    }

    [Fact]
    public void AModulatorFedFromTheSoundIsBelowWhatFeedsItAndWhatItMovesBelowIt()
    {
        // A follower hears osc A and moves osc B, which cannot then be beside osc A.
        var modules = new[]
        {
            Shaped(0, "output", "output"), Shaped(1, "osc A", "oscillator"), Shaped(2, "osc B", "oscillator"),
            Shaped(3, "follower", "follower"),
        };
        Assert.Equal("osc A, follower, osc B, output", Rows(modules, (1, 0, 0), (2, 0, 0), (1, 3, 0), (3, 2, 1)));
    }

    [Fact]
    public void AModuleLeadingNowhereIsBelowTheRowOfWhatFeedsItAndBreaksNoRow()
    {
        var modules = new[]
        {
            Shaped(0, "output", "output"), Shaped(1, "osc A", "oscillator"), Shaped(2, "osc B", "oscillator"),
            Shaped(3, "probe", "probe") with { Outputs = [] },
        };
        Assert.Equal("osc A, osc B, probe, output", Rows(modules, (1, 0, 0), (2, 0, 0), (1, 3, 0)));
    }

    [Fact]
    public void InAnyPatchEveryConnectionGoesDownwardAndTheSourcesAreOneRun()
    {
        for (var seed = 0; seed < 500; seed++)
        {
            var random = new Random(seed);
            var count = random.Next(2, 24);
            var modules = Enumerable.Range(0, count)
                .Select(i => Shaped((uint)i, $"m{i}", i == 0 ? "output" : "gain")).ToArray();
            // Made in a random order of making, each feeding only what was made after it, so
            // that there is no cycle; the output last of all.
            var made = Enumerable.Range(1, count - 1).OrderBy(_ => random.Next()).Append(0).ToArray();
            var connections = new List<(uint, uint, uint)>();
            for (var a = 0; a < made.Length; a++)
                for (var b = a + 1; b < made.Length; b++)
                    if (random.NextDouble() < 2.5 / count)
                        connections.Add(((uint)made[a], (uint)made[b], made[b] == 0 ? 0u : (uint)random.Next(2)));
            var order = Rows(modules, [.. connections]).Split(", ").ToList();
            int At(uint module) => order.IndexOf($"m{module}");
            foreach (var (from, to, _) in connections)
                Assert.True(At(from) < At(to), $"seed {seed}: m{from} to m{to} goes up in {string.Join(", ", order)}");

            // The sources: fed by nothing, sounding into something heard. Between the first and
            // the last of them, only modules into which nothing sounds and which sound into
            // something themselves: no modulator, and nothing a sound goes through.
            var heard = new HashSet<uint> { 0 };
            for (var grew = true; grew;)
            {
                grew = false;
                foreach (var (from, to, _) in connections)
                    if (heard.Contains(to) && heard.Add(from))
                        grew = true;
            }
            bool Sounds(uint m, bool intoHeard) =>
                connections.Any(c => c.Item1 == m && c.Item3 == 0 && (!intoHeard || heard.Contains(c.Item2)));
            bool SoundedInto(uint m) => connections.Any(c => c.Item2 == m && c.Item3 == 0);
            var sources = heard.Where(m => m != 0 && !connections.Any(c => c.Item2 == m) && Sounds(m, intoHeard: true))
                .Select(At).Order().ToList();
            if (sources.Count < 2)
                continue;
            for (var at = sources[0]; at <= sources[^1]; at++)
            {
                var m = uint.Parse(order[at][1..], System.Globalization.CultureInfo.InvariantCulture);
                Assert.True(Sounds(m, intoHeard: false) && !SoundedInto(m),
                    $"seed {seed}: {order[at]} breaks the sources in {string.Join(", ", order)}");
            }
        }
    }

    /// <summary>An MSEG of so many points, each a category of its start,
    /// its length, and its curve; the first point's curve a formula.</summary>
    private static Module Mseg(int points = 2) => new(7, "MSEG1", "MSEG", "", false, false, Voicing.Global, false,
        [
            Parameter("speed", 1, "times"),
            .. Enumerable.Range(1, points).SelectMany(n => new[]
            {
                Parameter($"point {n} start", n, nudge: 0.1f) with { Category = $"point {n}" },
                Parameter($"point {n} length", 0.5f, "seconds", 0.01f) with { Category = $"point {n}" },
                Parameter($"point {n} halfway", 0.5f, used: false) with { Category = $"point {n}" },
            }),
        ],
        [Out("audio")],
        [
            new Setting("points", new WholeValue(points, 2, 1024)),
            .. Enumerable.Range(1, points).Select(n =>
                new Setting($"point {n} curve", new ChoiceValue(n == 1 ? 1u : 0u, ["linear", "formula"])) with { Category = $"point {n}" }),
            new Setting("point 1 formula", new FormulaValue("t^2")) with { Category = "point 1" },
        ]);

    /// <summary>The controller with the usual patch and an MSEG, the cursor on
    /// the MSEG's first point.</summary>
    private static (ShellTestUi, FakeLink) OnTheFirstPoint(int points = 2)
    {
        var (ui, link) = Start(Mseg(points));
        ui.Type("M");
        ui.Expect($"MSEG1 ({5 + points})");
        // Its output, its speed, its voicing, and how many points it has; then the points.
        ui.Press("right");
        // The last line is its meta in.
        ui.Press("end");
        ui.Press("up");
        for (var above = 1; above < points; above++)
            ui.Press("up");
        ui.Expect("point 1 (4)");
        return (ui, link);
    }

    [Fact]
    public void AFormulaIsTypedInABoxAndOneRefusedIsSaidInThePluginsWords()
    {
        var (ui, link) = OnTheFirstPoint();
        using var _ui = ui;
        ui.Press("right");
        ui.Expect("start 1");
        ui.Press("end");
        ui.Expect("formula t^2");
        ui.Press("enter");
        ui.Expect("edit selected t^2");
        ui.Press("ctrl+a");
        ui.Type("t +");
        ui.Press("enter");
        Assert.Equal(new SetSetting(7, "point 1 formula", new FormulaChange("t +")), Assert.Single(link.Sent));
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 0, "the formula ends where a value is wanted", null)));
        ui.Wait(50);
        ui.Expect("the formula ends where a value is wanted", "Bass tree view formula t^2");
    }

    [Fact]
    public void ACurvesFormulaHasSnippetsBesideItsBox()
    {
        var (ui, link) = OnTheFirstPoint();
        using var _ui = ui;
        ui.Press("right");
        ui.Press("end");
        ui.Expect("formula t^2");
        ui.Press("enter");
        ui.Expect("edit selected t^2");
        ui.Press("tab");
        ui.Expect("Snippets list straight alt s");
        ui.Type("b");
        ui.Expect("bounce");
        // Enter puts it in the box, and Enter there sends it.
        ui.Press("enter");
        ui.Expect("edit selected 1 - (1 - t) ^ 2 * abs(cos(tau * 2.5 * t))");
        ui.Press("enter");
        Assert.Equal(
            new SetSetting(7, "point 1 formula", new FormulaChange("1 - (1 - t) ^ 2 * abs(cos(tau * 2.5 * t))")),
            Assert.Single(link.Sent));
    }

    /// <summary>A function module: its formula says it is a function of x.</summary>
    private static Module FunctionModule() => new(7, "fn1", "formula", "", false, false, Voicing.Follow, false,
        [Parameter("x", 0, "")],
        [Out("out")],
        [new Setting("formula", new FormulaValue("x", FormulaAbout.Function))]);

    [Fact]
    public void AFunctionsFormulaHasSnippetsOfXBesideItsBox()
    {
        var (ui, link) = Start(FunctionModule());
        using var _ui = ui;
        ui.Type("F");
        ui.Expect("fn1 (5)");
        ui.Press("right");
        ui.Press("end");
        ui.Press("up");
        ui.Expect("formula x");
        ui.Press("enter");
        ui.Expect("edit selected x");
        ui.Press("tab");
        ui.Expect("Snippets list Shapes as it is alt s");
        ui.Type("t");
        ui.Expect("turned over");
        ui.Press("enter");
        ui.Expect("edit selected 1 - x");
        ui.Press("enter");
        Assert.Equal(new SetSetting(7, "formula", new FormulaChange("1 - x")), Assert.Single(link.Sent));
    }

    /// <summary>A code module: x in, y out, y = x.</summary>
    private static Module CodeModule(string text = "y = x", string? problem = null, IReadOnlyList<string>? conversions = null) =>
        new(7, "code1", "DSP code", "", false, false, Voicing.Follow, false,
            [Parameter("x", 0, "")],
            [Out("y")],
            [new Setting("code", new CodeValue(text, problem, conversions))]);

    [Fact]
    public void TheInspectorKeepsWhatIsWatchedAndResetsTheVariableSelected()
    {
        var module = new Module(7, "code1", "DSP code", "", false, false, Voicing.Follow, false,
            [Parameter("x", 0, ""), Parameter("inspector reset", 0, used: false)],
            [Out("y")],
            [
                new Setting("code", new CodeValue("y = x")),
                new Setting("variable 1 name", new TextValue("x")) with { Category = "variable 1" },
                new Setting("variable 1 watch", new SwitchValue(false)) with { Category = "variable 1" },
                new Setting("variable 2 name", new TextValue("y")) with { Category = "variable 2" },
                new Setting("variable 2 unit", new ChoiceValue(1, ["none", "hz"])) with { Category = "variable 2" },
                new Setting("variable 2 watch", new SwitchValue(true)) with { Category = "variable 2" },
            ]);
        var (ui, link) = Start(module);
        using var _ui = ui;
        link.Heard.Enqueue(new LinkEvent.Read(1, new Reading(7, null, 0, "watch 2 value", [440], [440])));
        link.Heard.Enqueue(new LinkEvent.Read(1, new Reading(7, null, 0, "watch 2 range", [-1, 880], [-1, 660])));
        link.Heard.Enqueue(new LinkEvent.Read(1, new Reading(7, null, 0, "watch 2 time", [1, 48000], [1, 48000])));
        ui.Wait(50);
        // Kept, not said.
        Assert.DoesNotContain("440", string.Join(" ", ui.Spoken()));
        ui.Type("C");
        ui.Press("alt+e");
        Assert.Contains("Watched list y, 440 hertz, A 4", string.Join(" ", ui.Spoken()));
        ui.Press("tab");
        Assert.Contains("value 440 hertz, A 4", string.Join(" ", ui.Spoken()));
        ui.Press("down");
        Assert.Contains("left lowest -1 hertz, highest 880 hertz, A 5; right lowest -1 hertz, highest 660 hertz, E 5 plus 2 cents", string.Join(" ", ui.Spoken()));
        ui.Press("tab");
        ui.Press("enter");
        Assert.Contains(new SetRest(7, 1, 64 + 2), link.Sent);
        Assert.Contains("Reset y.", string.Join(" ", ui.Spoken()));
    }

    [Fact]
    public void TheCodeEditorSaysWhatCompilingConverted()
    {
        var (ui, _) = Start(CodeModule("y = x * level", conversions: ["line 1: level, in db, taken as its gain"]));
        using var _ui = ui;
        ui.Type("C");
        ui.Press("right");
        ui.Press("end");
        ui.Press("up");
        ui.Press("enter");
        ui.Expect("Code edit multi line y = x * level Converted: line 1: level, in db, taken as its gain.");
    }

    [Fact]
    public void CodeRefusedLeavesThePlayerInTheBoxAndCodeTakenClosesIt()
    {
        var (ui, link) = Start(CodeModule());
        using var _ui = ui;
        ui.Type("C");
        ui.Expect("code1 (5)");
        ui.Press("right");
        ui.Press("end");
        ui.Press("up");
        ui.Expect("code y = x");
        ui.Press("enter");
        ui.Expect("Code edit multi line y = x");
        ui.Press("ctrl+end");
        ui.Press("enter");
        ui.Type("z = y");
        ui.Press("tab");
        ui.Press("enter");
        Assert.Equal(new SetSetting(7, "code", new CodeChange("y = x\nz = y")), Assert.Single(link.Sent));
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 0, "line 2: there is no y", null)));
        ui.Wait(50);
        // Why it was refused is said, and the player is still in the box, as it was typed.
        ui.Expect("line 2: there is no y", "Code edit multi line z = y");
        ui.Press("ctrl+end");
        ui.Expect("Bottom, z = y");
        // Put right and taken, the box closes.
        ui.Press("shift+home");
        ui.Type("w = y");
        ui.Press("tab");
        ui.Press("enter");
        Assert.Equal(new SetSetting(7, "code", new CodeChange("y = x\nw = y")), link.Sent[^1]);
        Assert.Equal(2, link.Sent.Count);
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(2, 0, null, null)));
        ui.Wait(50);
        Assert.False(ui.Shell.Active!.App.HasOpenDialog);
    }

    [Fact]
    public void ACcmFilePastedOnACodeModuleIsLoadedAndItsFolderIsNotTheLibrary()
    {
        var folder = Path.Combine(Path.GetTempPath(), "calmsynth-ccm-paste");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "saw.ccm");
        File.WriteAllText(file, "#! calmsynth code 1\n#! input x\n#! output y\ny = x\n");
        var clipboard = Lightspeed.Files.FileClipboard.Shared;
        try
        {
            clipboard.Clear();
            var (ui, link) = Start(CodeModule());
            using var _ui = ui;
            ui.Type("C");
            clipboard.SetCopy([file]);
            ui.Press("ctrl+v");
            ui.Wait(50);
            // The file alone: the plugin reads its #! use files from beside it itself, and
            // the library folder is chosen apart (Rory, 4 November 2026).
            Assert.Equal(new LoadCode(7, file), link.Sent[^1]);
            Assert.DoesNotContain(link.Sent, sent => sent is SetFolders);
        }
        finally
        {
            clipboard.Clear();
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void CodeOfSeveralLinesIsSaidByHowManyAndCodeThatDoesNotCompileSaysWhy()
    {
        var (ui, _) = Start(CodeModule("v = x\ny = v", "line 2: there is no v"));
        using var _ui = ui;
        ui.Type("C");
        ui.Press("right");
        ui.Press("end");
        ui.Press("up");
        ui.Expect("code 2 lines, v = x, does not compile: line 2: there is no v");
    }

    /// <summary>A resonator whose modes a formula places: its two formulas,
    /// each of which says what it is a formula of.</summary>
    private static Module Resonator() => new(7, "resonator1", "resonator", "", false, false, Voicing.PerVoice, false,
        [Parameter("decay", 2, "seconds")],
        [Out("audio")],
        [
            new Setting("ratio formula", new FormulaValue("n", FormulaAbout.ModeRatio)),
            new Setting("level formula", new FormulaValue("1", FormulaAbout.ModeLevel)),
        ]);

    [Fact]
    public void AResonatorsFormulasHaveSnippetsAboutModesBesideTheirBoxes()
    {
        var (ui, link) = Start(Resonator());
        using var _ui = ui;
        ui.Type("R");
        ui.Expect("resonator1 (6)");
        ui.Press("right");
        ui.Press("end");
        ui.Press("up");
        ui.Expect("level formula 1");
        ui.Press("up");
        ui.Expect("ratio formula n");
        // Where the modes are: the list beside the box is of ratios.
        ui.Press("enter");
        ui.Expect("edit selected n");
        ui.Press("tab");
        ui.Expect("Snippets list whole multiples, as a string's alt s");
        ui.Type("o");
        ui.Expect("odd multiples, as a closed tube's");
        ui.Press("enter");
        ui.Expect("edit selected 2 * n - 1");
        ui.Press("enter");
        Assert.Equal(new SetSetting(7, "ratio formula", new FormulaChange("2 * n - 1")), Assert.Single(link.Sent));
        link.Sent.Clear();
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 0, null, null)));
        ui.Wait(50);
        // How strongly each sounds: the list is of levels. The tree, come back to, says so.
        ui.Press("down");
        ui.Expect("Bass tree view level formula 1");
        ui.Press("enter");
        ui.Expect("edit selected 1");
        ui.Press("tab");
        ui.Expect("Snippets list every mode as it is alt s");
        ui.Type("o");
        ui.Expect("only the odd-numbered modes");
        ui.Press("enter");
        ui.Expect("edit selected n % 2");
        ui.Press("enter");
        Assert.Equal(new SetSetting(7, "level formula", new FormulaChange("n % 2")), Assert.Single(link.Sent));
    }

    [Fact]
    public void APointsHalfwayIsShownOnlyWhereThePluginSaysItIsUsed()
    {
        var (ui, link) = OnTheFirstPoint();
        using var _ui = ui;
        // Its curve is not curved: a start, a length, a curve, and the formula, and no halfway.
        ui.Press("right");
        ui.Expect("start 1");
        ui.Press("down");
        ui.Expect("length 0.5 seconds");
        ui.Press("down");
        ui.Expect("curve formula");
        ui.Press("down");
        ui.Expect("formula t^2");
        // Curved, the plugin says its halfway is used, and it is there after the length.
        var drawn = Mseg();
        var inputs = drawn.Inputs.Select(input => input.Name == "point 1 halfway" ? input with { Used = true } : input).ToList();
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, ThePatch(drawn with { Inputs = inputs }))));
        ui.Wait(50);
        ui.Press("up");
        ui.Press("up");
        ui.Expect("halfway 0.5");
        ui.Press("up");
        ui.Expect("length 0.5 seconds");
    }

    /// <summary>A step sequencer of two steps, or a polyphonic sequencer,
    /// named Zed.</summary>
    private static Module Sequencer(bool polyphonic) => polyphonic
        ? new(7, "Zed", "polyphonic sequencer", "", false, false, Voicing.Global, true, [],
            [Out("pitch"), Out("gate"), Out("velocity")],
            [new Setting("loop length", new NumberValue(4, "beats"))])
        : new(7, "Zed", "step sequencer", "", false, false, Voicing.Global, true,
            [Parameter("step length", 0.25f, "beats")],
            [Out("pitch"), Out("gate"), Out("velocity")],
            [
                new Setting("steps", new WholeValue(2, 1, 64)),
                .. Enumerable.Range(1, 2).Select(n =>
                    new Setting($"step {n} kind", new ChoiceValue(0, ["note", "rest", "glide"])) with { Category = $"step {n}" }),
            ]);

    [Fact]
    public void ControlLSplitsAStep()
    {
        var (ui, link) = Start(Sequencer(false));
        using var _ui = ui;
        ui.Type("Z");
        ui.Press("right");
        ui.Press("end");
        ui.Press("up");
        ui.Press("up");
        ui.Expect("step 1 (1)");
        ui.Press("ctrl+l");
        Assert.Equal(new SplitPoint(7, 1), Assert.Single(link.Sent));
    }

    [Fact]
    public void ImportMidiClipFillsThePolyphonicSequencerTheCursorIsOn()
    {
        var path = Path.Combine(Path.GetTempPath(), "clip.mid");
        PatchView.TestClipPath = path;
        try
        {
            var (ui, link) = Start(Sequencer(true));
            using var _ui = ui;
            ui.Press("ctrl+shift+p");
            ui.Type("import midi");
            ui.Press("enter");
            ui.Expect("Only a polyphonic sequencer takes a MIDI clip.", "Bass tree view osc 1 (6)");
            Assert.Empty(link.Sent);
            ui.Type("Z");
            ui.Expect("Zed (5)");
            ui.Press("ctrl+shift+p");
            ui.Type("import midi");
            ui.Press("enter");
            ui.Wait(50);
            Assert.Equal(new ImportMidiClip(7, path), Assert.Single(link.Sent));
            link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, null, Said: ["8 notes over 4 beats, on 2 channels."])));
            link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, ThePatch(Sequencer(true)))));
            ui.Wait(50);
            ui.Expect("8 notes over 4 beats, on 2 channels.");
        }
        finally
        {
            PatchView.TestClipPath = null;
        }
    }

    /// <summary>Ctrl+Down and Ctrl+Up on a table step on and back through the wavetable
    /// folder last used, from the file of the table's name, the plugin
    /// reading each; with no folder, or none of its files, it says so.</summary>
    [Fact]
    public void ControlArrowsOnATableStepThroughTheWavetableFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"calmsynth tables {Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var (ui, link) = Start(FilterTable());
            using var _ui = ui;
            var settings = ui.Shell.Settings.Get("calmsynth", CalmSynthJsonContext.Default.CalmSynthSettings);
            settings.WavetableFolder = null;
            ui.Type("Q");
            ui.Press("right");
            ui.Press("end");
            ui.Press("up");
            ui.Expect("table init");
            ui.Press("ctrl+down");
            ui.Expect("No files to step through. Press Enter to choose one.");
            settings.WavetableFolder = folder;
            File.WriteAllBytes(Path.Combine(folder, "init.wav"), []);
            ui.Press("ctrl+down");
            ui.Expect("Only one file in the folder.");
            File.WriteAllBytes(Path.Combine(folder, "saw.wt"), []);
            File.WriteAllBytes(Path.Combine(folder, "vowels.wav"), []);
            File.WriteAllBytes(Path.Combine(folder, "notes.txt"), []);
            Assert.Empty(link.Sent);
            ui.Press("ctrl+down");
            ui.Expect("saw");
            ui.Press("ctrl+down");
            ui.Expect("vowels");
            Assert.Equal(
                [new LoadWavetable(9, Path.Combine(folder, "saw.wt")), new LoadWavetable(9, Path.Combine(folder, "vowels.wav"))],
                link.Sent);
            // The table arrives: its line is not read again, and the next step counts from it.
            var patch = ThePatch(FilterTable() with { Settings = [new Setting("table", new TableValue("vowels"))] });
            link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(2, 2, null, null)));
            link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(2, patch)));
            ui.Wait(50);
            ui.ExpectNoSpeech();
            ui.Press("ctrl+down");
            ui.Expect("init");
            ui.Press("ctrl+up");
            ui.Expect("vowels");
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>A filter table named Quill.</summary>
    private static Module FilterTable() =>
        new(9, "Quill", "filter table", "", false, false, Voicing.Global, true, [], [Out("audio")],
            [new Setting("table", new TableValue("init"))]);

    /// <summary>Ctrl+V puts the file on Lightspeed's file clipboard where
    /// the cursor is: said so where there is none; a MIDI file straight into
    /// a polyphonic sequencer, the one thing it can be there; and a WAV on a
    /// filter table offered as its wavetable or a recording to import, the
    /// second read for the editor to open on, the first held until the
    /// table is in and then read on the table's line; and a patch, which replaces
    /// the whole patch, refused on a module of sound.</summary>
    [Fact]
    public void ControlVPastesTheFileClipboardWhereTheCursorIs()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"calmsynth paste {Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var clip = Path.Combine(folder, "clip.mid");
        var wav = Path.Combine(folder, "vowels.wav");
        File.WriteAllBytes(clip, []);
        File.WriteAllBytes(wav, []);
        var patchFile = Path.Combine(folder, "bass.calmsynth");
        File.WriteAllBytes(patchFile, []);
        var clipboard = Lightspeed.Files.FileClipboard.Shared;
        try
        {
            clipboard.Clear();
            var (ui, link) = Start(Sequencer(true));
            using var _ui = ui;
            ui.Type("Z");
            ui.Expect("Zed (5)");
            ui.Press("ctrl+v");
            ui.Expect("Nothing on the file clipboard. Copy a file in an explorer tab.");
            clipboard.SetCopy([clip]);
            ui.Press("ctrl+v");
            ui.Wait(50);
            Assert.Equal(new ImportMidiClip(7, clip), Assert.Single(link.Sent));

            var (filterUi, filterLink) = Start(FilterTable());
            using var _filterUi = filterUi;
            filterUi.Type("Q");
            clipboard.SetCopy([wav]);
            filterUi.Press("ctrl+v");
            filterUi.Expect("Paste vowels.wav list Wavetable");
            filterUi.Press("down");
            filterUi.Expect("Import recording into the table");
            filterUi.Press("enter");
            filterUi.Wait(50);
            Assert.Equal(new ReadTable(9, 1), Assert.Single(filterLink.Sent));
            filterUi.Press("ctrl+v");
            filterUi.Expect("Paste vowels.wav list Wavetable");
            filterUi.Press("enter");
            filterUi.Wait(50);
            Assert.Equal(new LoadWavetable(9, wav), filterLink.Sent[^1]);
            // Held until the table is in, and then on its line, the folder having gone first.
            filterUi.ExpectNoSpeech();
            filterLink.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(3, 2, null, null)));
            filterLink.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(2, ThePatch(FilterTable()))));
            filterUi.Wait(50);
            filterUi.Expect("Bass tree view table init");
            // A patch replaces the whole patch, so it is not pasted on a module of sound.
            clipboard.SetCopy([patchFile]);
            filterUi.Press("ctrl+v");
            filterUi.Expect("bass.calmsynth replaces the patch: paste it on the voice sum or another core module.");
        }
        finally
        {
            clipboard.Clear();
            Directory.Delete(folder, true);
        }
    }

    /// <summary>Ctrl+X writes the module to a file that goes onto the file
    /// clipboard; pasted into the sound of its own instance it is moved, and
    /// pasted again, the cut over, the file is pasted as a copy.</summary>
    [Fact]
    public void ACutModuleIsMovedWhereItIsPastedAndThenPastesAsACopy()
    {
        var clipboard = Lightspeed.Files.FileClipboard.Shared;
        string? folder = null;
        try
        {
            clipboard.Clear();
            var (ui, link) = Start();
            using var _ui = ui;
            ui.Press("ctrl+x");
            var copy = Assert.IsType<CopyModule>(Assert.Single(link.Sent));
            folder = Path.GetDirectoryName(copy.Path)!;
            File.WriteAllText(copy.Path, """{"calmsynth": 14, "copied": "osc 1"}""");
            link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, null)));
            ui.Wait(50);
            ui.Expect("Cut");
            Assert.Equal(copy.Path, Assert.Single(clipboard.Paths));
            ui.Press("ctrl+v");
            ui.Expect("That is osc 1, which is cut.");
            ui.Press("end");
            ui.Press("ctrl+v");
            var move = Assert.IsType<MoveModule>(link.Sent[^1]);
            Assert.Equal(1u, move.Module);
            link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(2, 2, null, null)));
            ui.Wait(50);
            ui.Press("ctrl+v");
            var paste = Assert.IsType<Paste>(link.Sent[^1]);
            Assert.Equal(copy.Path, paste.Path);
            Assert.IsType<Before>(paste.Place);
            Assert.Null(paste.Remove);
        }
        finally
        {
            clipboard.Clear();
            if (folder is not null)
                Directory.Delete(folder, true);
        }
    }

    /// <summary>A module with no input for sound, copied and pasted on
    /// itself, is duplicated, and so is the duplicate pasted on.</summary>
    [Fact]
    public void AModuleWithNoSoundInPastedOnItselfIsDuplicated()
    {
        var clipboard = Lightspeed.Files.FileClipboard.Shared;
        string? folder = null;
        try
        {
            clipboard.Clear();
            var (ui, link) = Start();
            using var _ui = ui;
            ui.Press("ctrl+c");
            var copy = Assert.IsType<CopyModule>(Assert.Single(link.Sent));
            folder = Path.GetDirectoryName(copy.Path)!;
            File.WriteAllText(copy.Path, """{"calmsynth": 14, "copied": "osc 1"}""");
            link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, null)));
            ui.Wait(50);
            ui.Expect("Copy");
            ui.Press("ctrl+v");
            Assert.Equal(new Duplicate(1), link.Sent[^1]);
            link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(2, 2, null, 99)));
            ui.Wait(50);
            ui.Expect("Pasted beside");
        }
        finally
        {
            clipboard.Clear();
            if (folder is not null)
                Directory.Delete(folder, true);
        }
    }

    /// <summary>What makes sound is pasted on beside it, whatever inputs for
    /// sound it has: itself duplicated, another's file pasted beside; only
    /// from such an input's own line is it pasted into it.</summary>
    [Fact]
    public void PastingOnAMakerGoesBesideItAndOnItsInputIntoIt()
    {
        var clipboard = Lightspeed.Files.FileClipboard.Shared;
        string? folder = null;
        try
        {
            clipboard.Clear();
            var maker = new Module(9, "waves9", "wavetable oscillator", "", false, false, Voicing.Global, true,
                [new Input("copy FM", false, true, 0, "", 0, true, Combines.Adds, Takes: "wavetable")], [], [],
                MakesSound: true);
            var (ui, link) = Start(maker);
            using var _ui = ui;
            ui.Type("waves9");
            ui.Press("ctrl+c");
            var copy = Assert.IsType<CopyModule>(Assert.Single(link.Sent));
            folder = Path.GetDirectoryName(copy.Path)!;
            File.WriteAllText(copy.Path, """{"calmsynth": 14, "copied": "waves9"}""");
            link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, null)));
            ui.Wait(50);
            ui.Press("ctrl+v");
            Assert.Equal(new Duplicate(9), link.Sent[^1]);
            link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(2, 2, null, 99)));
            ui.Wait(50);
            // Put on the clipboard again, it is a file like any other's.
            clipboard.SetCopy([copy.Path]);
            ui.Press("ctrl+v");
            Assert.IsType<Beside>(Assert.IsType<Paste>(link.Sent[^1]).Place);
            link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(3, 3, null, 100)));
            ui.Wait(50);
            ui.Press("right");
            ui.Press("right");
            ui.Press("ctrl+v");
            Assert.IsType<Before>(Assert.IsType<Paste>(link.Sent[^1]).Place);
            link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(4, 4, null, 101, Said: ["Pasted as modulator"])));
            ui.Wait(50);
            ui.Expect("Pasted as modulator");
        }
        finally
        {
            clipboard.Clear();
            if (folder is not null)
                Directory.Delete(folder, true);
        }
    }

    /// <summary>An autostack's chain, as the plugin words it, is a line
    /// after its mode.</summary>
    [Fact]
    public void AnAutostacksChainIsReadAfterItsMode()
    {
        var stack = new Module(9, "stack1", "autostack", "", false, false, Voicing.Global, true, [], [],
            [new Setting("mode", new ChoiceValue(0, ["serial"]))],
            Governs: "stacking", Chain: "gain1 x3 into filter1");
        var (ui, _) = Start(stack);
        using var _ui = ui;
        ui.Type("stack1");
        ui.Press("right");
        ui.Expect("mode serial");
        ui.Press("down");
        ui.Expect("chain gain1 x3 into filter1");
    }

    [Fact]
    public void ControlLSplitsAPointAndGoesToTheNewOne()
    {
        var (ui, link) = OnTheFirstPoint();
        using var _ui = ui;
        // From anything in the point, too: its length.
        ui.Press("right");
        ui.Press("down");
        ui.Expect("length 0.5 seconds");
        ui.Press("ctrl+l");
        Assert.Equal(new SplitPoint(7, 1), Assert.Single(link.Sent));
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, ThePatch(Mseg(3)))));
        ui.Wait(50);
        ui.Expect("point 2 (3)");
        // Off a point there is nothing to split.
        ui.Press("left");
        ui.Expect("MSEG1 (8)");
        ui.Press("ctrl+l");
        ui.Expect("Can only split a point of an MSEG, a remap curve, or a sound script, a step, or a superfilter's filter or snapshot.");
        Assert.Single(link.Sent);
    }

    /// <summary>A wavetable oscillator with only its remap curve's points
    /// and how many there are.</summary>
    private static Module RemapCurve() => new(8, "WT1", "wavetable", "", false, false, Voicing.PerVoice, false,
        [
            .. Enumerable.Range(1, 2).SelectMany(n => new[]
            {
                Parameter($"remap point {n} start", n - 1, nudge: 0.05f) with { Category = $"remap point {n}" },
                Parameter($"remap point {n} length", 1, "", 0.05f) with { Category = $"remap point {n}" },
                Parameter($"remap point {n} halfway", 0.5f, used: false) with { Category = $"remap point {n}" },
            }),
        ],
        [Out("audio")],
        [
            new Setting("remap points", new WholeValue(2, 2, 256)),
            .. Enumerable.Range(1, 2).Select(n =>
                new Setting($"remap point {n} curve", new ChoiceValue(0, ["linear"])) with { Category = $"remap point {n}" }),
        ]);

    [Fact]
    public void ControlLSplitsAPointOfAWavetablesRemapCurve()
    {
        var (ui, link) = Start(RemapCurve());
        using var _ui = ui;
        ui.Type("W");
        ui.Press("right");
        ui.Press("end");
        ui.Press("up");
        ui.Press("up");
        ui.Expect("remap point 1 (3)");
        ui.Press("ctrl+l");
        Assert.Equal(new SplitPoint(8, 1), Assert.Single(link.Sent));
    }

    /// <summary>A sound script of one part with two points: one that
    /// triggers at once, and one that sets the speed.</summary>
    private static Module Script(string name = "") => new(9, "Script", "sound script", "", false, false, Voicing.PerVoice, false,
        [
            Parameter("part 1 level", 0, "dB") with { Category = "part 1" },
            Parameter("part 1 point 1 time", 0, "seconds") with { Category = "part 1 point 1" },
            Parameter("part 1 point 1 value", 0, used: false) with { Category = "part 1 point 1" },
            Parameter("part 1 point 2 time", 0.2f, "seconds") with { Category = "part 1 point 2" },
            Parameter("part 1 point 2 value", 1.2f, "metres a second") with { Category = "part 1 point 2" },
        ],
        [Out("audio")],
        [
            new Setting("part 1 name", new TextValue(name)) with { Category = "part 1" },
            new Setting("part 1 point 1 action", new ChoiceValue(0, ["trigger", "speed"])) with { Category = "part 1 point 1" },
            new Setting("part 1 point 1 curve", new ChoiceValue(1, ["hold", "linear"])) with { Category = "part 1 point 1", Unused = true },
            new Setting("part 1 point 2 action", new ChoiceValue(1, ["trigger", "speed"])) with { Category = "part 1 point 2" },
            new Setting("part 1 point 2 curve", new ChoiceValue(1, ["hold", "linear"])) with { Category = "part 1 point 2" },
        ]);

    [Fact]
    public void ASoundScriptsPointSaysWhenItIsAndWhatItDoes()
    {
        var (ui, _) = Start(Script());
        using var _ui = ui;
        ui.Type("S");
        ui.Press("right");
        ui.Press("end");
        ui.Press("up");
        ui.Expect("part 1 (4)");
        ui.Press("right");
        ui.Press("end");
        ui.Expect("point 2, 0.2 seconds, speed 1.2 metres a second, linear (4)");
        ui.Press("up");
        ui.Expect("point 1, 0 seconds, trigger (2)");
    }

    [Fact]
    public void ASoundScriptsPartIsSaidByTheNameItIsGiven()
    {
        var (ui, _) = Start(Script("boom"));
        using var _ui = ui;
        ui.Type("S");
        ui.Press("right");
        ui.Press("end");
        ui.Press("up");
        ui.Expect("boom (4)");
        ui.Press("right");
        ui.Press("end");
        ui.Expect("point 2, 0.2 seconds, speed 1.2 metres a second, linear (4)");
    }

    /// <summary>A superfilter of two filters at two snapshots, named Sift:
    /// each port in its filter, and across in its snapshot.</summary>
    private static Module Superfilter() => new(7, "Sift", "superfilter", "", false, false, Voicing.Global, true,
        [
            Sound("audio"),
            Parameter("morph", 0),
            .. Enumerable.Range(1, 2).SelectMany(k => Enumerable.Range(1, 2).SelectMany(s => new[]
            {
                Parameter($"filter {k} snapshot {s} frequency", 100 * k + s, "Hz") with { Category = $"filter {k}", Across = $"snapshot {s}" },
                Parameter($"filter {k} snapshot {s} gain", s, "dB") with { Category = $"filter {k}", Across = $"snapshot {s}" },
            })),
        ],
        [Out("audio")],
        [
            .. Enumerable.Range(1, 2).Select(k =>
                new Setting($"filter {k} type", new ChoiceValue(0, ["bell", "comb"])) with { Category = $"filter {k}" }),
        ]);

    [Fact]
    public void ChangeViewShowsASuperfilterBySnapshotAndBackAndDeleteTakesOutTheOneItIsOn()
    {
        var (ui, link) = Start(Superfilter());
        using var _ui = ui;
        ui.Type("S");
        ui.Press("right");
        ui.Press("end");
        ui.Press("up");
        ui.Press("up");
        ui.Expect("filter 1 (5)");
        ui.Press("right");
        ui.Expect("snapshot 1 frequency 101 Hz");
        ui.Press("ctrl+shift+p");
        ui.Type("change view");
        ui.Press("enter");
        // The cursor keeps its port, now under snapshot 1 and named by its filter.
        ui.Expect("By snapshot.", "Bass tree view filter 1 frequency 101 Hz");
        ui.Press("down");
        ui.Expect("filter 1 gain 1 dB");
        ui.Press("down");
        ui.Expect("filter 2 frequency 201 Hz");
        ui.Press("left");
        ui.Expect("snapshot 1 (4)");
        ui.Press("down");
        ui.Expect("snapshot 2 (4)");
        ui.Press("delete");
        Assert.Equal(new RemovePoint(7, 2, Across: true), Assert.Single(link.Sent));
        ui.Press("ctrl+l");
        Assert.Equal(new SplitPoint(7, 2, Across: true), link.Sent[^1]);
        // The settings keep their filters, after the snapshots.
        ui.Press("down");
        ui.Expect("filter 1 (1)");
        ui.Press("delete");
        Assert.Equal(new RemovePoint(7, 1), link.Sent[^1]);
        ui.Press("ctrl+shift+p");
        ui.Type("change view");
        ui.Press("enter");
        ui.Expect("By filter.", "Bass tree view filter 1 (5)");
    }

    [Fact]
    public void DeleteOnAPointRemovesItAndSaysSo()
    {
        var (ui, link) = OnTheFirstPoint(3);
        using var _ui = ui;
        ui.Press("down");
        ui.Expect("point 2 (3)");
        ui.Press("delete");
        Assert.Equal(new RemovePoint(7, 2), Assert.Single(link.Sent));
        // The third point is the second now, and its line is the one the cursor is on: said.
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, ThePatch(Mseg(2)))));
        ui.Wait(50);
        ui.Expect("Point 2 removed.");
        // One that is refused says why, and nothing of having been removed.
        ui.Press("delete");
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(2, 1, "an MSEG has at least two points", null)));
        ui.Wait(50);
        ui.Expect("an MSEG has at least two points");
    }

    [Fact]
    public void AValueChangedInItsBoxIsReadOnceAsItBecame()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("right");
        ui.Press("down");
        ui.Press("enter");
        ui.Press("ctrl+a");
        ui.Type("12");
        ui.Press("enter");
        Assert.Equal(new SetRest(1, 0, 12), link.Sent[^1]);
        // Not the old value on the way back.
        ui.ExpectNoSpeech();
        var patch = ThePatch();
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1,
            patch with { Modules = [Osc(1, "osc 1", pitch: 12), .. patch.Modules.Skip(1)] })));
        ui.Wait(50);
        ui.Expect("Bass tree view pitch 12 semitones (1)");
    }

    [Fact]
    public void FromAnOutputAModuleWithOneAudioInputTakesItThere()
    {
        var two = new Module(7, "vocoder 1", "vocoder", "", false, false, Voicing.Follow, false,
            [Sound("carrier"), Sound("modulator")], [Out("audio")], []);
        var none = new Module(8, "lfo 2", "LFO (Surge XT)", "", false, false, Voicing.Follow, false,
            [Parameter("rate", 1)], [Out("out", audio: false)], []);
        var (ui, link) = Start(two, none);
        using var _ui = ui;
        // osc 1's output, then with Shift held out of it and down to voice sum, a module.
        ui.Press("right");
        ui.Down(KeyCombo.WithShift(Key.Shift));
        ui.Press("shift+left");
        ui.Press("shift+down");
        ui.Press("shift+down");
        ui.Expect("voice sum (2)");
        ui.Up(KeyCombo.Plain(Key.Shift));
        Assert.Equal(new Connect(new End(1, 0), new End(5, 0)), Assert.Single(link.Sent));
        // None, and two audio inputs: said, and nothing sent. The added modules are last.
        foreach (var (steps, said) in new[] { (0, "lfo 2 has no audio input; nothing connected."),
            (1, "vocoder 1 has 2 audio inputs; end on one of them.") })
        {
            ui.Press("home");
            ui.Press("down");
            ui.Press("right");
            ui.Down(KeyCombo.WithShift(Key.Shift));
            ui.Press("shift+left");
            ui.Press("shift+end");
            for (var step = 0; step < steps; step++)
                ui.Press("shift+up");
            ui.Up(KeyCombo.Plain(Key.Shift));
            ui.Expect(said);
        }
        Assert.Single(link.Sent);
    }

    /// <summary>Comma, period, and slash choose what Shift held from one
    /// node to another does: slash swaps two modules, period moves one
    /// before a module's sound input, and comma connects again.</summary>
    [Fact]
    public void PunctuationChoosesWhetherShiftConnectsMovesOrSwaps()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("/");
        ui.Expect("Swap drop");
        // osc 1, with Shift held down to gain 1.
        ui.Down(KeyCombo.WithShift(Key.Shift));
        ui.Press("shift+down");
        ui.Expect("gain 1 (5)");
        ui.Up(KeyCombo.Plain(Key.Shift));
        Assert.Equal(new SwapModules(1, 4), Assert.Single(link.Sent));
        link.Sent.Clear();
        ui.Press(".");
        ui.Expect("Move drop");
        // gain 1, where the swap left the cursor, with Shift held down to voice
        // sum: before its one sound input.
        ui.Down(KeyCombo.WithShift(Key.Shift));
        ui.Press("shift+down");
        ui.Up(KeyCombo.Plain(Key.Shift));
        Assert.Equal(new MoveModule(4, new Before(5, 0)), Assert.Single(link.Sent));
        link.Sent.Clear();
        // osc 1's shape, a setting, is neither moved nor swapped; said as Shift
        // goes down.
        ui.Press("up");
        ui.Press("up");
        ui.Press("right");
        ui.Press("end");
        ui.Down(KeyCombo.WithShift(Key.Shift));
        ui.Expect("Can only move a module or a connection.");
        ui.Up(KeyCombo.Plain(Key.Shift));
        ui.Press(",");
        ui.Expect("Connect drop");
        Assert.Empty(link.Sent);
    }

    /// <summary>Swapping a module with what is not a module says so and
    /// sends nothing.</summary>
    [Fact]
    public void AModuleSwapsOnlyWithAModule()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("/");
        ui.Down(KeyCombo.WithShift(Key.Shift));
        ui.Press("shift+right");
        ui.Up(KeyCombo.Plain(Key.Shift));
        ui.Expect("Can only swap a module with a module; nothing swapped.");
        Assert.Empty(link.Sent);
    }

    private static Module TimeMultiplier() => new(7, "time 1", "time multiplier", "A metamodule.", false, false, Voicing.Follow, false,
        [Parameter("multiplier", 1)], [], [], Governs: "time");

    /// <summary>Shift held from a module to a metamodule, or the other way,
    /// has the metamodule govern the module (Rory, 29 November 2026).</summary>
    [Fact]
    public void ShiftFromAModuleToAMetamoduleGoverns()
    {
        var (ui, link) = Start(TimeMultiplier());
        using var _ui = ui;
        // From osc 1 down to time 1, the last of the roots.
        ui.Down(KeyCombo.WithShift(Key.Shift));
        for (var i = 0; i < 4; i++)
            ui.Press("shift+down");
        ui.Expect("time 1 (3)");
        ui.Up(KeyCombo.Plain(Key.Shift));
        Assert.Equal(new Govern(7, 1), Assert.Single(link.Sent));
        link.Sent.Clear();
        // And from the metamodule up to gain 1.
        ui.Down(KeyCombo.WithShift(Key.Shift));
        ui.Press("shift+up");
        ui.Press("shift+up");
        ui.Press("shift+up");
        ui.Expect("gain 1 (5)");
        ui.Up(KeyCombo.Plain(Key.Shift));
        Assert.Equal(new Govern(7, 4), Assert.Single(link.Sent));
        link.Sent.Clear();
        // Two modules, neither a metamodule, are as they were.
        ui.Down(KeyCombo.WithShift(Key.Shift));
        ui.Press("shift+up");
        ui.Up(KeyCombo.Plain(Key.Shift));
        ui.Expect("Can only connect from an input, an output, or a modulation.");
        Assert.Empty(link.Sent);
    }

    /// <summary>A metamodule has a meta out with what it governs inside, and
    /// what it governs a meta in; Right on either's connection leads to the
    /// other, Delete takes the governing away, and the metamodule is above
    /// what it governs.</summary>
    [Fact]
    public void AGoverningIsShownAtBothEnds()
    {
        var (ui, link) = StartOnTheFirst(TimeMultiplier());
        using var _ui = ui;
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1,
            ThePatch(TimeMultiplier()) with { Governings = [new Governing(20, 7, 2)] })));
        ui.Wait(50);
        ui.Press("home");
        ui.Press("down");
        ui.Expect("time 1 (3)");
        ui.Press("right");
        ui.Press("end");
        ui.Expect("meta out (1)");
        ui.Press("right");
        ui.Expect("lfo 1");
        ui.Press("right");
        ui.Expect("meta in (1)");
        ui.Press("right");
        ui.Expect("time 1");
        // A meta port to an ordinary port is refused.
        ui.Press("left");
        ui.Down(KeyCombo.WithShift(Key.Shift));
        ui.Press("shift+up");
        ui.Up(KeyCombo.Plain(Key.Shift));
        ui.Expect("Meta connects only to meta; nothing connected.");
        Assert.Empty(link.Sent);
        ui.Press("down");
        ui.Press("right");
        ui.Press("delete");
        Assert.Equal(new RemoveConnection(20), Assert.Single(link.Sent));
    }

    [Fact]
    public void ShiftWhereNothingCanBeConnectedSaysSo()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        // osc 1's shape, a setting: said as Shift goes down, and not again as it comes up.
        ui.Press("right");
        ui.Press("end");
        ui.Press("up");
        ui.Down(KeyCombo.WithShift(Key.Shift));
        ui.Expect("Settings can't be modulated.");
        ui.Press("shift+up");
        ui.Up(KeyCombo.Plain(Key.Shift));
        ui.ExpectNoSpeech();
        // A connection of sound.
        ui.Press("home");
        ui.Press("right");
        ui.Expect("gain 1 audio");
        ui.Down(KeyCombo.WithShift(Key.Shift));
        ui.Expect("A plain connection can't be modulated.");
        ui.Up(KeyCombo.Plain(Key.Shift));
        // A module: nothing as Shift goes down, as it does for Shift and Tab too, but said once
        // the player has gone elsewhere with it held.
        ui.Press("left");
        ui.Press("left");
        ui.Down(KeyCombo.WithShift(Key.Shift));
        ui.ExpectNoSpeech();
        ui.Up(KeyCombo.Plain(Key.Shift));
        ui.ExpectNoSpeech();
        ui.Down(KeyCombo.WithShift(Key.Shift));
        ui.Press("shift+right");
        ui.Up(KeyCombo.Plain(Key.Shift));
        ui.Expect("Can only connect from an input, an output, or a modulation.");
        Assert.Empty(link.Sent);
    }

    [Fact]
    public void TypedLettersPassOverConnections()
    {
        var (ui, _) = Start();
        using var _ui = ui;
        // osc 1's output, with its connection to gain 1 open beneath it: g is the module.
        ui.Press("right");
        ui.Press("right");
        ui.Expect("gain 1 audio");
        ui.Press("left");
        ui.Type("g");
        ui.Expect("gain 1 (5)");
        // And from the connection itself.
        ui.Press("home");
        ui.Press("right");
        ui.Press("right");
        ui.Type("g");
        ui.Expect("gain 1 (5)");
    }

    /// <summary>The patch with a second modulation, osc 1 moving the
    /// maximum of lfo 1's modulation of its own pitch.</summary>
    private static Patch WithTheMaximumMoved()
    {
        var patch = ThePatch();
        var modulation = new Module(7, "mod 2", "modulation", "", false, true, Voicing.Follow, false,
            [Sound("signal"), Parameter("minimum", -0.1f), Parameter("maximum", 0.1f)], [Out("out", audio: false)], []);
        return patch with
        {
            Modules = [.. patch.Modules, modulation],
            Connections = [.. patch.Connections,
                new Connection(15, new End(1, 0), new End(7, 0), false, Combines.Adds),
                new Connection(16, new End(7, 0), new End(3, 2), false, Combines.Adds)],
        };
    }

    [Fact]
    public void ShiftOntoAModulationAsksWhichEndAndThenItsRange()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        // From osc 1's output to lfo 1's modulation of its pitch.
        ui.Press("right");
        ui.Down(KeyCombo.WithShift(Key.Shift));
        ui.Press("shift+down");
        ui.Press("shift+right");
        ui.Expect("lfo 1, adds -1 to 1 semitones");
        ui.Up(KeyCombo.Plain(Key.Shift));
        ui.Expect("Modulate list maximum");
        ui.Press("enter");
        Assert.Equal(new Connect(new End(1, 0), new End(3, 2)), Assert.Single(link.Sent));
        // Nothing of the tree between the two dialogs.
        ui.ExpectNoSpeech();
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, WithTheMaximumMoved())));
        ui.Wait(50);
        ui.Expect("minimum edit selected -0.1");
        ui.Press("escape");
        // Still one connection, with the one that moves its maximum after it, in its units.
        ui.Expect("Bass tree view lfo 1, adds -1 to 1 semitones");
        ui.Press("down");
        ui.Expect("osc 1 to lfo 1 maximum, adds -0.1 to 0.1 semitones");
        // Into it is to where it comes from; and from there, it leads to the modulation it moves.
        ui.Press("right");
        ui.Expect("audio out (2)");
        ui.Press("right");
        ui.Expect("maximum of lfo 1 to osc 1 pitch, adds -0.1 to 0.1 semitones");
        ui.Press("right");
        ui.Expect("lfo 1, adds -1 to 1 semitones");
        // Its range, and deleting it, are its own.
        ui.Press("down");
        ui.Press("enter");
        ui.Expect("minimum edit selected -0.1");
        ui.Press("escape");
        ui.Press("delete");
        Assert.Equal(new RemoveConnection(16), link.Sent[^1]);
    }

    [Fact]
    public void ShiftFromAModulationToAnOutputAsksTheSame()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("right");
        ui.Press("down");
        ui.Press("right");
        ui.Expect("lfo 1, adds -1 to 1 semitones");
        ui.Down(KeyCombo.WithShift(Key.Shift));
        ui.ExpectNoSpeech();
        // To an input: neither end gives a signal.
        ui.Press("shift+left");
        ui.Up(KeyCombo.Plain(Key.Shift));
        ui.Expect("Neither is an output; nothing connected.");
        // To gain 1's output, and its minimum.
        ui.Press("right");
        ui.Down(KeyCombo.WithShift(Key.Shift));
        ui.Press("shift+left");
        ui.Press("shift+left");
        ui.Type("G");
        ui.Press("shift+right");
        ui.Expect("audio out (1)");
        ui.Up(KeyCombo.Plain(Key.Shift));
        ui.Expect("Modulate list maximum");
        ui.Press("up");
        ui.Press("enter");
        Assert.Equal(new Connect(new End(4, 0), new End(3, 1)), Assert.Single(link.Sent));
    }

    [Fact]
    public void ModulationsThatMoveOneAnotherInARingAreModulesAndTheTreeStillStands()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        // Two modulations from gain 1, each moving the other's maximum: neither has an input to
        // be listed under but the other's.
        var patch = ThePatch();
        var second = new Module(7, "mod 2", "modulation", "", false, true, Voicing.Follow, false,
            [Sound("signal"), Parameter("minimum", 0), Parameter("maximum", 1)], [Out("out", audio: false)], []);
        var third = new Module(8, "mod 3", "modulation", "", false, true, Voicing.Follow, false,
            [Sound("signal"), Parameter("minimum", 0), Parameter("maximum", 1)], [Out("out", audio: false)], []);
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, patch with
        {
            Modules = [.. patch.Modules, second, third],
            Connections = [.. patch.Connections,
                new Connection(15, new End(4, 0), new End(7, 0), false, Combines.Adds),
                new Connection(16, new End(7, 0), new End(8, 2), false, Combines.Adds),
                new Connection(17, new End(4, 0), new End(8, 0), false, Combines.Adds),
                new Connection(18, new End(8, 0), new End(7, 2), true, Combines.Adds)],
        })));
        ui.Wait(50);
        // One of the two is a module, with the other listed under its maximum.
        ui.Type("m");
        ui.Expect("mod 2 (5)");
        ui.Press("right");
        ui.Press("end");
        ui.Press("up");
        ui.Expect("maximum 1 (2)");
        ui.Press("right");
        ui.Expect("gain 1, adds 0 to 1, delayed");
        // And after it, what moves its own maximum: the module, straight.
        ui.Press("down");
        ui.Expect("mod 2 to gain 1 maximum");
    }

    private static Input Stereo(string name, float rest, string unit, float nudge) =>
        new(name, true, false, rest, unit, nudge, true, Combines.Adds, "Where it turns over.");

    private static Module Filter(uint id, string name) => new(id, name, "state variable", "A filter.", false, false, Voicing.Follow, false,
        [Sound("audio"), Stereo("cutoff", 800, "Hz", 100)], [Out("audio")], []);

    [Fact]
    public void AModulationThatMultipliesIsSaidWithoutTheInputsUnit()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        var patch = ThePatch(Filter(8, "filter 1"));
        var modulation = new Module(9, "mod 2", "modulation", "", false, true, Voicing.Follow, false,
            [Sound("signal"), Parameter("minimum", 0), Parameter("maximum", 1)], [Out("out", audio: false)], []);
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, patch with
        {
            Modules = [.. patch.Modules, modulation],
            Connections = [.. patch.Connections,
                new Connection(15, new End(2, 0), new End(9, 0), false, Combines.Adds),
                new Connection(16, new End(9, 0), new End(8, 1), false, Combines.Multiplies)],
        })));
        ui.Wait(50);
        ui.Type("F");
        ui.Expect("filter 1 (5)");
        ui.Press("right");
        ui.Press("down");
        ui.Press("down");
        // The modulation, and the left and right.
        ui.Expect("cutoff 800 Hz (3)");
        ui.Press("right");
        ui.Expect("lfo 1, times 0 to 1");
    }

    [Fact]
    public void AParameterWithTwoChannelsHasItsLeftAndRightInsideIt()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, ThePatch(Filter(8, "filter 1")))));
        ui.Wait(50);
        // lfo 1's output, then with Shift held to the left of filter 1's cutoff.
        ui.Press("up");
        ui.Press("right");
        ui.Down(KeyCombo.WithShift(Key.Shift));
        ui.Press("shift+left");
        ui.Type("F");
        ui.Expect("filter 1 (5)");
        ui.Press("shift+right");
        ui.Press("shift+down");
        ui.Press("shift+down");
        ui.Expect("cutoff 800 Hz (2)");
        // The rest is the cutoff's own, for both sides.
        ui.Press("shift+right");
        ui.Expect("left");
        ui.Press("alt+space");
        ui.Expect("Where it turns over.");
        ui.Up(KeyCombo.Plain(Key.Shift));
        Assert.Equal(new Connect(new End(2, 0), new End(8, 1), Side.Left), Assert.Single(link.Sent));
        // The plugin makes a modulation to that side, and its range is asked for.
        var patch = ThePatch(Filter(8, "filter 1"));
        var modulation = new Module(9, "mod 2", "modulation", "", false, true, Voicing.Follow, false,
            [Sound("signal"), Parameter("minimum", 0), Parameter("maximum", 5000)], [Out("out", audio: false)], []);
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 2, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(2, patch with
        {
            Modules = [.. patch.Modules, modulation],
            Connections = [.. patch.Connections,
                new Connection(15, new End(2, 0), new End(9, 0), false, Combines.Adds),
                new Connection(16, new End(9, 0), new End(8, 1), false, Combines.Adds, Side.Left)],
        })));
        ui.Wait(50);
        ui.Expect("minimum edit selected 0");
        ui.Press("escape");
        ui.Expect("Bass tree view left (1)");
        ui.Press("right");
        ui.Expect("lfo 1, adds 0 to 5000 Hz");
        // Into it is to lfo 1's output, where it is named with its side, and leads back to the side.
        ui.Press("right");
        ui.Expect("audio out (2)");
        ui.Press("right");
        ui.Expect("filter 1 cutoff left, adds 0 to 5000 Hz");
        ui.Press("right");
        ui.Expect("left (1)");
        // Out of a side is to its input, and out of that to the module.
        ui.Press("down");
        ui.Expect("right");
        ui.Press("left");
        ui.Expect("cutoff 800 Hz (2)");
        // The rest is set and nudged on the input, for both sides.
        ui.Press("ctrl+up");
        Assert.Equal(new SetRest(8, 1, 900), link.Sent[^1]);
        ui.Press("left");
        ui.Expect("filter 1 (5)");
    }

    [Fact]
    public void F2Renames()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("f2");
        ui.Press("ctrl+a");
        ui.Type("bass osc");
        ui.Press("enter");
        Assert.Equal(new Rename(1, "bass osc"), link.Sent[^1]);
    }

    /// <summary>The usual patch with each module changed as `change` says.</summary>
    private static Patch Changed(Func<Module, Module> change) =>
        ThePatch() with { Modules = ThePatch().Modules.Select(change).ToList() };

    [Fact]
    public void F5MutesAndSaysSoAndTheLineSaysMuted()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("f5");
        Assert.Equal(new SetMuted(1, true), Assert.Single(link.Sent));
        ui.ExpectNoSpeech();
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1,
            Changed(m => m.Id == 1 ? m with { Muted = true } : m))));
        ui.Wait(50);
        ui.Expect("Muted.");
        ui.Input(Srui.InputKind.SpeakFocus);
        ui.Expect("Bass tree view osc 1, muted (6)");
        // Again, unmuted.
        ui.Press("f5");
        Assert.Equal(new SetMuted(1, false), link.Sent[^1]);
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(2, 2, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(2, ThePatch())));
        ui.Wait(50);
        ui.Expect("Unmuted.");
    }

    [Fact]
    public void AStackedModulesLineSaysHowMany()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, Changed(m => m.Id == 1
            ? m with { Settings = [.. m.Settings, new Setting("autostack", new WholeValue(8, 1, 64))], Bypassed = true }
            : m))));
        ui.Wait(50);
        ui.Input(Srui.InputKind.SpeakFocus);
        ui.Expect("Bass tree view osc 1 (x8), bypassed (7)");
        // At one, nothing is said of it.
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(2, Changed(m => m.Id == 1
            ? m with { Settings = [.. m.Settings, new Setting("autostack", new WholeValue(1, 1, 64))] }
            : m))));
        ui.Wait(50);
        ui.Input(Srui.InputKind.SpeakFocus);
        ui.Expect("Bass tree view osc 1 (7)");
    }

    [Fact]
    public void F7BypassesAndTheLineSaysBypassedAndShiftF7PutsAllBack()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("f7");
        Assert.Equal(new SetBypassed(1, true), Assert.Single(link.Sent));
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1,
            Changed(m => m.Id == 1 ? m with { Bypassed = true, Muted = true } : m))));
        ui.Wait(50);
        ui.Expect("Bypassed.");
        ui.Input(Srui.InputKind.SpeakFocus);
        ui.Expect("Bass tree view osc 1, bypassed, muted (6)");
        ui.Press("shift+f7");
        Assert.Equal(new ClearBypasses(), link.Sent[^1]);
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(2, 2, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(2, ThePatch())));
        ui.Wait(50);
        ui.Expect("Unbypassed 1 module.");
        ui.Press("shift+f7");
        ui.Expect("Nothing is bypassed.");
    }

    [Fact]
    public void F6SolosAndNamesWhatItSilenced()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("f6");
        Assert.Equal(new SetSoloed(1, true), Assert.Single(link.Sent));
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 1, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1, Changed(m => m.Id switch
        {
            1 => m with { Soloed = true },
            2 or 4 => m with { Silenced = true },
            _ => m,
        }))));
        ui.Wait(50);
        ui.Expect("Soloed; silenced lfo 1 and gain 1.");
        ui.Press("up");
        ui.Expect("lfo 1, silenced (6)");
    }

    [Fact]
    public void ShiftWithF5OrF6ClearsEveryOneOrSaysThereIsNone()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        ui.Press("shift+f5");
        ui.Expect("Nothing is muted.");
        ui.Press("shift+f6");
        ui.Expect("Nothing is soloed.");
        Assert.Empty(link.Sent);
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(1,
            Changed(m => m.Id is 1 or 2 ? m with { Muted = true } : m))));
        ui.Wait(50);
        ui.Press("shift+f5");
        Assert.Equal(new ClearMutes(), Assert.Single(link.Sent));
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(1, 2, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(2, ThePatch())));
        ui.Wait(50);
        ui.Expect("Unmuted 2 modules.");
    }

    [Fact]
    public void OnAConnectionMuteAndSoloSayTheyAreForAModule()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        // On the modulation into osc 1's pitch, which is listed under osc 1 and is not it.
        ui.Press("right");
        ui.Press("down");
        ui.Press("right");
        ui.Expect("lfo 1, adds -1 to 1 semitones");
        ui.Press("f5");
        ui.Expect("Can only mute a module.");
        ui.Press("f6");
        ui.Expect("Can only solo a module.");
        Assert.Empty(link.Sent);
    }

    [Fact]
    public void APatchThatArrivesSoloedOrMutedSaysSo()
    {
        var link = new FakeLink();
        var ui = new ShellTestUi(CalmSynthProgram.Create(() => link));
        using var _ui = ui;
        ui.Spawn(CalmSynthProgram.ProgramName);
        link.Heard.Enqueue(new LinkEvent.Arrived(1, new Hello(Framing.Version, "CalmSynth", "0.1.0", "a", "Bass", [])));
        link.Heard.Enqueue(new LinkEvent.Patched(1, new PatchMessage(0, Changed(m => m.Id switch
        {
            1 => m with { Soloed = true },
            4 => m with { Muted = true },
            _ => m,
        }))));
        ui.Wait(50);
        ui.Expect("osc 1 soloed; gain 1 muted.");
    }
}


/// <summary>Probes' readings: how each is said, and a probe's name only
/// where another probe reads the same way.</summary>
public sealed class ReadingTests
{
    private sealed class FakeLink : ILink
    {
        public Queue<LinkEvent> Heard { get; } = new();
        public bool TryRead(out LinkEvent? item) => Heard.TryDequeue(out item);
        public bool Send(int connection, FromController message) => true;
        public void Dispose() { }
    }

    private static readonly string[] ReadsOptions = ["value", "mean", "range", "peak", "RMS", "note", "frequency"];

    private static Module Probe(uint id, string name, string reads, bool everyVoice = false) =>
        new(id, name, "probe", "", false, false, Voicing.Follow, false,
            [new Input("audio", true, true, 0, "", 0, true, Combines.Adds)],
            [new Output("audio", true, true, -1, 1)],
            [
                new Setting("reads", new ChoiceValue((uint)Array.IndexOf(ReadsOptions, reads), ReadsOptions)),
                new Setting("voices", new ChoiceValue(everyVoice ? 1u : 0u, ["latest note", "every voice"])),
            ]);

    private static PatchMessage Patched(string? name, params Module[] probes) =>
        new(0, new Patch(name, 0,
            [new Module(0, "output", "output", "", true, false, Voicing.Global, true,
                [new Input("audio", true, true, 0, "", 0, true, Combines.Adds)], [], []), .. probes],
            []));

    private static Reading Read(uint module, string reads, float? value, uint? voice = 0) =>
        new(module, voice, 0, reads, [value], [value]);

    private static (ShellTestUi, FakeLink) Start()
    {
        var link = new FakeLink();
        var ui = new ShellTestUi(CalmSynthProgram.Create(() => link));
        ui.Spawn(CalmSynthProgram.ProgramName);
        ui.Expect("CalmSynth");
        return (ui, link);
    }

    private static Hello Hello(string instance, string name) =>
        new(Framing.Version, "CalmSynth", "0.1.0", instance, name, []);

    [Fact]
    public void AProbeAloneIsHeardAsItsNumbersAlone()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        link.Heard.Enqueue(new LinkEvent.Arrived(1, Hello("a", "Bass")));
        link.Heard.Enqueue(new LinkEvent.Patched(1, Patched(null, Probe(1, "probe 1", "frequency"), Probe(2, "probe 2", "peak"))));
        ui.Wait(50);
        link.Heard.Enqueue(new LinkEvent.Read(1, Read(1, "frequency", 440)));
        ui.Wait(50);
        ui.Expect("440 Hz");
    }

    [Fact]
    public void AProbeIsNamedWhereAnotherReadsTheSameWay()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        link.Heard.Enqueue(new LinkEvent.Arrived(1, Hello("a", "Bass")));
        link.Heard.Enqueue(new LinkEvent.Patched(1, Patched(null, Probe(1, "cutoff", "frequency"), Probe(2, "pitch", "frequency"))));
        ui.Wait(50);
        link.Heard.Enqueue(new LinkEvent.Read(1, Read(1, "frequency", 2300)));
        ui.Wait(50);
        ui.Expect("cutoff, 2300 Hz");
    }

    [Fact]
    public void TheSameNameInAnotherInstanceIsToldApartByTheInstance()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        link.Heard.Enqueue(new LinkEvent.Arrived(1, Hello("a", "Bass")));
        link.Heard.Enqueue(new LinkEvent.Patched(1, Patched(null, Probe(1, "probe 1", "peak"))));
        link.Heard.Enqueue(new LinkEvent.Arrived(2, Hello("b", "Lead")));
        link.Heard.Enqueue(new LinkEvent.Patched(2, Patched(null, Probe(1, "probe 1", "peak"))));
        ui.Wait(50);
        link.Heard.Enqueue(new LinkEvent.Read(2, Read(1, "peak", 0.5f)));
        ui.Wait(50);
        ui.Expect("Lead, probe 1, -6.0 dB");
    }

    [Fact]
    public void EveryVoiceReadInOnePassIsOneLine()
    {
        var (ui, link) = Start();
        using var _ui = ui;
        link.Heard.Enqueue(new LinkEvent.Arrived(1, Hello("a", "Bass")));
        link.Heard.Enqueue(new LinkEvent.Patched(1, Patched(null, Probe(1, "probe 1", "note", everyVoice: true))));
        ui.Wait(50);
        link.Heard.Enqueue(new LinkEvent.Read(1, Read(1, "note", -9, 2)));
        link.Heard.Enqueue(new LinkEvent.Read(1, Read(1, "note", 0, 0)));
        link.Heard.Enqueue(new LinkEvent.Read(1, Read(1, "note", 0.12f, 0)));
        ui.Wait(50);
        ui.Expect("A4 plus 12 cents, voice 1; C4, voice 3");
    }

    [Fact]
    public void AModuleFoundNotANumberIsSaidByName()
    {
        var module = new Module(7, "filter1", "state variable", "", false, false, Voicing.Global, false, [], [], []);
        Assert.Equal("filter1 not a number, made anew", Readings.SayUnsound(module));
    }

    [Fact]
    public void TheOutputOverFullScaleIsSaidByHowMuchAndByItsPatch()
    {
        Reading Over(float db) => new(1, null, 0, Readings.Over, [db], [db]);
        Assert.Equal("Objects egg shaker: 22 dB over full scale, limited", Readings.SayOver("Objects egg shaker", Over(21.6f)));
        Assert.Equal("Pad: 0.4 dB over full scale, limited", Readings.SayOver("Pad", Over(0.43f)));
        Assert.Equal("Pad: 3.0 dB over full scale, not limited", Readings.SayOver("Pad", Over(3f), limited: false));
    }

    [Fact]
    public void AReadingIsSaidInItsOwnTerms()
    {
        Assert.Equal("-6.0 dB", Readings.Decibels(0.5f));
        Assert.Equal("silence", Readings.Decibels(0));
        Assert.Equal("not finite", Readings.Decibels(null));
        Assert.Equal("C sharp 4 minus 3 cents", Readings.NoteName(-8.03f));
        Assert.Equal("C-1", Readings.NoteName(-69));
        Assert.Equal("0.7071", Readings.Number(0.70710678f));
        Assert.Equal("123457", Readings.Number(123456.7f));
        Assert.Equal("from -1 to 0.5",
            Readings.Value(new Reading(1, null, 0, "range", [-1, 0.5f], [-1, 0.5f])));
        Assert.Equal("left 0.25, right not finite",
            Readings.Value(new Reading(1, null, 0, "value", [0.25f], [null])));
    }
}

/// <summary>Samples: a missing one is found and sent, or said missing once;
/// a decoded file goes as its channels in turn; the sample folder gives
/// paths within it; a WAV's smpl chunk gives its root and loop.</summary>
public sealed class SampleTests
{
    private sealed class FakeLink : ILink
    {
        public Queue<LinkEvent> Heard { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<FromController> Sent { get; } = new();
        public bool TryRead(out LinkEvent? item) => Heard.TryDequeue(out item);
        public bool Send(int connection, FromController message) { Sent.Enqueue(message); return true; }
        public void Dispose() { }
    }

    private static Hello Hello() =>
        new(Framing.Version, "CalmSynth", "0.1.0", "a", "Drums", [new Kind("sampler", "sampler", ["oscillators"], "A sampler.")]);

    private static PatchMessage WithSample(SampleValue sample) => new(0, new Patch(null, 0,
        [
            new Module(0, "output", "output", "", true, false, Voicing.Global, true,
                [new Input("audio", true, true, 0, "", 0, true, Combines.Adds)], [], []),
            new Module(1, "sampler 1", "sampler", "", false, false, Voicing.PerVoice, false,
                [new Input("pitch", true, false, 0, "semitones", 1, true, Combines.Adds)], [new Output("audio", true, true, -1, 1)],
                [new Setting("sample", sample)]),
        ],
        [new Connection(0, new End(1, 0), new End(0, 0), false, Combines.Adds)]));

    [Fact]
    public void AMissingSampleAtItsPathIsDecodedAndSentKeepingItsSettings()
    {
        var file = Path.GetTempFileName();
        try
        {
            var link = new FakeLink();
            // Two frames of stereo, interleaved: left 1 and 2, right -1 and -2.
            var decoded = new Srui.Audio.DecodedAudio([1, -1, 2, -2], 2, 44_100);
            using var ui = new ShellTestUi(CalmSynthProgram.Create(() => link, decode: _ => decoded));
            ui.Spawn(CalmSynthProgram.ProgramName);
            link.Heard.Enqueue(new LinkEvent.Arrived(1, Hello()));
            link.Heard.Enqueue(new LinkEvent.Patched(1, WithSample(new SampleValue("kick.wav", true, Absolute: file, Relative: @"Drums\kick.wav"))));
            ui.Wait(50);
            ui.Until(() => link.Sent.Any(m => m is Request { Command: SupplySample }), "the sample sent");
            var supply = Assert.IsType<SupplySample>(link.Sent.OfType<Request>().Single().Command);
            Assert.Equal((1u, false, 44_100.0, 2u), (supply.Module, supply.Fresh, supply.Rate, supply.Channels));
            var floats = new float[4];
            Buffer.BlockCopy(Convert.FromBase64String(supply.Data), 0, floats, 0, 16);
            Assert.Equal([1f, 2f, -1f, -2f], floats);
            Assert.Equal(Path.GetFileName(file), supply.Name);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>The controller over a folder with kick.wav in it, where
    /// sample dialogs open, with one sampler that has no sample yet and
    /// the cursor on its sample.</summary>
    private static (ShellTestUi, FakeLink) OnTheSample(IndexSandbox sandbox, Func<string, Srui.Audio.DecodedAudio> decode)
    {
        sandbox.File("kick.wav", "x");
        var link = new FakeLink();
        var ui = new ShellTestUi(null, sandbox.Drives, CalmSynthProgram.Create(() => link, sandbox.Index, decode: decode));
        var settings = ui.Shell.Settings.Get("calmsynth", CalmSynthJsonContext.Default.CalmSynthSettings);
        settings.SampleOpenFolder = sandbox.Root;
        settings.SampleFolder = sandbox.Root;
        ui.Spawn(CalmSynthProgram.ProgramName);
        link.Heard.Enqueue(new LinkEvent.Arrived(1, Hello()));
        link.Heard.Enqueue(new LinkEvent.Patched(1, WithSample(new SampleValue("none", false))));
        ui.Wait(50);
        // The sample folder goes to the plugin as it arrives, for the host's parameters.
        var folders = Assert.IsType<SetFolders>(Assert.IsType<Request>(Assert.Single(link.Sent)).Command);
        Assert.Equal((null, sandbox.Root), (folders.Wavetables, folders.Samples));
        link.Sent.Clear();
        ui.Press("tab");
        ui.Press("right");
        ui.Press("end");
        ui.Press("up");
        ui.Expect("sample none");
        return (ui, link);
    }

    [Fact]
    public void AChosenSampleIsReadOnceWhenItHasArrivedAndNotAsNoneOnTheWay()
    {
        using var sandbox = new IndexSandbox();
        var (ui, link) = OnTheSample(sandbox, _ => new Srui.Audio.DecodedAudio([1, -1], 2, 44_100));
        using var _ui = ui;
        ui.Press("enter");
        ui.Press("enter");
        // The dialog has closed and the file is decoding: the tree is not read as it still is.
        ui.ExpectNoSpeech();
        ui.Until(() => link.Sent.Any(m => m is Request { Command: SupplySample }), "the sample sent");
        var request = link.Sent.OfType<Request>().Single();
        Assert.True(Assert.IsType<SupplySample>(request.Command).Fresh);
        link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(request.Id, 1, null, null)));
        link.Heard.Enqueue(new LinkEvent.Patched(1, WithSample(new SampleValue("kick.wav", false)) with { Revision = 1 }));
        ui.Wait(50);
        ui.Expect("Drums tree view sample kick.wav");
    }

    /// <summary>Ctrl+Down and Ctrl+Up on a sample step on and back through its
    /// folder's audio files, by name as a reader counts and round: the name is said
    /// at once, the file decoded and sent as newly chosen, and its line not
    /// read again when it arrives; a second step before the first has come
    /// back counts from the first (Rory, 1 December 2026).</summary>
    [Fact]
    public void ControlArrowsOnASampleStepThroughItsFolder()
    {
        using var sandbox = new IndexSandbox();
        sandbox.File("kick 2.wav", "x");
        sandbox.File("kick 10.flac", "x");
        sandbox.File("notes.txt", "x");
        var (ui, link) = OnTheSample(sandbox, _ => new Srui.Audio.DecodedAudio([1, -1], 2, 44_100));
        using var _ui = ui;
        ulong revision = 0;
        string shown = "none";
        void Arrives(string name)
        {
            ui.Until(() => link.Sent.Any(m => m is Request { Command: SupplySample supply } && supply.Name == name), $"{name} sent");
            var request = link.Sent.OfType<Request>().Last();
            var sent = Assert.IsType<SupplySample>(request.Command);
            Assert.Equal((name, true), (sent.Name, sent.Fresh));
            link.Sent.Clear();
            shown = name;
            revision++;
            link.Heard.Enqueue(new LinkEvent.Replied(1, new Reply(request.Id, revision, null, null)));
            link.Heard.Enqueue(new LinkEvent.Patched(1,
                WithSample(new SampleValue(name, false, Absolute: sandbox.Path(name))) with { Revision = revision }));
            ui.Wait(50);
            ui.ExpectNoSpeech();
        }
        // From no sample, down is the first file and up the last.
        ui.Press("ctrl+down");
        ui.Expect("kick");
        Arrives("kick.wav");
        // Two steps, the second before the first has come back.
        ui.Press("ctrl+down");
        ui.Expect("kick 2");
        ui.Press("ctrl+down");
        ui.Expect("kick 10");
        Arrives("kick 10.flac");
        // Round from the last to the first, and back.
        ui.Press("ctrl+down");
        ui.Expect("kick");
        Arrives("kick.wav");
        ui.Press("ctrl+up");
        ui.Expect("kick 10");
        Arrives("kick 10.flac");
        ui.Press("ctrl+up");
        ui.Expect("kick 2");
        Arrives("kick 2.wav");
    }

    /// <summary>A stepped-to sample that cannot be read says so, and the
    /// next step goes on past it.</summary>
    [Fact]
    public void AStepGoesPastASampleThatCannotBeRead()
    {
        using var sandbox = new IndexSandbox();
        sandbox.File("snare.wav", "x");
        var (ui, link) = OnTheSample(sandbox, path => path.EndsWith("kick.wav", StringComparison.Ordinal)
            ? throw new IOException("unreadable")
            : new Srui.Audio.DecodedAudio([1, -1], 2, 44_100));
        using var _ui = ui;
        ui.Press("ctrl+down");
        ui.Expect("kick");
        ui.UntilHeard(heard => heard.EndsWith("read.", StringComparison.Ordinal), "the failure said");
        ui.Expect("kick.wav could not be read.");
        Assert.Empty(link.Sent);
        ui.Press("ctrl+down");
        ui.Expect("snare");
        ui.Until(() => link.Sent.Any(m => m is Request { Command: SupplySample { Name: "snare.wav" } }), "the sample sent");
    }

    [Fact]
    public void EscapeFromTheOfferOfASampleFolderStillLoadsTheSample()
    {
        using var sandbox = new IndexSandbox();
        var (ui, link) = OnTheSample(sandbox, _ => new Srui.Audio.DecodedAudio([1, -1], 2, 44_100));
        using var _ui = ui;
        ui.Shell.Settings.Get("calmsynth", CalmSynthJsonContext.Default.CalmSynthSettings).SampleFolder = null;
        ui.Press("enter");
        ui.Press("enter");
        ui.Expect($"Sample folder list Use {sandbox.Root}");
        ui.Press("escape");
        ui.ExpectNoSpeech();
        ui.Until(() => link.Sent.Any(m => m is Request { Command: SupplySample }), "the sample sent");
        var supply = Assert.IsType<SupplySample>(link.Sent.OfType<Request>().Single().Command);
        Assert.Null(supply.Relative);
    }

    [Fact]
    public void AChosenSampleThatCannotBeReadSaysSoAndThenWhereThePlayerIs()
    {
        using var sandbox = new IndexSandbox();
        var (ui, link) = OnTheSample(sandbox, _ => throw new IOException("unreadable"));
        using var _ui = ui;
        ui.Press("enter");
        ui.Press("enter");
        ui.ExpectNoSpeech();
        ui.UntilHeard(heard => heard.StartsWith("Drums tree view", StringComparison.Ordinal), "the tree read");
        ui.Expect("kick.wav could not be read.", "Drums tree view sample none");
        Assert.Empty(link.Sent);
    }

    [Fact]
    public void AMissingSampleFoundNowhereIsSaidOnce()
    {
        var link = new FakeLink();
        using var ui = new ShellTestUi(CalmSynthProgram.Create(() => link, decode: _ => throw new InvalidOperationException()));
        ui.Spawn(CalmSynthProgram.ProgramName);
        var lost = new SampleValue("kick.wav", true, Absolute: @"C:\nowhere\kick.wav", Relative: @"Drums\kick.wav");
        link.Heard.Enqueue(new LinkEvent.Arrived(1, Hello()));
        link.Heard.Enqueue(new LinkEvent.Patched(1, WithSample(lost)));
        ui.Wait(50);
        ui.Expect("kick.wav is missing from sampler 1. Press Enter on its sample to find it.");
        link.Heard.Enqueue(new LinkEvent.Patched(1, WithSample(lost) with { Revision = 1 }));
        ui.Wait(50);
        ui.ExpectNoSpeech();
        Assert.Empty(link.Sent);
    }

    [Fact]
    public void ASampleFoundChangedIsSaidOnce()
    {
        var link = new FakeLink();
        using var ui = new ShellTestUi(CalmSynthProgram.Create(() => link, decode: _ => throw new InvalidOperationException()));
        ui.Spawn(CalmSynthProgram.ProgramName);
        var altered = new SampleValue("kick.wav", false, Changed: true);
        link.Heard.Enqueue(new LinkEvent.Arrived(1, Hello()));
        link.Heard.Enqueue(new LinkEvent.Patched(1, WithSample(altered)));
        ui.Wait(50);
        ui.Expect("kick.wav in sampler 1 has changed since the patch was saved.");
        link.Heard.Enqueue(new LinkEvent.Patched(1, WithSample(altered) with { Revision = 1 }));
        ui.Wait(50);
        ui.ExpectNoSpeech();
    }

    /// <summary>The same names as dsp/src/pitch.rs gives, and read back the
    /// same ways.</summary>
    [Fact]
    public void KeysHaveNamesAndNamesGiveKeys()
    {
        Assert.Equal("C 4", KeyNames.Name(60));
        Assert.Equal("A 4", KeyNames.Name(69));
        Assert.Equal("C sharp 5", KeyNames.Name(73));
        Assert.Equal("C -1", KeyNames.Name(0));
        Assert.Equal("G 9", KeyNames.Name(127));
        for (var key = 0; key < 128; key++)
            Assert.Equal((byte)key, KeyNames.FromName(KeyNames.Name(key)));
        foreach (var (name, key) in new[] { ("C#4", 61), ("Db4", 61), ("d flat 4", 61), ("b3", 59), ("Bb3", 58), ("c-1", 0), ("60", 60), (" a 4 ", 69) })
            Assert.Equal((byte)key, KeyNames.FromName(name));
        foreach (var name in new[] { "H4", "C", "G#9", "128", "C 10", "Cb-1", "" })
            Assert.Null(KeyNames.FromName(name));
    }

    [Fact]
    public void APathInTheSampleFolderIsKeptWithinIt()
    {
        var folder = Path.Combine(Path.GetTempPath(), "samples");
        Assert.Equal(Path.Combine("Drums", "kick.wav"), Samples.Relative(Path.Combine(folder, "Drums", "kick.wav"), folder));
        Assert.Null(Samples.Relative(Path.Combine(Path.GetTempPath(), "elsewhere", "kick.wav"), folder));
        Assert.Null(Samples.Relative(@"D:\kick.wav", folder));
        Assert.Null(Samples.Relative(Path.Combine(folder, "kick.wav"), null));
    }

    [Fact]
    public void AWavsSmplChunkGivesItsRootAndLoop()
    {
        var file = Path.GetTempFileName();
        try
        {
            var smpl = new byte[60];
            BinaryPrimitives.WriteUInt32LittleEndian(smpl.AsSpan(12), 36);
            BinaryPrimitives.WriteUInt32LittleEndian(smpl.AsSpan(28), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(smpl.AsSpan(44), 10);
            BinaryPrimitives.WriteUInt32LittleEndian(smpl.AsSpan(48), 89);
            using (var stream = File.Create(file))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write("RIFF"u8);
                writer.Write((uint)(4 + 8 + smpl.Length));
                writer.Write("WAVE"u8);
                writer.Write("smpl"u8);
                writer.Write((uint)smpl.Length);
                writer.Write(smpl);
            }
            var (root, looped) = Samples.Smpl(file, 100);
            Assert.Equal((byte)36, root);
            Assert.Equal([10UL, 90UL], looped);
            Assert.Equal((null, null), Samples.Smpl(file, 50) with { Root = null });
        }
        finally
        {
            File.Delete(file);
        }
    }
}

/// <summary>The safety dialog, Alt+L: its boxes go to every instance at
/// once, and what the limiter caught is kept, said or not.</summary>
public sealed class SafetyTests
{
    private sealed class FakeLink : ILink
    {
        public Queue<LinkEvent> Heard { get; } = new();
        public List<(int Connection, Command Command)> Sent { get; } = [];
        public bool TryRead(out LinkEvent? item) => Heard.TryDequeue(out item);
        public bool Send(int connection, FromController message)
        {
            Sent.Add((connection, ((Request)message).Command));
            return true;
        }
        public void Dispose() { }
    }

    private static PatchMessage Patched(string name) =>
        new(0, new Patch(name, 0,
            [new Module(0, "output", "output", "", true, false, Voicing.Global, true,
                [new Input("audio", true, true, 0, "", 0, true, Combines.Adds)], [], [])],
            []));

    private static Reading Over(float db) => new(0, null, 0, Readings.Over, [db], [db]);

    [Fact]
    public void TheBoxesGoToEveryInstanceAndWhatIsCaughtIsKept()
    {
        var link = new FakeLink();
        using var ui = new ShellTestUi(CalmSynthProgram.Create(() => link));
        ui.Spawn(CalmSynthProgram.ProgramName);
        ui.Expect("CalmSynth");
        link.Heard.Enqueue(new LinkEvent.Arrived(1, new Hello(Framing.Version, "CalmSynth", "0.1.0", "a", "Bass", [])));
        link.Heard.Enqueue(new LinkEvent.Patched(1, Patched("Bass")));
        link.Heard.Enqueue(new LinkEvent.Arrived(2, new Hello(Framing.Version, "CalmSynth", "0.1.0", "b", "Pad", [])));
        link.Heard.Enqueue(new LinkEvent.Patched(2, Patched("Pad")));
        ui.Wait(50);
        // The plugin's own defaults are not sent.
        Assert.DoesNotContain(link.Sent, sent => sent.Command is SetSafety);
        link.Heard.Enqueue(new LinkEvent.Read(2, Over(21.6f)));
        ui.Wait(50);
        ui.Expect("Pad: 22 dB over full scale, limited");
        ui.Press("tab");
        ui.Spoken();
        ui.Press("alt+l");
        ui.Expect("Safety Silence warnings check box not checked");
        // Silenced: not said, but kept.
        ui.Press("space");
        ui.Spoken();
        Assert.DoesNotContain(link.Sent, sent => sent.Command is SetSafety);
        // The limiter off, to both instances.
        ui.Press("tab");
        ui.Press("space");
        ui.Spoken();
        Assert.Equal([(1, new SetSafety(false, Tone.Off)), (2, new SetSafety(false, Tone.Off))],
            link.Sent.Where(sent => sent.Command is SetSafety).ToList());
        link.Sent.Clear();
        // The tone, in the main output, then on its own.
        ui.Press("tab");
        ui.Press("space");
        ui.Spoken();
        Assert.Equal(new SetSafety(false, Tone.Main), link.Sent[^1].Command);
        ui.Press("tab");
        ui.Press("space");
        ui.Spoken();
        Assert.Equal(new SetSafety(false, Tone.Own), link.Sent[^1].Command);
        link.Heard.Enqueue(new LinkEvent.Read(1, Over(3f)));
        ui.Wait(50);
        ui.ExpectNoSpeech();
        ui.Press("tab");
        Assert.Matches(@"^Caught list \d\d:\d\d:\d\d, Bass: 3\.0 dB over full scale, not limited$", Assert.Single(ui.Spoken()));
        ui.Press("down");
        Assert.Matches(@"^\d\d:\d\d:\d\d, Pad: 22 dB over full scale, limited$", Assert.Single(ui.Spoken()));
        ui.Press("tab");
        ui.Press("enter");
        ui.Expect("History cleared.");
        ui.Press("shift+tab");
        ui.Expect("Caught list Nothing caught");
        // Kept between runs: a new instance is told at once.
        link.Heard.Enqueue(new LinkEvent.Arrived(3, new Hello(Framing.Version, "CalmSynth", "0.1.0", "c", "Lead", [])));
        ui.Wait(50);
        Assert.Contains((3, new SetSafety(false, Tone.Own)), link.Sent);
    }
}

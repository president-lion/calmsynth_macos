using Lightspeed.Core;
using Lightspeed.Files;
using Srui;

namespace Lightspeed.CalmSynth;

/// <summary>The controller built into another program (Rory, 9 December
/// 2026, for Music Editor, which has an instance of CalmSynth on every
/// track): the same patch trees with the same commands, shown where that
/// program chooses and not one beside the next in a window of their own.
///
/// The program references this assembly and carries its own copy, with
/// the plugin and command line that travel with it, so the trees and
/// the instances they show always speak one protocol. It listens on a
/// socket of its own, which the program's instances are told of by the
/// environment (<see cref="SocketVariable"/>,
/// <see cref="InstanceVariable"/>; docs/plugin/clap.md, section 8), so
/// none of them reaches the controller proper, and none of the
/// controller's reach here. Clients such as the command line are not
/// served.</summary>
public sealed class EmbeddedController
{
    /// <summary>The environment variable naming the socket an instance
    /// about to be made is to connect to.</summary>
    public const string SocketVariable = "CALMSYNTH_CONTROLLER";

    /// <summary>The environment variable naming the instance about to be
    /// made, which <see cref="Show"/> and the rest then know it by.</summary>
    public const string InstanceVariable = "CALMSYNTH_INSTANCE";

    private readonly CalmSynthProgram.Instance _instance;

    /// <summary>Where this controller listens.</summary>
    public string SocketPath { get; }

    /// <summary>Listens at once, for as long as the program's instance
    /// is open. Its settings are a document of the program's own, named
    /// by <paramref name="settingsKey"/>: the controller proper keeps
    /// its own, in a type of its own assembly.</summary>
    public EmbeddedController(ProgramContext context, FileIndexService? index, string socketPath, string settingsKey)
    {
        SocketPath = socketPath;
        _instance = new CalmSynthProgram.Instance(
            context, new Link(socketPath), index, clients: null, Srui.Audio.Sound.Decode, embedded: true,
            settings: () => Settings(context.Shell, settingsKey));
        context.Hosted.Closed += () =>
        {
            // The shell drops a program's own settings document when the
            // program is reloaded; this one is the program's too, under a
            // key the shell does not know to drop, and is dropped here. Left
            // in the shell's cache it would be an object of this assembly
            // handed to the next one, which cannot use it, and would keep
            // this assembly from being unloaded.
            context.Shell.Settings.Evict(settingsKey);
            try
            {
                File.Delete(socketPath);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        };
    }

    /// <summary>The settings document. One left in the shell's cache by an
    /// assembly since replaced, as after a crash that skipped the
    /// closing, is of that assembly's type and cannot be cast to this
    /// one's: it is dropped, which writes it out, and read again.</summary>
    private static CalmSynthSettings Settings(Shell shell, string key)
    {
        try
        {
            return shell.Settings.Get(key, CalmSynthJsonContext.Default.CalmSynthSettings);
        }
        catch (InvalidCastException)
        {
            shell.Settings.Evict(key);
            return shell.Settings.Get(key, CalmSynthJsonContext.Default.CalmSynthSettings);
        }
    }

    /// <summary>The plugin that travels with this assembly, which is the
    /// one these trees speak to; null where the build carried none.</summary>
    public static string? PluginPath
    {
        get
        {
            var folder = Path.GetDirectoryName(typeof(EmbeddedController).Assembly.Location) ?? "";
            var plugin = Path.Combine(folder, "clap", "CalmSynth.clap");
            // A file on Windows; on the Mac a bundle, which is a folder.
            return File.Exists(plugin) || Directory.Exists(plugin) ? plugin : null;
        }
    }

    /// <summary>Tells the instance about to be made where to connect and
    /// what it is called. Call just before making it; an instance reads
    /// both as it is made and first activated.</summary>
    public void Expect(string instance)
    {
        SetForThePlugin(SocketVariable, SocketPath);
        SetForThePlugin(InstanceVariable, instance);
    }

    /// <summary>Sets a variable where the plugin, native code in this
    /// process, reads it. On Windows .NET sets the process's own
    /// environment; elsewhere it keeps a copy of its own that native code
    /// never sees, so libc's is set too (found on the Mac, 8 December
    /// 2026: Music Editor's instances connected to the standalone
    /// controller instead).</summary>
    private static void SetForThePlugin(string name, string value)
    {
        Environment.SetEnvironmentVariable(name, value);
        if (!OperatingSystem.IsWindows())
            setenv(name, value, 1);
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int setenv(string name, string value, int overwrite);

    /// <summary>Whether an instance of that name has connected.</summary>
    public bool Has(string instance) => _instance.Has(instance);

    /// <summary>Puts the instance's patch tree in a container, taking it
    /// from wherever it was, its cursor kept; null where it has not
    /// connected.</summary>
    public Widget? Show(string instance, IWidgetContainer parent, string name) => _instance.Show(instance, parent, name);

    /// <summary>Takes the instance's tree away; it stays connected.</summary>
    public void Hide(string instance) => _instance.Hide(instance);

    /// <summary>The name of the host's parameter the cursor of the
    /// instance's tree is on, as the plugin names it to its host,
    /// "ladder1 cutoff"; null on a line that is not one a host can set.
    /// A program finds the parameter among the plugin's by this name,
    /// to automate what the player is on.</summary>
    public string? Parameter(string instance) => _instance.Parameter(instance);

    /// <summary>Whether the player is in one of the instance's trees.</summary>
    public bool Focused(string instance) => _instance.Focused(instance);

    /// <summary>What last went wrong with listening, if anything.</summary>
    public string? Trouble => _instance.Trouble;
}

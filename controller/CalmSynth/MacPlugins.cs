using System.Security.Cryptography;

namespace Lightspeed.CalmSynth;

/// <summary>
/// The Mac's counterpart of <see cref="PluginLink"/>. A CalmSynth package
/// built on the Mac carries the plugin as three bundles beside the
/// controller - <c>clap/CalmSynth.clap</c>, <c>vst3/CalmSynth.vst3</c> and
/// <c>components/CalmSynth.component</c> (build-mac.sh makes them) - and
/// each is copied where hosts look for its kind, in
/// <c>~/Library/Audio/Plug-Ins</c>: CLAP, VST3 and Components.
///
/// Copied, not linked: macOS's Audio Unit registrar does not register a
/// component reached through a symbolic link (tried 8 December 2026), so
/// none is linked, and all three follow the install the same way. A copy
/// is replaced when the install's differs from it - an update, or a
/// rollback - so the plugin and the controller speak the same protocol.
/// Replacing one is safe while a host has it loaded: the host keeps the
/// files it opened. A bundle of the same name that is not CalmSynth's is
/// left alone, and the reason said.
/// </summary>
internal static class MacPlugins
{
    /// <summary>One kind: the folder in the package, the bundle's name,
    /// and the folder in Plug-Ins it is copied to.</summary>
    public sealed record Kind(string Folder, string Bundle, string PlugInsFolder);

    public static readonly IReadOnlyList<Kind> Kinds =
    [
        new("clap", "CalmSynth.clap", "CLAP"),
        new("vst3", "CalmSynth.vst3", "VST3"),
        new("components", "CalmSynth.component", "Components"),
    ];

    /// <summary>What every CalmSynth bundle's Info.plist names it as.</summary>
    public const string BundleIdentifier = "com.calmcomputers.calmsynth";

    /// <summary>The user's Plug-Ins folder.</summary>
    public static string PlugInsFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Audio", "Plug-Ins");

    /// <summary>Copies <paramref name="installDirectory"/>'s bundles into
    /// <paramref name="plugInsFolder"/>, if it is an install under
    /// <paramref name="programsRoot"/>: a controller run from a build
    /// folder, as the tests are, leaves Plug-Ins alone. Returns what the
    /// user should hear when one could not be copied, and null otherwise,
    /// including when there was nothing to do.</summary>
    public static string? Put(string programsRoot, string installDirectory, string plugInsFolder)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(programsRoot)) + Path.DirectorySeparatorChar;
        var install = Path.GetFullPath(installDirectory);
        if (!install.StartsWith(root, StringComparison.Ordinal))
            return null;
        foreach (var kind in Kinds)
        {
            var source = Path.Combine(install, kind.Folder, kind.Bundle);
            if (!Directory.Exists(source))
                continue;
            var destination = Path.Combine(plugInsFolder, kind.PlugInsFolder, kind.Bundle);
            try
            {
                var existing = new DirectoryInfo(destination);
                if (existing.LinkTarget is not null)
                    existing.Delete();
                else if (existing.Exists)
                {
                    if (!IsCalmSynth(destination))
                        return $"CalmSynth's plugin was not put in {kind.PlugInsFolder}: {destination} is not CalmSynth's.";
                    if (SameBundle(source, destination))
                        continue;
                    Directory.Delete(destination, recursive: true);
                }
                else if (File.Exists(destination))
                    return $"CalmSynth's plugin was not put in {kind.PlugInsFolder}: {destination} is a file.";
                // Copied beside and moved in, so a host scanning the folder
                // never finds half a bundle under the real name.
                var staging = destination + ".copying";
                if (Directory.Exists(staging))
                    Directory.Delete(staging, recursive: true);
                CopyTree(source, staging);
                Directory.Move(staging, destination);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return $"CalmSynth's plugin was not put in {kind.PlugInsFolder}: {e.Message}";
            }
        }
        return null;
    }

    /// <summary>Whether the bundle at <paramref name="bundle"/> is one of
    /// CalmSynth's, by its Info.plist.</summary>
    public static bool IsCalmSynth(string bundle)
    {
        var plist = Path.Combine(bundle, "Contents", "Info.plist");
        return File.Exists(plist) && File.ReadAllText(plist).Contains(BundleIdentifier, StringComparison.Ordinal);
    }

    /// <summary>Whether two bundles hold the same files with the same
    /// bytes.</summary>
    public static bool SameBundle(string a, string b)
    {
        static Dictionary<string, string> Files(string root) => Directory
            .EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(file => Path.GetRelativePath(root, file), file =>
            {
                using var stream = File.OpenRead(file);
                return Convert.ToHexString(SHA256.HashData(stream));
            }, StringComparer.Ordinal);
        var (left, right) = (Files(a), Files(b));
        return left.Count == right.Count
            && left.All(pair => right.TryGetValue(pair.Key, out var hash) && hash == pair.Value);
    }

    /// <summary>Copies a folder and everything in it, keeping each file's
    /// mode, so the bundle's binary stays executable.</summary>
    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            File.Copy(file, target, overwrite: true);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(target, File.GetUnixFileMode(file));
        }
    }
}

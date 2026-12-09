namespace CalmSynth.Tests;

/// <summary>The tests' paths are written as Windows paths; elsewhere
/// they are the same path in the platform's own form, as the player's
/// would be: C:\Patches\Other.calmsynth is /Patches/Other.calmsynth.</summary>
internal static class TestPaths
{
    public static string Native(string windowsPath) => OperatingSystem.IsWindows()
        ? windowsPath
        : windowsPath.Length > 2 && windowsPath[1] == ':'
            ? windowsPath[2..].Replace('\\', '/')
            : windowsPath.Replace('\\', '/');
}

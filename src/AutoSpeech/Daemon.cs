namespace AutoSpeech;

/// <summary>The always-on audio host (coordinator-owned). Filled in by the core work; this skeleton
/// exists so peer files compile against <see cref="Log"/> and <see cref="Run"/>.</summary>
public static partial class Daemon
{
    public static void Log(string line) => Files.AppendLog(Paths.DaemonLog, line);

    public static int Run(string[] args)
    {
        Console.Error.WriteLine("auto-speech daemon: not built yet");
        return 1;
    }
}

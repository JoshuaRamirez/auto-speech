namespace AutoSpeech.Tests;

/// <summary>Every test class that touches auto-speech paths joins this collection, so the
/// process-wide AUTO_SPEECH_* variables are never changed by two tests at once.</summary>
[CollectionDefinition(FeaturesTestEnv.Collection, DisableParallelization = true)]
public sealed class FeaturesEnvCollection
{
}

/// <summary>A private, throwaway home, runtime, state and config folder for one test.
/// Points every AUTO_SPEECH_* path variable at it and puts the old values back on Dispose,
/// so no test ever reads or writes the live ~/.config/auto-speech or ~/.local/state/auto-speech.</summary>
public sealed class FeaturesTestEnv : IDisposable
{
    public const string Collection = "AutoSpeechFeaturesEnv";

    static readonly string[] Names =
    [
        "AUTO_SPEECH_HOME",
        "AUTO_SPEECH_TMP_ROOT",
        "AUTO_SPEECH_STATE_DIR",
        "AUTO_SPEECH_CONFIG_DIR",
        "AUTO_SPEECH_SOCKET",
        ChromeTabs.ChromeDirEnv,
    ];

    readonly Dictionary<string, string?> saved = [];

    public string Root { get; }
    public string Home => Path.Combine(Root, "home");
    public string Runtime => Path.Combine(Root, "run");
    public string State => Path.Combine(Root, "state");
    public string Config => Path.Combine(Root, "config");

    public FeaturesTestEnv()
    {
        // Short root: Unix socket paths must stay under 104 bytes on macOS.
        Root = Path.Combine("/tmp", "asf-" + Guid.NewGuid().ToString("N")[..10]);
        foreach (var dir in new[] { Home, Runtime, State, Config }) Directory.CreateDirectory(dir);
        foreach (var name in Names) saved[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_HOME", Home);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_TMP_ROOT", Runtime);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_STATE_DIR", State);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_CONFIG_DIR", Config);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_SOCKET", Path.Combine(Runtime, "d.sock"));
        // A live yield check must never read the real Chrome profile (nor bump ChromeTabs.Reads under another test).
        Environment.SetEnvironmentVariable(ChromeTabs.ChromeDirEnv, Path.Combine(Root, "chrome"));
    }

    public void Dispose()
    {
        foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value);
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

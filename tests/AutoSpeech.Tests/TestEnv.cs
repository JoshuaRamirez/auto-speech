namespace AutoSpeech.Tests;

/// <summary>Tests that change process environment variables run one at a time.</summary>
[CollectionDefinition("env", DisableParallelization = true)]
public sealed class EnvCollection;

/// <summary>Points AUTO_SPEECH_TMP_ROOT and AUTO_SPEECH_HOME at a fresh temp folder for one test and
/// restores the previous values (and deletes the folder) when disposed.</summary>
public sealed class TestEnv : IDisposable
{
    static readonly string[] Vars =
        ["AUTO_SPEECH_TMP_ROOT", "AUTO_SPEECH_HOME", "AUTO_SPEECH_STATE_DIR", "AUTO_SPEECH_CONFIG_DIR", "AUTO_SPEECH_SOCKET"];

    readonly Dictionary<string, string?> saved = new();

    public string Root { get; }

    public TestEnv()
    {
        Root = Path.Combine(Path.GetTempPath(), "auto-speech-tests-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Root);
        foreach (var v in Vars) saved[v] = Environment.GetEnvironmentVariable(v);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_STATE_DIR", null);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_CONFIG_DIR", null);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_SOCKET", null);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_TMP_ROOT", Path.Combine(Root, "tmp"));
        Environment.SetEnvironmentVariable("AUTO_SPEECH_HOME", Path.Combine(Root, "home"));
    }

    public string PathIn(string name) => Path.Combine(Root, name);

    public void Dispose()
    {
        foreach (var (k, v) in saved) Environment.SetEnvironmentVariable(k, v);
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

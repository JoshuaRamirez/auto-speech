using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

/// <summary>A private home and runtime folder for one test, with a fake daemon transport that records
/// every request and answers from <see cref="Reply"/>. Restores the environment and the seams on Dispose.
/// Every test class that uses it belongs to [Collection("env")], so env-touching tests never run in parallel.</summary>
public sealed class CliTestEnv : IDisposable
{
    static readonly string[] Vars =
    [
        "AUTO_SPEECH_HOME",
        "AUTO_SPEECH_TMP_ROOT",
        "AUTO_SPEECH_SOCKET",
        "AUTO_SPEECH_CONFIG_DIR",
        "AUTO_SPEECH_STATE_DIR",
        "CLAUDE_CODE_SESSION_ID",
        "CLAUDE_SESSION_ID",
        "AUTO_SPEECH_SUPPRESS_HOOKS",
        "AUTO_SPEECH_AUTOPLAY_MODE",
        "AUTO_SPEECH_AUTOPLAY_CONFIG",
        "AUTO_SPEECH_STYLE_SKILL",
        "AUTO_SPEECH_STYLE_FILE",
        "AUTO_SPEECH_SKILL_DIRS",
        "CLAUDE_CONFIG_DIR",
    ];

    readonly Dictionary<string, string?> _saved = new();
    readonly Func<JsonObject, JsonObject?>? _savedTransport;
    readonly Func<JsonObject, JsonObject?>? _savedSend;

    public string Root { get; }
    public string Home { get; }
    public string RunDir { get; }

    /// <summary>Every request sent through the fake transport, in order (deep copies).</summary>
    public List<JsonObject> Requests { get; } = [];

    /// <summary>The canned reply for each request; null stands for "daemon down". Default {"status":"ok"}.</summary>
    public Func<JsonObject, JsonObject?> Reply { get; set; } = _ => new JsonObject { ["status"] = "ok" };

    public CliTestEnv()
    {
        foreach (var v in Vars) _saved[v] = Environment.GetEnvironmentVariable(v);
        _savedTransport = SocketClient.Transport;
        _savedSend = Hooks.Send;

        Root = Path.Combine(Path.GetTempPath(), "as-" + Guid.NewGuid().ToString("N")[..10]);
        Home = Path.Combine(Root, "home");
        RunDir = Path.Combine(Root, "run");
        Directory.CreateDirectory(Home);
        Directory.CreateDirectory(RunDir);

        foreach (var v in Vars) Environment.SetEnvironmentVariable(v, null);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_HOME", Home);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_TMP_ROOT", RunDir);
        // A socket nobody listens on: anything that slips past the seams fails fast instead of
        // reaching the live daemon.
        Environment.SetEnvironmentVariable("AUTO_SPEECH_SOCKET", Path.Combine(RunDir, "none.sock"));

        SocketClient.Transport = Record;
        Hooks.Send = Record;
    }

    /// <summary>Make the fake daemon answer every request with this JSON (or null for "down").</summary>
    public void ReplyWith(string? json) =>
        Reply = _ => json is null ? null : JsonNode.Parse(json)!.AsObject();

    public JsonObject? Record(JsonObject request)
    {
        Requests.Add(request.DeepClone().AsObject());
        return Reply(request);
    }

    public static void SetVar(string name, string? value) => Environment.SetEnvironmentVariable(name, value);

    public void Mute() => Touch(Paths.MuteFile);

    public void EnrollAutoplay(string sessionId) => Touch(Path.Combine(Paths.AutoplayEnabledDir, sessionId));

    public void EnrollNarrate(string sessionId) => Touch(Path.Combine(Paths.NarrateSessionsDir, sessionId));

    public void SetSolo(string sessionId)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Paths.AutoplaySoloFile)!);
        File.WriteAllText(Paths.AutoplaySoloFile, sessionId + "\n");
    }

    public static void Touch(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
    }

    /// <summary>Requests whose action is <paramref name="action"/>.</summary>
    public List<JsonObject> Sent(string action) =>
        Requests.Where(r => r["action"]?.GetValue<string>() == action).ToList();

    public void Dispose()
    {
        SocketClient.Transport = _savedTransport;
        Hooks.Send = _savedSend;
        foreach (var (name, value) in _saved) Environment.SetEnvironmentVariable(name, value);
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

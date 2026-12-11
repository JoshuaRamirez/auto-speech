namespace AutoSpeech;

/// <summary>Every file and folder auto-speech reads or writes, in one place.
/// AUTO_SPEECH_TMP_ROOT moves the runtime state (socket, pid, logs, and the state folder) so a test
/// or a development daemon never touches the live one. AUTO_SPEECH_HOME moves the home folder
/// (config, ~/.claude markers) for tests.</summary>
public static class Paths
{
    public static string Home =>
        Env("AUTO_SPEECH_HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Runtime folder for the socket, pid file, daemon log and synth scratch (default /tmp).</summary>
    public static string RuntimeDir => Env("AUTO_SPEECH_TMP_ROOT") ?? "/tmp";

    public static bool IsPrivateRuntime => Env("AUTO_SPEECH_TMP_ROOT") is not null;

    public static string Socket => Env("AUTO_SPEECH_SOCKET") ?? Path.Combine(RuntimeDir, "auto-speech-daemon.sock");
    public static string PidFile => Path.Combine(RuntimeDir, "auto-speech-narrator-daemon.pid");
    public static string DaemonLog => Path.Combine(RuntimeDir, "auto-speech-narrator-daemon.log");
    public static string SynthDir => Path.Combine(RuntimeDir, "auto-speech-synth");

    /// <summary>Durable state: lines.json, missed.json, history/. In a private runtime it lives under it.</summary>
    public static string StateDir =>
        Env("AUTO_SPEECH_STATE_DIR")
        ?? (IsPrivateRuntime ? Path.Combine(RuntimeDir, "state") : Path.Combine(Home, ".local", "state", "auto-speech"));

    public static string LinesFile => Path.Combine(StateDir, "lines.json");
    public static string MissedFile => Path.Combine(StateDir, "missed.json");
    public static string HistoryDir => Path.Combine(StateDir, "history");
    public static string MeetingFile => Path.Combine(StateDir, "meeting.json");
    public static string SpeakerStateFile => Path.Combine(StateDir, "speaker-last.json");

    public static string ConfigDir => Env("AUTO_SPEECH_CONFIG_DIR") ?? Path.Combine(Home, ".config", "auto-speech");
    public static string ConfigFile(string name) => Path.Combine(ConfigDir, name);

    public static string ClaudeDir => Path.Combine(Home, ".claude");
    public static string MuteFile => Path.Combine(ClaudeDir, "auto-speech.disabled");
    public static string AutoplayEnabledDir => Path.Combine(ClaudeDir, "auto-speech-autoplay-enabled");
    public static string NarrateSessionsDir => Path.Combine(ClaudeDir, "auto-speech-narrate-sessions");
    public static string AutoplaySoloFile => Path.Combine(ClaudeDir, "auto-speech-autoplay-solo");

    public static bool Muted => File.Exists(MuteFile);

    /// <summary>The daemon's in-flight record: the line playing (with how much was heard) and every queued line, kept
    /// current while it runs and final at a clean stop, so the next daemon re-queues them.</summary>
    public static string InflightFile => Path.Combine(StateDir, "inflight.json");

    public static string? Env(string name)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    }

    public static string? EnvSessionId() => Env("CLAUDE_CODE_SESSION_ID") ?? Env("CLAUDE_SESSION_ID");

    public static string Expand(string path) =>
        path.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(Home, path[2..]) : path;
}

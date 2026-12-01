using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoSpeech;

/// <summary>The <c>autoplay</c> and <c>narrate</c> verbs and the marker files behind them.
/// Autoplay is opt-in per session (a file named after the session id under
/// <see cref="Paths.AutoplayEnabledDir"/>); the solo spotlight narrows it to one session;
/// the global mute file overrides both. Narration is opt-in the same way under
/// <see cref="Paths.NarrateSessionsDir"/>.</summary>
public static class ConfigCommands
{
    public const string LaunchdLabel = "dev.auto-speech.narrator";
    public const int DefaultQuietTimeoutSeconds = 300;

    static readonly string[] ValueFlags = ["--session-id", "--timeout"];

    // ---------------------------------------------------------------- autoplay

    public static int Autoplay(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var words = Positionals(args);
        var action = words.Count > 0 ? words[0].ToLowerInvariant() : null;
        var sid = SessionIdFrom(args);
        switch (action)
        {
            case null:
                stderr.WriteLine("autoplay: action required (on | off | status | mode | scope)");
                return CliDispatch.ExitInvalidInput;
            case "on":
                return AutoplayOn(sid, stdout, stderr);
            case "off":
                return AutoplayOff(sid, stdout);
            case "status":
                stdout.WriteLine(EnrollmentStatus(sid));
                stdout.WriteLine(ScopeStatus(sid));
                return CliDispatch.ExitOk;
            case "mode":
                return AutoplayModeCommand(words.Count > 1 ? words[1] : null, stdout, stderr);
            case "scope":
                return AutoplayScope(words.Count > 1 ? words[1] : null, sid, stdout, stderr);
            default:
                stderr.WriteLine($"autoplay: unknown action {words[0]}");
                return CliDispatch.ExitInvalidInput;
        }
    }

    public static int AutoplayOn(string? sid, TextWriter stdout, TextWriter stderr)
    {
        if (sid is null)
        {
            stderr.WriteLine("autoplay on: no session ID provided to enroll");
            return CliDispatch.ExitFailure;
        }
        if (!ValidSessionId(sid))
        {
            stderr.WriteLine($"autoplay on: not a usable session id: {sid}");
            return CliDispatch.ExitInvalidInput;
        }
        TryDelete(Paths.MuteFile);
        Enroll(sid);
        stdout.WriteLine($"autoplay enabled for session {sid}");
        return CliDispatch.ExitOk;
    }

    public static int AutoplayOff(string? sid, TextWriter stdout)
    {
        if (sid is not null)
        {
            Withdraw(sid);
            stdout.WriteLine($"autoplay disabled for session {sid}");
            return CliDispatch.ExitOk;
        }
        Touch(Paths.MuteFile);
        stdout.WriteLine("no session id — set global mute marker instead (~/.claude/auto-speech.disabled)");
        return CliDispatch.ExitOk;
    }

    public static int AutoplayModeCommand(string? value, TextWriter stdout, TextWriter stderr)
    {
        var file = Paths.ConfigFile("autoplay.toml");
        if (string.IsNullOrWhiteSpace(value))
        {
            var (mode, size) = AutoplayMode();
            var shown = File.Exists(file) ? file : "None";
            stdout.WriteLine($"mode={mode} summary_size={size} config_path={shown}");
            return CliDispatch.ExitOk;
        }
        string newMode, newSize;
        switch (value.Trim().ToLowerInvariant())
        {
            case "raw" or "bypass":
                (newMode, newSize) = ("raw", "small");
                break;
            case "verbatim":
                (newMode, newSize) = ("verbatim", "small");
                break;
            case var s when s is "small" or "medium" or "large":
                (newMode, newSize) = ("summary", s);
                break;
            default:
                stderr.WriteLine($"autoplay-mode: unknown value {value} (expected raw | verbatim | small | medium | large)");
                return CliDispatch.ExitInvalidInput;
        }
        Files.WriteAtomic(file, $"[autoplay]\nmode = \"{newMode}\"\nsummary_size = \"{newSize}\"\n");
        stdout.WriteLine($"wrote {file}: mode={newMode} summary_size={newSize}");
        return CliDispatch.ExitOk;
    }

    public static int AutoplayScope(string? value, string? sid, TextWriter stdout, TextWriter stderr)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            stdout.WriteLine(ScopeStatus(sid));
            return CliDispatch.ExitOk;
        }
        switch (value.Trim().ToLowerInvariant())
        {
            case "all":
                TryDelete(Paths.AutoplaySoloFile);
                stdout.WriteLine("autoplay scope: ALL — every enrolled session reads (default)");
                return CliDispatch.ExitOk;
            case "solo" or "this" or "one" or "only":
                if (sid is null || !ValidSessionId(sid))
                {
                    stderr.WriteLine("scope solo requires a session id");
                    return CliDispatch.ExitFailure;
                }
                Files.WriteAtomic(Paths.AutoplaySoloFile, sid);
                Enroll(sid);
                stdout.WriteLine($"autoplay scope: SOLO — only THIS session reads (spotlight={sid})");
                return CliDispatch.ExitOk;
            default:
                stderr.WriteLine($"scope: unknown value {value} (expected all | solo)");
                return CliDispatch.ExitInvalidInput;
        }
    }

    public static string EnrollmentStatus(string? sid)
    {
        if (IsEnrolled(sid)) return $"autoplay: ON for this session (enrolled: {sid})";
        var count = EnrolledIds().Count;
        var others = count > 0 ? $"; {count} other session(s) enrolled" : "";
        return sid is null
            ? $"autoplay: OFF — no session id to enroll{others}"
            : $"autoplay: OFF for this session (opt-in required){others}";
    }

    public static string ScopeStatus(string? sid)
    {
        var held = SoloSession();
        if (held is null) return "autoplay scope: ALL — every enrolled session reads (default)";
        if (sid is not null && held == sid) return $"autoplay scope: SOLO — only THIS session reads (spotlight={held})";
        return $"autoplay scope: SOLO — only session {held} reads; this session is muted";
    }

    public static List<string> EnrolledIds()
    {
        try
        {
            if (!Directory.Exists(Paths.AutoplayEnabledDir)) return [];
            var ids = Directory.GetFiles(Paths.AutoplayEnabledDir).Select(p => Path.GetFileName(p)).ToList();
            ids.Sort(StringComparer.Ordinal);
            return ids;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // ---------------------------------------------------------------- markers

    /// <summary>A session id is used as a file name, so it must not be able to climb out of its folder.</summary>
    public static bool ValidSessionId(string? sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId)
        && sessionId is not "." and not ".."
        && sessionId.IndexOfAny(['/', '\\', '\0']) < 0;

    public static bool IsEnrolled(string? sessionId) =>
        ValidSessionId(sessionId) && File.Exists(Path.Combine(Paths.AutoplayEnabledDir, sessionId!));

    public static void Enroll(string sessionId)
    {
        if (!ValidSessionId(sessionId)) throw new ArgumentException("enroll requires a usable session id", nameof(sessionId));
        Touch(Path.Combine(Paths.AutoplayEnabledDir, sessionId));
    }

    public static void Withdraw(string sessionId)
    {
        if (ValidSessionId(sessionId)) TryDelete(Path.Combine(Paths.AutoplayEnabledDir, sessionId));
    }

    public static string? SoloSession()
    {
        try
        {
            if (!File.Exists(Paths.AutoplaySoloFile)) return null;
            var text = File.ReadAllText(Paths.AutoplaySoloFile).Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>No spotlight, an unknown session, or the spotlit session itself: allowed.</summary>
    public static bool SessionAllowed(string? sessionId)
    {
        var held = SoloSession();
        return held is null || string.IsNullOrEmpty(sessionId) || sessionId == held;
    }

    public static bool NarrateEnabled(string? sessionId) =>
        ValidSessionId(sessionId) && File.Exists(Path.Combine(Paths.NarrateSessionsDir, sessionId!));

    public static void SetNarrate(string sessionId, bool on)
    {
        if (!ValidSessionId(sessionId)) throw new ArgumentException("narrate requires a usable session id", nameof(sessionId));
        var marker = Path.Combine(Paths.NarrateSessionsDir, sessionId);
        if (on) Touch(marker);
        else TryDelete(marker);
    }

    /// <summary>The end-of-turn speech shape from autoplay.toml: mode raw | verbatim | summary,
    /// size small | medium | large. AUTO_SPEECH_AUTOPLAY_MODE overrides the file's mode.</summary>
    public static (string Mode, string SummarySize) AutoplayMode()
    {
        var doc = Toml.Load(Paths.ConfigFile("autoplay.toml"));
        var rawMode = (Paths.Env("AUTO_SPEECH_AUTOPLAY_MODE") ?? doc.GetString("autoplay", "mode") ?? "summary").Trim().ToLowerInvariant();
        var mode = rawMode switch
        {
            "raw" or "bypass" or "as_is" or "direct" => "raw",
            "verbatim" or "summary" => rawMode,
            _ => "summary",
        };
        var size = (doc.GetString("autoplay", "summary_size") ?? "small").Trim().ToLowerInvariant();
        if (size is not ("small" or "medium" or "large")) size = "small";
        return (mode, size);
    }

    // ---------------------------------------------------------------- narrate

    public static int Narrate(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var words = Positionals(args);
        var action = words.Count > 0 ? words[0].ToLowerInvariant() : null;
        var sid = SessionIdFrom(args);
        switch (action)
        {
            case null:
                stderr.WriteLine("narrate: action required (on | off | status | stop | restart | config)");
                return CliDispatch.ExitInvalidInput;
            case "on":
                return NarrateOn(sid, stdout, stderr);
            case "off":
                return NarrateOff(sid, stdout);
            case "status":
                return NarrateStatus(sid, HasFlag(args, "--json"), stdout);
            case "stop":
                return NarrateStop(stdout);
            case "restart":
                return NarrateRestart(args, stdout, stderr);
            case "config":
                return NarrateConfig(words.Count > 1 ? words[1] : "show", stdout, stderr);
            default:
                stderr.WriteLine($"narrate: unknown action {words[0]}");
                return CliDispatch.ExitInvalidInput;
        }
    }

    public static int NarrateOn(string? sid, TextWriter stdout, TextWriter stderr)
    {
        if (sid is null)
        {
            stderr.WriteLine("narrate on: session ID not set; cannot register session");
            return CliDispatch.ExitFailure;
        }
        if (!ValidSessionId(sid))
        {
            stderr.WriteLine($"narrate on: not a usable session id: {sid}");
            return CliDispatch.ExitInvalidInput;
        }
        SetNarrate(sid, true);
        TryDelete(LegacyNarrateMarker());
        stdout.WriteLine($"narrate on — session {sid}");
        return CliDispatch.ExitOk;
    }

    public static int NarrateOff(string? sid, TextWriter stdout)
    {
        if (sid is not null && ValidSessionId(sid)) SetNarrate(sid, false);
        TryDelete(LegacyNarrateMarker());
        stdout.WriteLine($"narrate off — session {sid ?? "<none>"}");
        return CliDispatch.ExitOk;
    }

    public static int NarrateStatus(string? sid, bool json, TextWriter stdout)
    {
        var on = NarrateEnabled(sid);
        var alive = SocketClient.IsOk(SocketClient.Call(SocketClient.SimpleRequest("ping"), ensureDaemon: false, timeoutMs: 1000));
        var queue = alive ? SocketClient.Call(SocketClient.SimpleRequest("queue"), ensureDaemon: false, timeoutMs: 1500) : null;
        var queued = (queue?["items"] as JsonArray)?.Count ?? 0;
        var playing = IsPlaying(queue);
        if (json)
        {
            var o = new JsonObject
            {
                ["session_id"] = sid,
                ["narrate"] = on,
                ["daemon_alive"] = alive,
                ["queued"] = queued,
                ["playing"] = playing,
            };
            stdout.WriteLine(Files.ToJson(o));
            return CliDispatch.ExitOk;
        }
        stdout.WriteLine($"session: {sid ?? "<none>"}");
        stdout.WriteLine($"narrate: {(on ? "on" : "off")}");
        stdout.WriteLine($"daemon alive: {(alive ? "yes" : "no")}");
        if (alive) stdout.WriteLine($"queued: {queued}; playing: {(playing ? "yes" : "no")}");
        return CliDispatch.ExitOk;
    }

    public static int NarrateStop(TextWriter stdout)
    {
        var reply = SocketClient.Call(SocketClient.SimpleRequest("shutdown"), ensureDaemon: false);
        if (!Paths.IsPrivateRuntime) Client.Run("/bin/launchctl", "kill", "TERM", LaunchdTarget());
        stdout.WriteLine(reply is null ? "narrator daemon: not running" : "narrator daemon: stopped");
        return CliDispatch.ExitOk;
    }

    public static int NarrateRestart(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (HasFlag(args, "--when-quiet"))
        {
            var timeout = ParseTimeout(FlagValue(args, "--timeout"));
            var still = WaitQuiet(timeout);
            if (still is not null)
            {
                stderr.WriteLine($"narrator restart refused: still busy after {timeout:g} s ({still})");
                return CliDispatch.ExitFailure;
            }
        }
        if (!Paths.IsPrivateRuntime)
        {
            Client.Run("/bin/launchctl", "kickstart", "-k", LaunchdTarget());
        }
        else
        {
            SocketClient.Call(SocketClient.SimpleRequest("shutdown"), ensureDaemon: false);
            Client.EnsureDaemon();
        }
        stdout.WriteLine("narrator daemon: restarted");
        return CliDispatch.ExitOk;
    }

    public static double ParseTimeout(string? value) =>
        double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s)
        && double.IsFinite(s) && s >= 0
            ? s
            : DefaultQuietTimeoutSeconds;

    /// <summary>Poll the queue until nothing is queued or playing. Null when quiet (or no daemon
    /// to drain); otherwise what was still busy when the time ran out.</summary>
    public static string? WaitQuiet(double timeoutSeconds)
    {
        var until = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (true)
        {
            var busy = QueueBusy(SocketClient.Call(SocketClient.SimpleRequest("queue"), ensureDaemon: false, timeoutMs: 1500));
            if (busy is null) return null;
            if (DateTime.UtcNow >= until) return busy;
            Thread.Sleep(1000);
        }
    }

    public static string? QueueBusy(JsonObject? queue)
    {
        if (queue is null) return null;
        var items = (queue["items"] as JsonArray)?.Count ?? 0;
        var playing = IsPlaying(queue);
        if (items == 0 && !playing) return null;
        var parts = new List<string>();
        if (playing) parts.Add("a line is playing");
        if (items > 0) parts.Add($"{items} line{(items == 1 ? "" : "s")} queued");
        return string.Join(", ", parts);
    }

    /// <summary>A queue reply's <c>playing</c> is null (or absent) when nothing plays.</summary>
    public static bool IsPlaying(JsonObject? queue) =>
        queue?["playing"] is JsonNode p && p.GetValueKind() != JsonValueKind.Null;

    public static int NarrateConfig(string action, TextWriter stdout, TextWriter stderr)
    {
        var file = Paths.ConfigFile("narrator.toml");
        switch (action.Trim().ToLowerInvariant())
        {
            case "path":
                stdout.WriteLine(file);
                return CliDispatch.ExitOk;
            case "show":
                stdout.WriteLine(File.Exists(file) ? File.ReadAllText(file) : "(defaults)");
                return CliDispatch.ExitOk;
            case "edit":
                return EditConfig(file, stdout, stderr);
            default:
                stderr.WriteLine($"config: unknown action {action} (expected show|edit|path)");
                return CliDispatch.ExitInvalidInput;
        }
    }

    public static int EditConfig(string file, TextWriter stdout, TextWriter stderr)
    {
        try
        {
            if (!File.Exists(file)) Files.WriteAtomic(file, "# auto-speech narrator settings\n");
            var editor = Paths.Env("EDITOR") ?? Paths.Env("VISUAL");
            var psi = editor is null ? new ProcessStartInfo("/usr/bin/open") : new ProcessStartInfo("/bin/sh");
            if (editor is null)
            {
                psi.ArgumentList.Add("-t");
                psi.ArgumentList.Add(file);
            }
            else
            {
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(editor + " \"$1\"");
                psi.ArgumentList.Add("sh");
                psi.ArgumentList.Add(file);
            }
            psi.UseShellExecute = false;
            using var p = Process.Start(psi);
            p?.WaitForExit();
            stdout.WriteLine($"opened {file} in {editor ?? "open -t"}");
            return CliDispatch.ExitOk;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            stderr.WriteLine($"narrate config: failed to open editor: {e.Message}");
            return CliDispatch.ExitFailure;
        }
    }

    public static string LegacyNarrateMarker() =>
        Path.Combine(Directory.GetCurrentDirectory(), ".claude", "narrate.enabled");

    public static string LaunchdTarget() => $"gui/{Client.Uid()}/{LaunchdLabel}";

    // ---------------------------------------------------------------- args and files

    public static string? SessionIdFrom(string[] args)
    {
        var flag = FlagValue(args, "--session-id");
        return string.IsNullOrWhiteSpace(flag) ? Paths.EnvSessionId() : flag.Trim();
    }

    /// <summary>The value after <paramref name="name"/> (or in <c>name=value</c>), null if absent.</summary>
    public static string? FlagValue(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == name) return i + 1 < args.Length ? args[i + 1] : null;
            if (args[i].StartsWith(name + "=", StringComparison.Ordinal)) return args[i][(name.Length + 1)..];
        }
        return null;
    }

    public static bool HasFlag(string[] args, string name) => args.Contains(name);

    /// <summary>The words that are not flags or flag values.</summary>
    public static List<string> Positionals(string[] args)
    {
        var words = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (ValueFlags.Contains(args[i])) { i++; continue; }
            if (args[i].StartsWith("--", StringComparison.Ordinal)) continue;
            words.Add(args[i]);
        }
        return words;
    }

    public static void Touch(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path)) File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        else File.WriteAllBytes(path, []);
    }

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

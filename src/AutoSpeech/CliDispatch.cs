using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace AutoSpeech;

/// <summary>The auto-speech command line: reads the verb, parses its flags by hand and sends the daemon
/// what it asks for. Every playback verb goes through the daemon's queue; nothing plays here.</summary>
public static class CliDispatch
{
    public const int ExitOk = 0;
    public const int ExitFailure = 1;
    public const int ExitInvalidInput = 2;
    public const int ExitNoSession = 2;
    public const int ExitNoHistoryLine = 2;
    public const int ExitIpcFail = 3;
    public const int ExitBadArg = 4;
    public const int ExitPlaybackFail = 6;
    public const int ExitInterrupted = 130;

    public const string Version = "auto-speech 0.7.0-csharp";

    public const string NoSessionMessage = "control: no active playback session (unified daemon uses synchronous audio).";

    public const string Usage = """
        usage: auto-speech <subcommand> [options]

        subcommands:
          speak [words...]      Speak the words (or stdin) through the daemon's queue.
                                --priority/-p 0-4 (0 = alarm: cuts what is playing, never held),
                                --wav PATH (play this 16-bit WAV instead of words; the words, if any,
                                label it), --source-hash HEX, --session-id ID, --line-id ID,
                                --source NAME, --voice V, --speed X, --socket-path PATH
          replay [--ordinal N]  Play the Nth most recent history line again (1 = newest).
          pause | resume | restart | stop
                                Control what is playing now.
          seek TARGET           Seek playback: +N, -N, N (absolute seconds) or end.
          autoplay ...          Autoplay controls: on | off | status | mode [v] | scope [all|solo].
          narrate ...           Narration controls: on | off | status | stop | restart | config.
          missed [list|play|clear|add] [--play | --clear]
                                The lines held or set aside; add takes --text --source --at HH:MM --id
                                --line-id --origin-file --session-id.
          queue [--json]        The lines waiting to be played, in the order they will play.
          said --line-id ID [--line-id ID2...] [--session-id ID] [--past-deadline] [--json]
                                Was it said: auto-speech's own verdict on a line and its clips.
          hook stop | narrator | bootstrap [--force]
                                Claude Code lifecycle hooks.
          yield | sound-yield | speaker | history | doctor | update
                                Features lane verbs.
          --version             Print the version.
        """;

    const string MutedPrefix = "auto-speech: globally muted (~/.claude/auto-speech.disabled present); ";

    public static int Run(string[] args) => Run(args, Console.In, Console.Out, Console.Error, !Console.IsInputRedirected);

    public static int Run(string[] args, TextReader stdin, TextWriter stdout, TextWriter stderr, bool stdinIsTty)
    {
        if (args.Length == 0)
        {
            stderr.Write(Usage);
            return ExitInvalidInput;
        }
        var verb = args[0];
        var rest = args[1..];
        switch (verb)
        {
            case "--version":
                stdout.WriteLine(Version);
                return ExitOk;
            case "help" or "-h" or "--help":
                stdout.Write(Usage);
                return ExitOk;
            case "speak": return Speak(rest, stdin, stdout, stderr, stdinIsTty);
            case "replay": return Replay(rest, stdout, stderr);
            case "pause": return Control("pause", "paused", rest, stdout, stderr);
            case "restart": return Control("restart", "restarted", rest, stdout, stderr);
            case "resume": return Resume(rest, stdout, stderr);
            case "stop": return Stop(rest, stdout, stderr);
            case "seek": return Seek(rest, stdout, stderr);
            case "missed": return MissedVerb(rest, stdout, stderr);
            case "queue": return Queue(rest, stdout, stderr);
            case "said" or "was-it-said": return WasItSaid.Cli(rest, stdout, stderr);
            case "hook": return Hooks.Run(rest, stdin, stdout, stderr);
            case "autoplay": return ConfigCommands.Autoplay(rest, stdout, stderr);
            case "narrate": return ConfigCommands.Narrate(rest, stdout, stderr);
            case "sound-yield" or "yield" or "speaker" or "history" or "doctor" or "update":
                return FeatureVerb(verb, rest, stdout, stderr);
            default:
                stderr.Write(Usage);
                stderr.WriteLine($"auto-speech: invalid choice: '{verb}'");
                return ExitInvalidInput;
        }
    }

    /// <summary>The verbs the features lane built: each has its own Cli entry.</summary>
    public static int FeatureVerb(string verb, string[] rest, TextWriter stdout, TextWriter stderr) => verb switch
    {
        "sound-yield" or "yield" => SoundYield.Cli(rest),
        "speaker" => SpeakerAttribution.Cli(rest),
        "history" => SpeechHistory.Cli(rest),
        "doctor" => Doctor.Cli(rest),
        _ => UpdateVerb(stdout),
    };

    /// <summary>update: the C# build installs from its checkout; there is no venv to sync.</summary>
    static int UpdateVerb(TextWriter stdout)
    {
        stdout.WriteLine("auto-speech update: rebuild and reinstall with setup/install_csharp.sh from the auto-speech checkout");
        return ExitOk;
    }

    // ---- speak -------------------------------------------------------------------------------

    /// <summary>speak: queue words (argv, else stdin when it is not a terminal) with the daemon. An empty
    /// text with a source hash plays the cached audio instead.</summary>
    public static int Speak(string[] args, TextReader stdin, TextWriter stdout, TextWriter stderr, bool stdinIsTty)
    {
        var flags = new Flags();
        var error = ParseFlags(args, ["--priority", "-p", "--source-hash", "--session-id", "--line-id", "--source",
            "--voice", "--speed", "--socket-path", "--ordinal", "--wav"], ["--keep-artifacts"], flags);
        if (error is not null) return Refuse("speak", error, stderr);
        if (flags.Help)
        {
            stdout.Write(Usage);
            return ExitOk;
        }

        var priority = 2;
        var priorityText = flags.Value("--priority") ?? flags.Value("-p");
        if (priorityText is not null && (!int.TryParse(priorityText, NumberStyles.Integer, CultureInfo.InvariantCulture, out priority) || priority is < Daemon.AlarmPriority or > 4))
            return Refuse("speak", $"--priority must be 0-4, got {priorityText}", stderr);
        string? wav = null;
        if (flags.Value("--wav") is { } wavText)
        {
            wav = Path.GetFullPath(wavText);
            if (!File.Exists(wav))
            {
                stderr.WriteLine($"speak: --wav file not found: {wav}");
                return ExitInvalidInput;
            }
        }
        if (flags.Value("--socket-path") is { } socketPath)
            Environment.SetEnvironmentVariable("AUTO_SPEECH_SOCKET", socketPath);
        var sessionId = flags.Value("--session-id") ?? Paths.EnvSessionId();

        if (Paths.Muted)
        {
            stderr.WriteLine(MutedPrefix + "speech suppressed.");
            return ExitOk;
        }

        string? sourceHash = null;
        if (flags.Value("--source-hash") is { } rawHash)
        {
            sourceHash = rawHash.Trim().ToLowerInvariant();
            if (!IsSha256Hex(sourceHash))
            {
                stderr.WriteLine($"speak: --source-hash must be 64 hex chars, got '{rawHash}'");
                return ExitInvalidInput;
            }
        }

        string text;
        if (flags.Positionals.Count > 0) text = string.Join(' ', flags.Positionals);
        else if (stdinIsTty || wav is not null) text = "";
        else text = stdin.ReadToEnd();

        if (string.IsNullOrWhiteSpace(text) && wav is null)
        {
            if (sourceHash is null)
            {
                stderr.WriteLine("speak: no text provided on command line or stdin");
                return ExitInvalidInput;
            }
            var cacheReply = SocketClient.Call(SocketClient.PlayCacheRequest(sourceHash, priority, sessionId));
            if (cacheReply is null) return Unreachable("speak", stderr);
            if (SocketClient.IsOk(cacheReply)) return ExitOk;
            stderr.WriteLine(Prefixed("speak", Files.Str(cacheReply, "message") ?? "cached playback failed"));
            return ExitFailure;
        }

        var request = SocketClient.SpeakRequest(text, priority, sessionId, flags.Value("--line-id"), sourceHash, flags.Value("--source"), wav);
        var reply = SocketClient.Call(request);
        if (reply is null) return Unreachable("speak", stderr);
        if (!SocketClient.IsOk(reply))
        {
            stderr.WriteLine(Prefixed("speak", Files.Str(reply, "message") ?? "the daemon refused the line"));
            return ExitFailure;
        }
        if (reply["line"] is JsonObject line)
            stderr.WriteLine($"speak: line {Files.Str(line, "line_id")} is already {Files.Str(line, "state")}; not queued again");
        return ExitOk;
    }

    /// <summary>True when <paramref name="hash"/> is 64 lowercase hex characters.</summary>
    public static bool IsSha256Hex(string hash) => hash.Length == 64 && hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    // ---- replay ------------------------------------------------------------------------------

    /// <summary>replay [--ordinal N]: the daemon plays the Nth most recent history line again.</summary>
    public static int Replay(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var flags = new Flags();
        var error = ParseFlags(args, ["--ordinal"], ["--keep-artifacts"], flags);
        if (error is null && flags.Positionals.Count > 0) error = $"unrecognized arguments: {string.Join(' ', flags.Positionals)}";
        if (error is not null) return Refuse("replay", error, stderr);
        if (flags.Help)
        {
            stdout.Write(Usage);
            return ExitOk;
        }

        var ordinal = 1;
        var ordinalText = flags.Value("--ordinal");
        if (ordinalText is not null && !int.TryParse(ordinalText, NumberStyles.Integer, CultureInfo.InvariantCulture, out ordinal))
            return Refuse("replay", $"argument --ordinal: invalid int value: '{ordinalText}'", stderr);
        if (ordinal < 1)
        {
            stderr.WriteLine($"replay: --ordinal must be >= 1, got {ordinal}");
            return ExitInvalidInput;
        }
        if (Paths.Muted)
        {
            stderr.WriteLine(MutedPrefix + "replay suppressed.");
            return ExitOk;
        }

        var reply = SocketClient.Call(SocketClient.ReplayRequest(ordinal));
        if (reply is null) return Unreachable("replay", stderr);
        if (SocketClient.IsOk(reply)) return ExitOk;
        stderr.WriteLine(Prefixed("replay", Files.Str(reply, "message") ?? "no such line in the speech history"));
        return Files.Str(reply, "status") == "error" ? ExitNoHistoryLine : ExitFailure;
    }

    // ---- transport ---------------------------------------------------------------------------

    /// <summary>pause and restart: one daemon action; prints <paramref name="done"/> when it took.</summary>
    public static int Control(string action, string done, string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (RefuseExtra(action, args, stdout, stderr) is int early) return early;
        var reply = SocketClient.Call(SocketClient.SimpleRequest(action), ensureDaemon: false);
        if (reply is null)
        {
            stderr.WriteLine(NoSessionMessage);
            return ExitNoSession;
        }
        if (!SocketClient.IsOk(reply)) return ControlFailed(reply, stderr);
        stdout.WriteLine(done);
        return ExitOk;
    }

    /// <summary>resume: ends a stop. When speech was stopped, says how many lines the stop set aside
    /// (they stay on the missed list).</summary>
    public static int Resume(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (RefuseExtra("resume", args, stdout, stderr) is int early) return early;
        var reply = SocketClient.Call(SocketClient.SimpleRequest("resume"), ensureDaemon: false);
        if (reply is null)
        {
            stderr.WriteLine(NoSessionMessage);
            return ExitNoSession;
        }
        if (Files.Bool(reply, "was_stopped") == true)
        {
            stdout.WriteLine(ResumedAfterStop((int)(Files.Num(reply, "set_aside") ?? 0)));
            return ExitOk;
        }
        if (!SocketClient.IsOk(reply)) return ControlFailed(reply, stderr);
        stdout.WriteLine("resumed");
        return ExitOk;
    }

    /// <summary>The resume message after a stop, for <paramref name="left"/> lines set aside.</summary>
    public static string ResumedAfterStop(int left) =>
        $"resumed: speech was stopped; new lines play. {left} line{(left != 1 ? "s" : "")} the stop set aside"
        + $" stay{(left == 1 ? "s" : "")} on the missed list: play them with Play all or Play from";

    /// <summary>stop: the daemon's interrupt, playing or idle (a stop while idle still holds the next lines).</summary>
    public static int Stop(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (RefuseExtra("stop", args, stdout, stderr) is int early) return early;
        var reply = SocketClient.Call(SocketClient.InterruptRequest(null, "auto-speech stop"), ensureDaemon: false);
        if (!SocketClient.IsOk(reply))
        {
            stderr.WriteLine(NoSessionMessage);
            return ExitNoSession;
        }
        stdout.WriteLine("stopped");
        return ExitOk;
    }

    /// <summary>seek TARGET: +N, -N, N or end.</summary>
    public static int Seek(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 1 && args[0] is "-h" or "--help")
        {
            stdout.Write(Usage);
            return ExitOk;
        }
        if (args.Length > 1) return Refuse("seek", $"unrecognized arguments: {string.Join(' ', args[1..])}", stderr);
        if (!SocketClient.TryParseSeek(args.Length == 1 ? args[0] : null, out var request, out var error))
        {
            stderr.WriteLine(error);
            return ExitBadArg;
        }
        var reply = SocketClient.Call(request!, ensureDaemon: false);
        if (reply is null)
        {
            stderr.WriteLine(NoSessionMessage);
            return ExitNoSession;
        }
        if (!SocketClient.IsOk(reply)) return ControlFailed(reply, stderr);
        stdout.WriteLine("seek ok");
        return ExitOk;
    }

    static int ControlFailed(JsonObject reply, TextWriter stderr)
    {
        stderr.WriteLine(Prefixed("control", Files.Str(reply, "message") ?? "the daemon returned an error"));
        return ExitIpcFail;
    }

    /// <summary>For verbs that take no arguments: help prints the usage, anything else is refused.</summary>
    static int? RefuseExtra(string verb, string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 0) return null;
        if (args.Length == 1 && args[0] is "-h" or "--help")
        {
            stdout.Write(Usage);
            return ExitOk;
        }
        return Refuse(verb, $"unrecognized arguments: {string.Join(' ', args)}", stderr);
    }

    // ---- missed ------------------------------------------------------------------------------

    /// <summary>missed [list | play | clear | add] [--play | --clear]: the lines held or set aside.</summary>
    public static int MissedVerb(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var flags = new Flags();
        var error = ParseFlags(args, ["--text", "--source", "--at", "--id", "--line-id", "--origin-file", "--session-id"],
            ["--play", "--clear"], flags);
        if (error is null && flags.Positionals.Count > 1)
            error = $"unrecognized arguments: {string.Join(' ', flags.Positionals.Skip(1))}";
        if (error is null && flags.Switch("--play") && flags.Switch("--clear"))
            error = "argument --clear: not allowed with argument --play";
        var verb = flags.Positionals.Count == 1 ? flags.Positionals[0] : null;
        if (error is null && verb is not null and not ("list" or "play" or "clear" or "add"))
            error = $"argument verb: invalid choice: '{verb}' (choose from 'list', 'play', 'clear', 'add')";
        if (error is not null) return Refuse("missed", error, stderr);
        if (flags.Help)
        {
            stdout.Write(Usage);
            return ExitOk;
        }

        if (verb == "add") return MissedAdd(flags, stdout, stderr);
        var action = verb ?? (flags.Switch("--play") ? "play" : flags.Switch("--clear") ? "clear" : "list");
        if (action == "list")
        {
            stdout.WriteLine(FormatMissed(Missed.Load(), Files.Now()));
            return ExitOk;
        }

        var reply = SocketClient.Call(SocketClient.SimpleRequest(action == "play" ? "missed_play" : "missed_clear"));
        if (reply is null)
        {
            stderr.WriteLine("missed speech: could not reach the auto-speech daemon");
            return ExitFailure;
        }
        var ok = SocketClient.IsOk(reply);
        var message = Files.Str(reply, "message")
            ?? (ok ? (action == "play" ? "missed speech: replaying the missed lines" : "missed speech: cleared")
                   : $"missed speech: {action} failed");
        (ok ? stdout : stderr).WriteLine(message);
        return ok ? ExitOk : ExitFailure;
    }

    static int MissedAdd(Flags flags, TextWriter stdout, TextWriter stderr)
    {
        var text = (flags.Value("--text") ?? "").Trim();
        if (text.Length == 0)
        {
            stderr.WriteLine("missed add: --text is required");
            return ExitInvalidInput;
        }
        double? at = null;
        if (flags.Value("--at") is { Length: > 0 } hhmm)
        {
            if (!TryParseAt(hhmm, Files.Now(), out var when))
            {
                stderr.WriteLine($"missed add: --at takes HH:MM, got '{hhmm}'");
                return ExitInvalidInput;
            }
            at = when;
        }

        var request = SocketClient.MissedAddRequest(text, flags.Value("--source"), at, flags.Value("--id"),
            flags.Value("--line-id"), flags.Value("--origin-file"), flags.Value("--session-id"));
        var reply = SocketClient.Call(request);
        if (reply is null)
        {
            stderr.WriteLine("missed add: the daemon did not answer");
            return ExitFailure;
        }
        if (Files.Str(reply, "status") != "ok")
        {
            stderr.WriteLine(Files.Str(reply, "message") ?? "missed add: the daemon refused the line");
            return ExitFailure;
        }
        if (Files.Bool(reply, "duplicate") == true && reply["line"] is not null)
        {
            stdout.WriteLine($"missed add: line {Files.Str(reply, "line_id")} was heard already; not added");
            return ExitOk;
        }
        stdout.WriteLine($"missed add: on the missed list as {Files.Str(reply, "id")}");
        return ExitOk;
    }

    /// <summary>--at HH:MM as epoch seconds: today at that time, or yesterday when that is still more
    /// than a minute ahead of <paramref name="now"/>.</summary>
    public static bool TryParseAt(string hhmm, double now, out double at)
    {
        at = 0;
        var parts = hhmm.Trim().Split(':');
        if (parts.Length != 2 || parts[0].Length is < 1 or > 2 || parts[1].Length != 2) return false;
        if (!parts[0].All(char.IsAsciiDigit) || !parts[1].All(char.IsAsciiDigit)) return false;
        var hour = int.Parse(parts[0], CultureInfo.InvariantCulture);
        var minute = int.Parse(parts[1], CultureInfo.InvariantCulture);
        if (hour > 23 || minute > 59) return false;
        var today = LocalTime(now).Date;
        var local = new DateTime(today.Year, today.Month, today.Day, hour, minute, 0, DateTimeKind.Local);
        var epoch = new DateTimeOffset(local).ToUnixTimeMilliseconds() / 1000.0;
        at = epoch > now + 60 ? epoch - 86400 : epoch;
        return true;
    }

    /// <summary>The missed list as the speech control and the Python CLI word it, oldest first.</summary>
    public static string FormatMissed(List<JsonObject> lines, double now)
    {
        if (lines.Count == 0) return "missed speech: nothing missed, nothing held";
        var held = lines.Count(l => Files.Str(l, "status") == Missed.Held);
        var missed = lines.Count(l => Files.Str(l, "status") == Missed.MissedStatus);
        var sb = new StringBuilder();
        sb.Append($"missed speech: {lines.Count} line{Plural(lines.Count)} you have not heard ({held} held, {missed} missed), oldest first");
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            sb.Append($"\n  {i + 1}. {Hms(Files.Num(line, "queued_at") ?? 0)}  {MissedWhy(line, now)}");
            sb.Append($"\n      {MissedLabel(line)}");
        }
        if (missed > 0)
        {
            sb.Append("\nreplay the missed lines, oldest first: auto-speech missed --play");
            sb.Append("\nmissed lines older than a day leave the list by themselves");
        }
        if (held > 0) sb.Append($"\n{held} held line{Plural(held)} will play by themselves when the sound stops");
        sb.Append("\nforget all of them: auto-speech missed --clear");
        return sb.ToString();
    }

    static string MissedWhy(JsonObject line, double now)
    {
        var who = Who(line["held_for"] as JsonArray);
        var waited = (Files.Num(line, "waited_seconds") ?? 0).ToString("F0", CultureInfo.InvariantCulture);
        if (Files.Str(line, "status") == Missed.Held)
        {
            var soFar = Math.Max(0, now - (Files.Num(line, "queued_at") ?? now));
            return $"held {soFar.ToString("F0", CultureInfo.InvariantCulture)} s so far while {who} plays";
        }
        return Files.Str(line, "reason") switch
        {
            "longest wait" => $"missed: longest wait ({waited} s) while {who} played",
            "stale backlog" => $"missed: stale backlog ({waited} s old when its turn came)",
            "interrupted" => $"missed: interrupted after {waited} s held",
            "daemon restarted" => "missed: the daemon restarted while it was held",
            "timed out" => "missed: timed out (its synthesis or playback ran past its budget)",
            "meeting" => $"missed: in a meeting ({who})",
            _ => "missed",
        };
    }

    static string MissedLabel(JsonObject line)
    {
        if (Files.Str(line, "text") is { Length: > 0 } text) return text;
        if (Files.Str(line, "source_hash") is { Length: > 0 } hash) return $"(cached audio {hash[..Math.Min(12, hash.Length)]})";
        return "(no text)";
    }

    static string Who(JsonArray? names)
    {
        var list = names?.Select(n => n?.GetValueKind() == System.Text.Json.JsonValueKind.String ? n.GetValue<string>() : null)
            .Where(n => !string.IsNullOrEmpty(n)).ToList() ?? [];
        return list.Count > 0 ? string.Join(", ", list) : "another app";
    }

    // ---- queue -------------------------------------------------------------------------------

    /// <summary>queue [--json]: the lines waiting, in the order they will play. A read: it never starts
    /// the daemon.</summary>
    public static int Queue(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var flags = new Flags();
        var error = ParseFlags(args, [], ["--json"], flags);
        if (error is null && flags.Positionals.Count > 0) error = $"unrecognized arguments: {string.Join(' ', flags.Positionals)}";
        if (error is not null) return Refuse("queue", error, stderr);
        if (flags.Help)
        {
            stdout.Write(Usage);
            return ExitOk;
        }

        var reply = SocketClient.Call(SocketClient.SimpleRequest("queue"), ensureDaemon: false);
        if (reply is null)
        {
            stdout.WriteLine("queue: the narrator is not running; nothing waits");
            return ExitOk;
        }
        if (Files.Str(reply, "status") != "ok")
        {
            stderr.WriteLine(Files.Str(reply, "message") ?? "queue: the narrator returned an error");
            return ExitFailure;
        }
        var items = reply["items"] as JsonArray ?? [];
        if (flags.Switch("--json"))
        {
            stdout.WriteLine(Files.ToJson(items, indented: true));
            return ExitOk;
        }
        stdout.Write(FormatQueue(items));
        return ExitOk;
    }

    /// <summary>The queue as text, one numbered line per waiting item (ends with a newline).</summary>
    public static string FormatQueue(JsonArray items)
    {
        if (items.Count == 0) return "queue: nothing waits\n";
        var sb = new StringBuilder();
        sb.Append($"queue: {items.Count} line{Plural(items.Count)} waiting, in the order they will play\n");
        var n = 0;
        foreach (var node in items)
        {
            n++;
            var time = Files.Str(node, "time") ?? "";
            var stamp = time.Length > 11 ? time[11..Math.Min(19, time.Length)] : "";
            if (stamp.Length == 0) stamp = "--:--:--";
            var source = Files.Str(node, "source") is { Length: > 0 } s ? s : "-";
            var text = string.Join(' ', (Files.Str(node, "text") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (text.Length > 90) text = text[..89] + "…";
            sb.Append($"{n,4}. {stamp}  {source}  {text}  [{Files.Str(node, "id")}]\n");
        }
        return sb.ToString();
    }

    // ---- argument parsing --------------------------------------------------------------------

    /// <summary>A verb's parsed arguments: flag values (last one wins), switches, positionals, help.</summary>
    public sealed class Flags
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Switches { get; } = new(StringComparer.Ordinal);
        public List<string> Positionals { get; } = [];
        public bool Help { get; set; }

        public string? Value(string name) => Values.TryGetValue(name, out var v) ? v : null;
        public bool Switch(string name) => Switches.Contains(name);
    }

    /// <summary>Split <paramref name="args"/> into <paramref name="flags"/>. Value flags take the next
    /// argument or <c>--flag=value</c>; "--" ends the flags; a negative number is a positional.
    /// Returns an error message, or null when every argument was understood.</summary>
    public static string? ParseFlags(string[] args, string[] valueFlags, string[] switchFlags, Flags flags)
    {
        var flagsDone = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (flagsDone || !LooksLikeFlag(arg))
            {
                flags.Positionals.Add(arg);
                continue;
            }
            if (arg == "--")
            {
                flagsDone = true;
                continue;
            }
            if (arg is "-h" or "--help")
            {
                flags.Help = true;
                continue;
            }
            if (switchFlags.Contains(arg))
            {
                flags.Switches.Add(arg);
                continue;
            }
            var eq = arg.IndexOf('=');
            var name = eq > 0 ? arg[..eq] : arg;
            if (!valueFlags.Contains(name)) return $"unrecognized arguments: {arg}";
            if (eq > 0)
            {
                flags.Values[name] = arg[(eq + 1)..];
                continue;
            }
            if (i + 1 >= args.Length || LooksLikeFlag(args[i + 1]))
                return $"argument {name}: expected one argument";
            flags.Values[name] = args[++i];
        }
        return null;
    }

    static bool LooksLikeFlag(string arg) =>
        arg.Length > 1 && arg[0] == '-'
        && !double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    // ---- shared ------------------------------------------------------------------------------

    static int Refuse(string verb, string error, TextWriter stderr)
    {
        stderr.WriteLine($"auto-speech {verb}: error: {error}");
        return ExitInvalidInput;
    }

    static int Unreachable(string verb, TextWriter stderr)
    {
        stderr.WriteLine($"{verb}: could not reach the auto-speech daemon ({Paths.Socket})");
        return ExitIpcFail;
    }

    /// <summary>"verb: message", unless the message already names the verb.</summary>
    static string Prefixed(string verb, string message) =>
        message.StartsWith(verb + ":", StringComparison.Ordinal) ? message : $"{verb}: {message}";

    static string Plural(int n) => n != 1 ? "s" : "";

    static DateTime LocalTime(double epoch) =>
        DateTimeOffset.FromUnixTimeMilliseconds((long)(epoch * 1000)).ToLocalTime().DateTime;

    static string Hms(double epoch)
    {
        try
        {
            return LocalTime(epoch).ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return "--:--:--";
        }
    }
}

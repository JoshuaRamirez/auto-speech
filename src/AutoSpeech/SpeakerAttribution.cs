using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AutoSpeech;

/// <summary>Speaker names: "&lt;desk&gt; here," only when who is talking changes (ADR-016), ported from
/// speaker.py. A line is prefixed when its session differs from the last one spoken, or when the last
/// line was spoken more than the quiet gap ago. A line with no session is left alone and moves nothing.
/// Names come from speaker.toml's [speaker.names] first, then the desk agents' notes
/// (&lt;agents dir&gt;/*.md front matter <c>session:</c> and <c>name:</c>); personal notes are never read.
/// Settings: speaker.toml [speaker] enabled, quiet_gap_seconds, agents_dir, [speaker.names].
/// The last speaker is kept in <see cref="Paths.SpeakerStateFile"/> so the rule survives a daemon restart.</summary>
public static class SpeakerAttribution
{
    public const string ConfigFileName = "speaker.toml";
    public const string Section = "speaker";
    public const string NamesSection = "speaker.names";
    public const bool DefaultEnabled = true;
    public const double DefaultQuietGapSeconds = 900.0;
    public const string UnknownName = "Another desk";
    public const int ExitOk = 0;
    public const int ExitInvalidInput = 2;

    public static readonly string[] Actions = ["status", "on", "off", "gap", "name", "forget", "who"];

    static readonly Regex FrontMatter = new(@"\A---\n(.*?)\n---", RegexOptions.Singleline | RegexOptions.CultureInvariant);
    static readonly Regex PersonalSection = new(@"\[\[\s*Personal\s*(\|[^\]]*)?\]\]", RegexOptions.CultureInvariant);
    static readonly Regex SelfAnnouncedLine = new(@"\A\s*(?<who>[^\n,.:;!?]{1,40}?)\s+here\s*(?:,|\.|:|;|!|—|-)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Spaces = new(@"\s+", RegexOptions.CultureInvariant);

    /// <summary>speaker.toml, read and checked. Problems are kept for <c>status</c>, never thrown.</summary>
    public sealed record Settings(
        bool Enabled,
        double QuietGapSeconds,
        string? AgentsDir,
        List<KeyValuePair<string, string>> Names,
        string? ConfigPath,
        List<string> Problems);

    // ------------------------------------------------------------------
    // The daemon's two calls
    // ------------------------------------------------------------------

    /// <summary>The spoken prefix ("&lt;name&gt; here,") when the speaker changed or the quiet gap passed;
    /// null when names are off, the line has no session, or nothing changed. Every call with a session
    /// records it as the last speaker at <paramref name="now"/> (the daemon calls this for a line it plays).</summary>
    public static string? Prefix(string? sessionId, double now)
    {
        var sid = (sessionId ?? "").Trim();
        if (sid.Length == 0) return null;
        var settings = LoadSettings();
        var name = NameOf(sid, settings);
        var last = Files.ReadJson(Paths.SpeakerStateFile);
        var lastSession = Files.Str(last, "last_session_id");
        var lastAt = Files.Num(last, "last_spoken_at");
        var changed = lastSession != sid;
        var quiet = lastAt is null || now - lastAt.Value > settings.QuietGapSeconds;
        var spokenName = name ?? UnknownName;
        RecordSpoken(sid, spokenName, now);
        if (!settings.Enabled || !(changed || quiet)) return null;
        return spokenName + " here,";
    }

    /// <summary>The desk name for a session: a manual name from speaker.toml, else the desk agent note
    /// that names the session; null when nobody names it.</summary>
    public static string? NameOf(string? sessionId) => NameOf(sessionId, LoadSettings());

    /// <summary>True when <paramref name="text"/> already opens with "&lt;name&gt; here," for a desk this
    /// session or any known desk is called, so a prefix would only double it.</summary>
    public static bool IsSelfAnnounced(string? text, string? sessionId)
    {
        var m = SelfAnnouncedLine.Match(text ?? "");
        if (!m.Success) return false;
        var settings = LoadSettings();
        var known = new HashSet<string>(AllNames(settings).Values.Select(Norm), StringComparer.Ordinal) { Norm(UnknownName) };
        var own = NameOf(sessionId, settings);
        if (own is not null) known.Add(Norm(own));
        return known.Contains(Norm(m.Groups["who"].Value));
    }

    static string? NameOf(string? sessionId, Settings settings)
    {
        var sid = (sessionId ?? "").Trim();
        if (sid.Length == 0) return null;
        foreach (var (s, n) in settings.Names)
            if (s == sid) return n;
        return ReadNotes(AgentsDir(settings)).GetValueOrDefault(sid);
    }

    static void RecordSpoken(string sessionId, string name, double now)
    {
        try
        {
            Files.WriteJson(Paths.SpeakerStateFile, new JsonObject
            {
                ["last_session_id"] = sessionId,
                ["last_speaker"] = name,
                ["last_spoken_at"] = now,
            });
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ------------------------------------------------------------------
    // Names from the desk agents' notes
    // ------------------------------------------------------------------

    /// <summary>The desk's Agents folder: the config's agents_dir, else $AUTO_SPEECH_AGENTS_DIR, else
    /// $DESK_DIR/Agents, else ~/Desk/Agents.</summary>
    public static string AgentsDir(Settings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.AgentsDir)) return Paths.Expand(settings.AgentsDir.Trim());
        var over = Paths.Env("AUTO_SPEECH_AGENTS_DIR");
        if (over is not null) return Paths.Expand(over);
        var desk = Paths.Env("DESK_DIR");
        if (desk is not null) return Path.Combine(Paths.Expand(desk), "Agents");
        return Path.Combine(Paths.Home, "Desk", "Agents");
    }

    /// <summary>session id → name from every non-personal note. Two notes on one session: the live one
    /// wins (working, idle, parked, done, closed), then the one with a name:, then A–Z by file name.</summary>
    public static Dictionary<string, string> ReadNotes(string dir)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        var rank = new Dictionary<string, (int State, int Named, string Stem)>(StringComparer.Ordinal);
        string[] notes;
        try
        {
            notes = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.md") : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            notes = [];
        }
        Array.Sort(notes, StringComparer.Ordinal);
        foreach (var note in notes)
        {
            var head = ReadHead(note);
            if (head is null) continue;
            var props = ParseFrontMatter(head);
            var stem = Path.GetFileNameWithoutExtension(note);
            if (IsPersonal(stem, props)) continue;
            var session = props.GetValueOrDefault("session", "").Trim();
            if (session.Length < 8) continue;
            var ownName = props.GetValueOrDefault("name", "").Trim();
            var name = ownName.Length > 0 ? ownName : stem;
            var key = (StateRank(props.GetValueOrDefault("state", "")), props.ContainsKey("name") && props["name"].Length > 0 ? 0 : 1, stem);
            if (!rank.TryGetValue(session, out var have) || Earlier(key, have))
            {
                found[session] = name;
                rank[session] = key;
            }
        }
        return found;
    }

    static bool Earlier((int State, int Named, string Stem) a, (int State, int Named, string Stem) b)
    {
        if (a.State != b.State) return a.State < b.State;
        if (a.Named != b.Named) return a.Named < b.Named;
        return string.CompareOrdinal(a.Stem, b.Stem) < 0;
    }

    static int StateRank(string state) => state.Trim().ToLowerInvariant() switch
    {
        "working" => 0,
        "idle" => 1,
        "parked" => 2,
        "done" => 3,
        "closed" => 4,
        _ => 5,
    };

    static string? ReadHead(string path)
    {
        try
        {
            using var reader = new StreamReader(path, Encoding.UTF8);
            var buf = new char[4096];
            var n = reader.ReadBlock(buf, 0, buf.Length);
            return new string(buf, 0, n);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A note's front matter as key → value, quotes stripped; empty when there is none.</summary>
    public static Dictionary<string, string> ParseFrontMatter(string text)
    {
        var props = new Dictionary<string, string>(StringComparer.Ordinal);
        var m = FrontMatter.Match(text.Replace("\r\n", "\n"));
        if (!m.Success) return props;
        foreach (var line in m.Groups[1].Value.Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || line.StartsWith(' ') || line.StartsWith('-')) continue;
            var key = line[..colon].Trim();
            if (key.Length == 0) continue;
            props[key] = line[(colon + 1)..].Trim().Trim('"').Trim('\'');
        }
        return props;
    }

    /// <summary>The desk's rule (card 1369): a note in [[Personal]], in herdr session "personal", or named
    /// "Personal - …" is his and never read into the map.</summary>
    public static bool IsPersonal(string stem, IReadOnlyDictionary<string, string> props)
    {
        var lower = stem.ToLowerInvariant();
        if (lower == "personal" || lower.StartsWith("personal - ", StringComparison.Ordinal)) return true;
        if (props.GetValueOrDefault("herdr_session", "").Trim().Equals("personal", StringComparison.OrdinalIgnoreCase)) return true;
        return PersonalSection.IsMatch(props.GetValueOrDefault("section", ""));
    }

    static Dictionary<string, string> AllNames(Settings settings)
    {
        var all = ReadNotes(AgentsDir(settings));
        foreach (var (s, n) in settings.Names) all[s] = n;
        return all;
    }

    static string Norm(string name) => Spaces.Replace(name.Trim(), " ").ToLowerInvariant();

    // ------------------------------------------------------------------
    // Settings file
    // ------------------------------------------------------------------

    /// <summary>$AUTO_SPEECH_SPEAKER_CONFIG, else speaker.toml in the config folder.</summary>
    public static string ConfigPath => Paths.Env("AUTO_SPEECH_SPEAKER_CONFIG") ?? Paths.ConfigFile(ConfigFileName);

    public static Settings LoadSettings()
    {
        var path = ConfigPath;
        var problems = new List<string>();
        var names = new List<KeyValuePair<string, string>>();
        if (!File.Exists(path)) return new Settings(DefaultEnabled, DefaultQuietGapSeconds, null, names, null, problems);
        var doc = Toml.Load(path);
        if (!doc.TryGetValue(Section, out var section))
            return new Settings(DefaultEnabled, DefaultQuietGapSeconds, null, names, path, problems);

        var enabled = DefaultEnabled;
        if (section.TryGetValue("enabled", out var e))
        {
            if (e is bool b) enabled = b;
            else problems.Add($"[{Section}] enabled should be true or false, got {e}");
        }
        var gap = DefaultQuietGapSeconds;
        if (section.TryGetValue("quiet_gap_seconds", out var g))
        {
            if (g is double d && d >= 0) gap = d;
            else problems.Add($"[{Section}] quiet_gap_seconds should be a number >= 0, got {g}");
        }
        string? agentsDir = null;
        if (section.TryGetValue("agents_dir", out var a))
        {
            if (a is string s && s.Trim().Length > 0) agentsDir = s.Trim();
            else problems.Add($"[{Section}] agents_dir should be a path, got {a}");
        }
        if (doc.TryGetValue(NamesSection, out var raw))
        {
            foreach (var (sid, value) in raw)
            {
                if (value is not string n || n.Trim().Length == 0 || sid.Trim().Length == 0)
                {
                    problems.Add($"[{NamesSection}] entry ignored: {sid} = {value}");
                    continue;
                }
                names.Add(new(sid.Trim(), n.Trim()));
            }
        }
        return new Settings(enabled, gap, agentsDir, names, path, problems);
    }

    /// <summary>The file speaker.py writes, line for line.</summary>
    public static string ToToml(Settings settings)
    {
        var sb = new StringBuilder();
        sb.Append("# auto-speech: name the desk only when the speaker changes (ADR-016).\n");
        sb.Append('[').Append(Section).Append("]\n");
        sb.Append("enabled = ").Append(settings.Enabled ? "true" : "false").Append('\n');
        sb.Append("quiet_gap_seconds = ").Append(Toml.Format(settings.QuietGapSeconds)).Append('\n');
        if (!string.IsNullOrEmpty(settings.AgentsDir)) sb.Append("agents_dir = ").Append(Toml.Quote(settings.AgentsDir)).Append('\n');
        if (settings.Names.Count > 0)
        {
            sb.Append("\n[").Append(NamesSection).Append("]\n");
            foreach (var (sid, name) in settings.Names) sb.Append(Toml.Quote(sid)).Append(" = ").Append(Toml.Quote(name)).Append('\n');
        }
        return sb.ToString();
    }

    static Settings Save(Settings settings)
    {
        var path = ConfigPath;
        Files.WriteAtomic(path, ToToml(settings));
        return settings with { ConfigPath = path, Problems = [] };
    }

    // ------------------------------------------------------------------
    // One verb for the CLI and the MCP tool
    // ------------------------------------------------------------------

    /// <summary>`auto-speech speaker &lt;action&gt; …` and the MCP tool. Returns (ok, text).</summary>
    public static (bool Ok, string Text) RunAction(string? action, double? seconds = null, string? sessionId = null, string? name = null)
    {
        action = (action ?? "status").Trim().ToLowerInvariant();
        if (action.Length == 0) action = "status";
        if (!Actions.Contains(action))
            return (false, $"speaker: unknown action '{action}' (expected {string.Join(" | ", Actions)})");
        var settings = LoadSettings();
        var sid = (sessionId ?? "").Trim();
        switch (action)
        {
            case "status":
                return (true, FormatSettings(settings));
            case "on":
            case "off":
                return (true, FormatSettings(Save(settings with { Enabled = action == "on" })));
            case "gap":
                if (seconds is null) return (false, "speaker gap: give the quiet gap in seconds (e.g. 900 for 15 minutes)");
                if (double.IsNaN(seconds.Value) || seconds.Value < 0) return (false, "speaker gap: seconds must be >= 0");
                return (true, FormatSettings(Save(settings with { QuietGapSeconds = seconds.Value })));
            case "name":
                {
                    var n = (name ?? "").Trim();
                    if (sid.Length == 0 || n.Length == 0) return (false, "speaker name: give a session id and the name to say for it");
                    var kept = settings.Names.Where(p => p.Key != sid).ToList();
                    kept.Add(new(sid, n));
                    var saved = Save(settings with { Names = kept });
                    return (true, $"{sid} will be named '{n}'\n" + FormatSettings(saved));
                }
            case "forget":
                {
                    if (sid.Length == 0) return (false, "speaker forget: give the session id to forget");
                    var kept = settings.Names.Where(p => p.Key != sid).ToList();
                    var dropped = kept.Count != settings.Names.Count;
                    var saved = Save(settings with { Names = kept });
                    var head = dropped ? $"forgot the name for {sid}" : $"nothing to forget: {sid} had no name in the config";
                    return (true, head + "\n" + FormatSettings(saved));
                }
            default:
                {
                    if (sid.Length == 0) return (false, "speaker who: give a session id (or run it from a Claude Code shell)");
                    var found = NameOf(sid, settings);
                    return found is not null
                        ? (true, $"{sid} speaks as '{found}'")
                        : (true, $"{sid} has no desk note; it would be announced as '{UnknownName}' (set one with: speaker name)");
                }
        }
    }

    public static string FormatSettings(Settings settings)
    {
        var lines = new List<string>
        {
            $"speaker names: {(settings.Enabled ? "on" : "off")}",
            $"quiet gap: {GapText(settings.QuietGapSeconds)} (a desk quiet that long names itself again)",
            $"desks known: {AllNames(settings).Count} (from {AgentsDir(settings)})",
        };
        if (settings.Names.Count > 0)
        {
            lines.Add("named by config:");
            foreach (var (sid, name) in settings.Names) lines.Add($"  {sid} = {name}");
        }
        var last = Files.ReadJson(Paths.SpeakerStateFile);
        var lastName = Files.Str(last, "last_speaker");
        var lastAt = Files.Num(last, "last_spoken_at");
        if (lastName is not null && lastAt is not null)
        {
            var when = DateTimeOffset.FromUnixTimeMilliseconds((long)(lastAt.Value * 1000)).ToLocalTime();
            lines.Add($"last speaker: {lastName} at {when.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}");
        }
        if (settings.ConfigPath is not null) lines.Add($"config: {settings.ConfigPath}");
        foreach (var p in settings.Problems) lines.Add($"warning: {p}");
        return string.Join("\n", lines);
    }

    static string GapText(double seconds) =>
        seconds >= 60 && seconds % 60 == 0
            ? $"{(long)(seconds / 60)} min"
            : $"{seconds.ToString("G", CultureInfo.InvariantCulture)} s";

    /// <summary>`auto-speech speaker status|on|off|gap &lt;s&gt;|name &lt;session&gt; &lt;name…&gt;|forget &lt;session&gt;|who [session]`
    /// (args exclude "speaker"). who defaults to this shell's session. 0 ok, 2 invalid input.</summary>
    public static int Cli(string[] args)
    {
        var action = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "status";
        double? seconds = null;
        string? sessionId = null;
        string? name = null;
        switch (action)
        {
            case "gap":
                if (args.Length < 2 || !double.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
                {
                    Console.Error.WriteLine("speaker gap: give the quiet gap in seconds (e.g. 900 for 15 minutes)");
                    return ExitInvalidInput;
                }
                seconds = s;
                break;
            case "name":
                sessionId = args.Length > 1 ? args[1] : null;
                name = args.Length > 2 ? string.Join(" ", args[2..]) : null;
                break;
            case "forget":
                sessionId = args.Length > 1 ? args[1] : null;
                break;
            case "who":
                sessionId = args.Length > 1 ? args[1] : Paths.EnvSessionId();
                break;
        }
        var (ok, text) = RunAction(action, seconds, sessionId, name);
        if (!ok)
        {
            Console.Error.WriteLine(text);
            return ExitInvalidInput;
        }
        Console.WriteLine(text);
        return ExitOk;
    }

    /// <summary>The MCP tool `speaker` {action, seconds, session_id, name}; session_id defaults to this
    /// server's own session.</summary>
    public static (string Text, bool IsError) Tool(JsonObject args)
    {
        string action = "status";
        if (args.TryGetPropertyValue("action", out var a) && a is not null)
        {
            if (a.GetValueKind() != System.Text.Json.JsonValueKind.String || !Actions.Contains(a.GetValue<string>().Trim().ToLowerInvariant()))
                return ($"invalid action: {a.ToJsonString()} (expected {string.Join(", ", Actions)})", true);
            action = a.GetValue<string>();
        }
        double? seconds = null;
        if (args.TryGetPropertyValue("seconds", out var sec) && sec is not null)
        {
            if (sec.GetValueKind() != System.Text.Json.JsonValueKind.Number) return ("seconds must be a number", true);
            seconds = SpeechHistory.Number(args, "seconds");
        }
        string? sessionId = null;
        if (args.TryGetPropertyValue("session_id", out var sid) && sid is not null)
        {
            if (sid.GetValueKind() != System.Text.Json.JsonValueKind.String) return ("session_id must be a string", true);
            sessionId = sid.GetValue<string>();
        }
        string? name = null;
        if (args.TryGetPropertyValue("name", out var n) && n is not null)
        {
            if (n.GetValueKind() != System.Text.Json.JsonValueKind.String) return ("name must be a string", true);
            name = n.GetValue<string>();
        }
        try
        {
            var (ok, text) = RunAction(action, seconds, string.IsNullOrEmpty(sessionId) ? Paths.EnvSessionId() : sessionId, name);
            return (text, !ok);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ($"speaker failed: {e.Message}", true);
        }
    }
}

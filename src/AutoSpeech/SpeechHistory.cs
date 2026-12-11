using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AutoSpeech;

/// <summary>The speech history (ADR-020), ported from speech_history.py: every line played, kept as
/// <c>&lt;stamp&gt;-&lt;id&gt;.wav</c> and its sidecar <c>&lt;stamp&gt;-&lt;id&gt;.json</c> in the history folder. The sidecar
/// is written last, so a line without one is not in the history. After each archive the oldest lines go
/// until the store is within <c>max_gb</c>; <c>keep</c> is only how many of the newest lines the player
/// and <c>history list</c> show (it deletes nothing, as in Python and the shipped tool description).
/// Settings: history.toml [history] enabled, max_gb, keep, player, rate, show_list.</summary>
public static class SpeechHistory
{
    public const string ConfigFileName = "history.toml";
    public const string Section = "history";
    public const bool DefaultEnabled = true;
    public const double DefaultMaxGb = 20.0;
    public const int DefaultKeep = 200;
    public const bool DefaultPlayer = false;
    public const double DefaultRate = 1.0;
    public const double MinRate = 0.25;
    public const double MaxRate = 4.0;
    public const bool DefaultShowList = false;
    public const int MinKeep = 1;
    public const double BytesPerGb = 1_000_000_000;
    public const double OrphanGraceSeconds = 60.0;
    public const int SidecarVersion = 1;
    public const string TimingEstimate = "estimate";
    public const string TimingSynthesizer = "synthesizer";
    public const string EstimateMethod =
        "word length in characters, plus a pause after commas and sentence ends, spread over the clip's duration";
    public const double SentencePauseChars = 6.0;
    public const double ClausePauseChars = 3.0;
    public const int ExitOk = 0;
    public const int ExitInvalidInput = 2;

    public static readonly string[] Actions = ["list", "status", "on", "off", "max-gb", "keep", "player-on", "player-off"];

    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    static readonly Regex Word = new(@"\S+", RegexOptions.CultureInvariant);
    static readonly Regex SentenceEnd = new("[.!?…:;]+[\"'”’)\\]]*$", RegexOptions.CultureInvariant);
    static readonly Regex ClauseEnd = new("[,—–]+[\"'”’)\\]]*$", RegexOptions.CultureInvariant);
    static readonly Regex SayCommand = new(@"\[\[\s*([A-Za-z]+)\s*([^\]]*?)\s*\]\]", RegexOptions.CultureInvariant);
    static readonly Regex NonWord = new(@"\W", RegexOptions.CultureInvariant);
    static readonly Regex SpacesAroundNewline = new(@"[ \t]*\n[ \t]*", RegexOptions.CultureInvariant);
    static readonly Regex SpaceRuns = new(@"[ \t]{2,}", RegexOptions.CultureInvariant);

    /// <summary>history.toml, read and checked. Problems are kept for <c>status</c>, never thrown.</summary>
    public sealed record Settings(
        bool Enabled,
        double MaxGb,
        int Keep,
        bool Player,
        double Rate,
        bool ShowList,
        string? ConfigPath,
        List<string> Problems);

    /// <summary>One complete line on disk: its stem ("&lt;stamp&gt;-&lt;id&gt;") and the bytes of its WAV and sidecar.</summary>
    public readonly record struct Entry(string Stem, long Bytes);

    // ------------------------------------------------------------------
    // Where things live
    // ------------------------------------------------------------------

    /// <summary>$AUTO_SPEECH_HISTORY_CONFIG, else history.toml in the config folder.</summary>
    public static string ConfigPath => Paths.Env("AUTO_SPEECH_HISTORY_CONFIG") ?? Paths.ConfigFile(ConfigFileName);

    /// <summary>$AUTO_SPEECH_HISTORY_DIR, else the state folder's history/.</summary>
    public static string Dir => Paths.Env("AUTO_SPEECH_HISTORY_DIR") ?? Paths.HistoryDir;

    static string LockAnchor => Dir + Path.DirectorySeparatorChar;

    // ------------------------------------------------------------------
    // Settings
    // ------------------------------------------------------------------

    public static Settings LoadSettings()
    {
        var path = ConfigPath;
        var problems = new List<string>();
        var defaults = new Settings(DefaultEnabled, DefaultMaxGb, DefaultKeep, DefaultPlayer, DefaultRate, DefaultShowList, null, problems);
        if (!File.Exists(path)) return defaults;
        var doc = Toml.Load(path);
        if (!doc.TryGetValue(Section, out var s)) return defaults with { ConfigPath = path };

        var enabled = ReadBool(s, "enabled", DefaultEnabled, problems);
        var maxGb = DefaultMaxGb;
        if (s.TryGetValue("max_gb", out var g))
        {
            if (g is double d && d > 0) maxGb = d;
            else problems.Add($"[{Section}] max_gb should be a number of gigabytes > 0, got {g}");
        }
        var keep = DefaultKeep;
        if (s.TryGetValue("keep", out var k))
        {
            if (k is double d && d >= MinKeep && d == Math.Floor(d) && d <= int.MaxValue) keep = (int)d;
            else problems.Add($"[{Section}] keep should be a whole number >= {MinKeep}, got {k}");
        }
        var player = ReadBool(s, "player", DefaultPlayer, problems);
        var rate = DefaultRate;
        if (s.TryGetValue("rate", out var r))
        {
            if (r is double d && d >= MinRate && d <= MaxRate) rate = d;
            else problems.Add($"[{Section}] rate should be a number from {MinRate:G} to {MaxRate:G}, got {r}");
        }
        var showList = ReadBool(s, "show_list", DefaultShowList, problems);
        return new Settings(enabled, maxGb, keep, player, rate, showList, path, problems);
    }

    static bool ReadBool(Dictionary<string, object> section, string key, bool fallback, List<string> problems)
    {
        if (!section.TryGetValue(key, out var v)) return fallback;
        if (v is bool b) return b;
        problems.Add($"[{Section}] {key} should be true or false, got {v}");
        return fallback;
    }

    /// <summary>The file speech_history.py writes, line for line (rate and show_list kept as they are).</summary>
    public static string ToToml(Settings settings)
    {
        var sb = new StringBuilder();
        sb.Append("# auto-speech: every line played, kept as a WAV and a sidecar, up to max_gb on disk (ADR-020).\n");
        sb.Append('[').Append(Section).Append("]\n");
        sb.Append("enabled = ").Append(settings.Enabled ? "true" : "false").Append('\n');
        sb.Append("max_gb = ").Append(Toml.Format(settings.MaxGb)).Append('\n');
        sb.Append("keep = ").Append(settings.Keep.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("player = ").Append(settings.Player ? "true" : "false").Append('\n');
        sb.Append("rate = ").Append(Toml.Format(settings.Rate)).Append('\n');
        sb.Append("show_list = ").Append(settings.ShowList ? "true" : "false").Append('\n');
        return sb.ToString();
    }

    static Settings Save(Settings settings)
    {
        var path = ConfigPath;
        Files.WriteAtomic(path, ToToml(settings));
        return settings with { ConfigPath = path, Problems = [] };
    }

    // ------------------------------------------------------------------
    // Archive and evict
    // ------------------------------------------------------------------

    /// <summary>Copy a played WAV into the history with its sidecar, then evict to <c>max_gb</c>. Null when
    /// the history is off or the WAV cannot be read. <paramref name="meta"/> keys (all optional):
    /// text, session_id, sender (or name; defaults to the session's desk name), priority, voice_id, speed,
    /// source_hash, word_timings (array of {w,start,end} from a synthesizer; estimated when absent),
    /// spoken_at (epoch; default now), said_at (epoch, when the line came if heard later), origin_file,
    /// line_id (the speak request's id). Returns the archived WAV path.</summary>
    public static string? Archive(string wavPath, JsonObject meta)
    {
        var settings = LoadSettings();
        if (!settings.Enabled || !File.Exists(wavPath)) return null;
        var when = Number(meta, "spoken_at") ?? Files.Now();
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var stem = StemFor(when, id);
        var sidecar = Sidecar(wavPath, meta, when, id, stem);
        var dir = Dir;
        try
        {
            return Files.WithLock(LockAnchor, () =>
            {
                Directory.CreateDirectory(dir);
                var dstWav = Path.Combine(dir, stem + ".wav");
                var tmpWav = Path.Combine(dir, "." + stem + ".wav.tmp");
                File.Copy(wavPath, tmpWav, overwrite: true);
                File.Move(tmpWav, dstWav, overwrite: true);
                var tmpJson = Path.Combine(dir, "." + stem + ".json.tmp");
                File.WriteAllText(tmpJson, sidecar.ToJsonString(Indented) + "\n", new UTF8Encoding(false));
                File.Move(tmpJson, Path.Combine(dir, stem + ".json"), overwrite: true);
                PruneUnlocked(settings.MaxGb);
                return dstWav;
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>"&lt;UTC yyyyMMdd-HHmmss&gt;-&lt;ms&gt;-&lt;id&gt;": in UTC so names sort in time order across a clock change.</summary>
    public static string StemFor(double when, string id)
    {
        var utc = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Floor(when * 1000)).UtcDateTime;
        var ms = (int)(when % 1 * 1000);
        return $"{utc.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{ms:000}-{id}";
    }

    static JsonObject Sidecar(string wavPath, JsonObject meta, double when, string id, string stem)
    {
        var text = Files.Str(meta, "text") ?? "";
        var duration = WavSeconds(wavPath);
        JsonObject timings;
        if (meta["word_timings"] is JsonArray given)
            timings = new JsonObject { ["source"] = TimingSynthesizer, ["words"] = given.DeepClone() };
        else
            timings = new JsonObject
            {
                ["source"] = TimingEstimate,
                ["method"] = EstimateMethod,
                ["words"] = EstimateWordTimings(text, duration),
            };
        var sessionId = NullIfBlank(Files.Str(meta, "session_id"));
        var sender = NullIfBlank(Files.Str(meta, "sender")) ?? NullIfBlank(Files.Str(meta, "name"))
            ?? (sessionId is null ? null : SpeakerAttribution.NameOf(sessionId));
        var priority = Number(meta, "priority") is double p ? (int?)(int)p : null;
        var local = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Floor(when * 1000)).ToLocalTime();
        var sidecar = new JsonObject
        {
            ["version"] = SidecarVersion,
            ["id"] = id,
            ["text"] = StripSayMarkup(text),
            ["spoken_at"] = local.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture),
            ["spoken_at_epoch"] = Math.Round(when, 3),
            ["sender"] = new JsonObject { ["session_id"] = sessionId, ["name"] = sender },
            ["priority"] = priority,
            ["priority_name"] = priority is int pi ? PriorityName(pi) : null,
            ["duration_seconds"] = Math.Round(duration, 3),
            ["word_timings"] = timings,
            ["wav"] = stem + ".wav",
            ["voice_id"] = Files.Str(meta, "voice_id") ?? "",
            ["speed"] = Number(meta, "speed") ?? 1.0,
            ["source_hash"] = NullIfBlank(Files.Str(meta, "source_hash")),
            ["origin_file"] = NullIfBlank(CleanOriginFile(Files.Str(meta, "origin_file"))),
            ["line_id"] = NullIfBlank(Files.Str(meta, "line_id")?.Trim()),
        };
        if (Number(meta, "said_at") is double said && said > 0 && said < when)
            sidecar["said_at_epoch"] = Math.Round(said, 3);
        return sidecar;
    }

    static string? PriorityName(int p) => p switch
    {
        0 => "alarm",
        1 => "user interrupt",
        2 => "explicit",
        3 => "autoplay",
        4 => "narration",
        _ => null,
    };

    static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    /// <summary>A JSON number as a double, whether the node was parsed from text or built from an int.</summary>
    public static double? Number(JsonNode? node, string key)
    {
        if (node is not JsonObject o || !o.TryGetPropertyValue(key, out var v) || v is null) return null;
        if (v.GetValueKind() != JsonValueKind.Number) return Files.Num(node, key);
        return double.Parse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    static double WavSeconds(string path)
    {
        try
        {
            return Wav.Seconds(Wav.ReadMono(path).Length);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return 0.0;
        }
    }

    /// <summary>The caller's origin file as a bare name, or "" when it is none or not a usable name.</summary>
    public static string CleanOriginFile(string? raw)
    {
        if (raw is null) return "";
        var name = Path.GetFileName(raw.Trim());
        if (name is "" or "." or ".." || name.Length > 255 || name.Any(c => c < 32)) return "";
        return name;
    }

    /// <summary>Apply the caps from history.toml: delete the oldest lines until the store is within
    /// max_gb (the newest line always stays), and leftovers of an archive cut short.</summary>
    public static void Evict() => Prune(LoadSettings().MaxGb);

    /// <summary>Evict to <paramref name="maxGb"/>; returns how many lines went.</summary>
    public static int Prune(double maxGb)
    {
        if (!Directory.Exists(Dir)) return 0;
        try
        {
            return Files.WithLock(LockAnchor, () => PruneUnlocked(maxGb));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    static int PruneUnlocked(double maxGb)
    {
        var (entries, leftovers) = Scan();
        var limit = maxGb * BytesPerGb;
        var total = entries.Sum(e => e.Bytes);
        var removed = 0;
        var dir = Dir;
        for (var i = 0; i < entries.Count - 1 && total > limit; i++)
        {
            File.Delete(Path.Combine(dir, entries[i].Stem + ".wav"));
            File.Delete(Path.Combine(dir, entries[i].Stem + ".json"));
            total -= entries[i].Bytes;
            removed++;
        }
        var now = Files.Now();
        foreach (var (path, mtime) in leftovers)
            if (now - mtime > OrphanGraceSeconds) File.Delete(path);
        return removed;
    }

    /// <summary>One directory listing, no sidecar read: every complete line oldest first, and the leftovers
    /// of an archive cut short (a WAV with no sidecar, a dot-.tmp) with their mtimes.</summary>
    public static (List<Entry> Entries, List<(string Path, double Mtime)> Leftovers) Scan()
    {
        var entries = new List<Entry>();
        var leftovers = new List<(string, double)>();
        var dir = Dir;
        if (!Directory.Exists(dir)) return (entries, leftovers);
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        var wavTimes = new Dictionary<string, double>(StringComparer.Ordinal);
        var complete = new HashSet<string>(StringComparer.Ordinal);
        foreach (var info in new DirectoryInfo(dir).EnumerateFiles())
        {
            var name = info.Name;
            if (name.StartsWith('.'))
            {
                if (name.EndsWith(".tmp", StringComparison.Ordinal)) leftovers.Add((info.FullName, Epoch(info)));
                continue;
            }
            var isJson = name.EndsWith(".json", StringComparison.Ordinal);
            if (!isJson && !name.EndsWith(".wav", StringComparison.Ordinal)) continue;
            var stem = name[..name.LastIndexOf('.')];
            sizes[stem] = sizes.GetValueOrDefault(stem) + info.Length;
            if (isJson) complete.Add(stem);
            else wavTimes[stem] = Epoch(info);
        }
        foreach (var (stem, mtime) in wavTimes)
            if (!complete.Contains(stem)) leftovers.Add((Path.Combine(dir, stem + ".wav"), mtime));
        var stems = complete.ToList();
        stems.Sort(StringComparer.Ordinal);
        foreach (var stem in stems) entries.Add(new Entry(stem, sizes.GetValueOrDefault(stem)));
        return (entries, leftovers);
    }

    static double Epoch(FileInfo info) => new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds() / 1000.0;

    /// <summary>The newest <paramref name="limit"/> lines' sidecars, newest first, each with wav_path and
    /// sidecar_path added.</summary>
    public static List<JsonObject> Newest(int limit)
    {
        var (entries, _) = Scan();
        var dir = Dir;
        var lines = new List<JsonObject>();
        for (var i = entries.Count - 1; i >= 0 && lines.Count < limit; i--)
        {
            var json = Path.Combine(dir, entries[i].Stem + ".json");
            if (Files.ReadJson(json) is not JsonObject sidecar) continue;
            sidecar["wav_path"] = Path.Combine(dir, entries[i].Stem + ".wav");
            sidecar["sidecar_path"] = json;
            lines.Add(sidecar);
        }
        return lines;
    }

    // ------------------------------------------------------------------
    // Word timings
    // ------------------------------------------------------------------

    /// <summary>Text as heard: say's [[…]] commands removed and the spaces they leave closed up.</summary>
    public static string StripSayMarkup(string? text)
    {
        text ??= "";
        if (!SayCommand.IsMatch(text)) return text;
        var output = SayCommand.Replace(text, " ");
        output = SpacesAroundNewline.Replace(output, "\n");
        output = SpaceRuns.Replace(output, " ");
        return output.Trim();
    }

    /// <summary>Each word with an estimated start and end in seconds ({w, start, end}): a word's share of
    /// the clip is its letters plus the pause after it; a [[slnc N]] is N ms of silence at its place.</summary>
    public static JsonArray EstimateWordTimings(string? text, double duration)
    {
        text ??= "";
        var words = new List<string>();
        var silences = new Dictionary<int, double>();
        var pos = 0;
        foreach (Match m in SayCommand.Matches(text))
        {
            words.AddRange(Word.Matches(text[pos..m.Index]).Select(w => w.Value));
            pos = m.Index + m.Length;
            if (m.Groups[1].Value.Equals("slnc", StringComparison.OrdinalIgnoreCase)
                && double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) && ms > 0)
            {
                var key = words.Count - 1;
                silences[key] = silences.GetValueOrDefault(key) + ms / 1000.0;
            }
        }
        words.AddRange(Word.Matches(text[pos..]).Select(w => w.Value));
        var result = new JsonArray();
        if (words.Count == 0 || duration <= 0) return result;
        silences = silences.Where(kv => kv.Key < words.Count - 1).ToDictionary(kv => kv.Key, kv => kv.Value);
        var fixedSeconds = silences.Values.Sum();
        if (fixedSeconds >= duration * 0.9)
        {
            silences.Clear();
            fixedSeconds = 0;
        }
        var spans = new List<(string W, double Speech, double Pause)>();
        foreach (var w in words)
        {
            var letters = NonWord.Replace(w, "").Length;
            var speech = (double)Math.Max(1, letters > 0 ? letters : w.Length);
            var pause = SentenceEnd.IsMatch(w) ? SentencePauseChars : ClauseEnd.IsMatch(w) ? ClausePauseChars : 0.0;
            spans.Add((w, speech, pause));
        }
        spans[^1] = (spans[^1].W, spans[^1].Speech, 0.0);
        var total = spans.Sum(s => s.Speech + s.Pause);
        var scale = (duration - fixedSeconds) / total;
        var t = silences.GetValueOrDefault(-1);
        for (var i = 0; i < spans.Count; i++)
        {
            var start = t;
            var end = start + spans[i].Speech * scale;
            result.Add((JsonNode)new JsonObject { ["w"] = spans[i].W, ["start"] = Math.Round(start, 3), ["end"] = Math.Round(end, 3) });
            t = end + spans[i].Pause * scale + silences.GetValueOrDefault(i);
        }
        result[^1]!["end"] = Math.Round(duration, 3);
        return result;
    }

    // ------------------------------------------------------------------
    // One verb for the CLI and the MCP tool
    // ------------------------------------------------------------------

    /// <summary>`auto-speech history &lt;action&gt; …` and the MCP tool. <paramref name="count"/> is the number
    /// for keep and how many lines list shows (default keep); <paramref name="gb"/> is the number for max-gb.</summary>
    public static (bool Ok, string Text) RunAction(string? action, int? count = null, double? gb = null, bool asJson = false)
    {
        action = (action ?? "list").Trim().ToLowerInvariant();
        if (action.Length == 0) action = "list";
        if (!Actions.Contains(action))
            return (false, $"history: unknown action '{action}' (expected {string.Join(" | ", Actions)})");
        switch (action)
        {
            case "list":
                {
                    var limit = LoadSettings().Keep;
                    if (count is not null)
                    {
                        if (count < 1) return (false, $"history list: count must be a whole number >= 1, got {count}");
                        limit = count.Value;
                    }
                    var total = Scan().Entries.Count;
                    var shown = Newest(limit);
                    if (asJson)
                    {
                        var lines = new JsonArray();
                        foreach (var line in shown) lines.Add((JsonNode)line);
                        return (true, new JsonObject { ["total"] = total, ["lines"] = lines }.ToJsonString(Indented));
                    }
                    return (true, FormatLines(shown, total));
                }
            case "status":
                return (true, FormatStatus(LoadSettings()));
            case "on":
            case "off":
                return (true, FormatStatus(Save(LoadSettings() with { Enabled = action == "on" })));
            case "player-on":
            case "player-off":
                return (true, FormatStatus(Save(LoadSettings() with { Player = action == "player-on" })));
            case "max-gb":
                {
                    if (gb is null || double.IsNaN(gb.Value))
                        return (false, $"history max-gb: give the most the store may hold, in GB (default {DefaultMaxGb:G})");
                    if (gb <= 0) return (false, $"history max-gb: must be > 0, got {Gb(gb.Value)}");
                    var settings = Save(LoadSettings() with { MaxGb = gb.Value });
                    var removed = Prune(gb.Value);
                    var head = removed > 0 ? $"pruned the {removed} oldest line{(removed != 1 ? "s" : "")}\n" : "";
                    return (true, head + FormatStatus(settings));
                }
            default:
                if (count is null) return (false, $"history keep: give how many of the newest lines the player shows (default {DefaultKeep})");
                if (count < MinKeep) return (false, $"history keep: must be >= {MinKeep}, got {count}");
                return (true, FormatStatus(Save(LoadSettings() with { Keep = count.Value })));
        }
    }

    static string Gb(double gb) => gb.ToString("G", CultureInfo.InvariantCulture) + " GB";

    static string Mb(long bytes) => (bytes / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB";

    public static string FormatStatus(Settings settings)
    {
        var (entries, _) = Scan();
        var n = entries.Count;
        var lines = new List<string>
        {
            $"speech history: {(settings.Enabled ? "on" : "off")}",
            $"max_gb: {Gb(settings.MaxGb)} on disk, the oldest pruned first",
            $"held now: {n} line{(n != 1 ? "s" : "")}, {Mb(entries.Sum(e => e.Bytes))}",
            $"keep: the player's view shows the newest {settings.Keep} line{(settings.Keep != 1 ? "s" : "")}",
            $"speech control: {(settings.Player ? "on" : "off")}",
            $"dir: {Dir}",
        };
        if (settings.ConfigPath is not null) lines.Add($"config: {settings.ConfigPath}");
        foreach (var p in settings.Problems) lines.Add($"warning: {p}");
        return string.Join("\n", lines);
    }

    public static string FormatLines(List<JsonObject> lines, int total)
    {
        if (lines.Count == 0) return "speech history: nothing played yet";
        var output = new List<string>
        {
            $"speech history: the last {lines.Count} of {total} line{(total != 1 ? "s" : "")}, newest first",
        };
        foreach (var line in lines)
        {
            var who = Files.Str(line["sender"], "name") ?? "-";
            var duration = Files.Num(line, "duration_seconds") ?? 0.0;
            var estimated = Files.Str(line["word_timings"], "source") == TimingEstimate ? " (timings estimated)" : "";
            var when = Files.Num(line, "spoken_at_epoch") ?? 0.0;
            var stamp = DateTimeOffset.FromUnixTimeMilliseconds((long)(when * 1000)).ToLocalTime()
                .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            output.Add($"  {Files.Str(line, "id")}  {stamp}  {duration.ToString("0.0", CultureInfo.InvariantCulture)} s  {who}{estimated}");
            output.Add($"      {Files.Str(line, "text")}");
            output.Add($"      {Files.Str(line, "wav_path")}");
        }
        return string.Join("\n", output);
    }

    /// <summary>`auto-speech history list [--limit N] [--json]|status|on|off|max-gb &lt;gb&gt;|keep &lt;n&gt;|player-on|player-off`
    /// (args exclude "history"). 0 ok, 2 invalid input.</summary>
    public static int Cli(string[] args)
    {
        var action = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "list";
        int? count = null;
        double? gb = null;
        var asJson = false;
        string? bad = null;
        switch (action)
        {
            case "list":
                for (var i = 1; i < args.Length; i++)
                {
                    if (args[i] == "--json") asJson = true;
                    else if (args[i] == "--limit" && i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                    {
                        count = n;
                        i++;
                    }
                    else bad = $"history list: unexpected argument '{args[i]}' (use --limit N, --json)";
                }
                break;
            case "max-gb":
                if (args.Length > 1 && double.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var g)) gb = g;
                break;
            case "keep":
                if (args.Length > 1 && int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var k)) count = k;
                break;
        }
        var (ok, text) = bad is null ? RunAction(action, count, gb, asJson) : (false, bad);
        if (!ok)
        {
            Console.Error.WriteLine(text);
            return ExitInvalidInput;
        }
        Console.WriteLine(text);
        return ExitOk;
    }

    /// <summary>The MCP tool `history` {action, count, gb, as_json}.</summary>
    public static (string Text, bool IsError) Tool(JsonObject args)
    {
        var action = "list";
        if (args.TryGetPropertyValue("action", out var a) && a is not null)
        {
            if (a.GetValueKind() != JsonValueKind.String || !Actions.Contains(a.GetValue<string>().Trim().ToLowerInvariant()))
                return ($"invalid action: {a.ToJsonString()} (expected {string.Join(", ", Actions)})", true);
            action = a.GetValue<string>();
        }
        int? count = null;
        if (args.TryGetPropertyValue("count", out var c) && c is not null)
        {
            if (c.GetValueKind() != JsonValueKind.Number) return ("count must be a whole number", true);
            var d = Number(args, "count")!.Value;
            if (d != Math.Floor(d) || d > int.MaxValue || d < int.MinValue) return ("count must be a whole number", true);
            count = (int)d;
        }
        double? gb = null;
        if (args.TryGetPropertyValue("gb", out var g) && g is not null)
        {
            if (g.GetValueKind() != JsonValueKind.Number) return ("gb must be a number", true);
            gb = Number(args, "gb");
        }
        var asJson = false;
        if (args.TryGetPropertyValue("as_json", out var j) && j is not null)
        {
            if (j.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) return ("as_json must be true or false", true);
            asJson = j.GetValue<bool>();
        }
        try
        {
            var (ok, text) = RunAction(action, count, gb, asJson);
            return (text, !ok);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ($"history failed: {e.Message}", true);
        }
    }

    /// <summary>Archive rendered PCM (the daemon's played line) the same way <see cref="Archive"/> archives a WAV:
    /// under the history lock, the WAV written to a dot-.tmp and moved in, the sidecar (say markup stripped)
    /// written last, then eviction to <c>max_gb</c> in decimal GB. <paramref name="extra"/> keys are added to the
    /// sidecar as they are (the daemon's heard_ms and cut_short). <paramref name="maxGb"/>, when given, is the
    /// caller's limit (the daemon's loaded settings); otherwise the history settings on disk. Null when the
    /// history is off or the disk refused.</summary>
    public static string? ArchivePcm(short[] pcm, JsonObject meta, double? maxGb = null, JsonObject? extra = null)
    {
        var settings = LoadSettings();
        if (!settings.Enabled) return null;
        var when = Number(meta, "spoken_at") ?? Files.Now();
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var stem = StemFor(when, id);
        var dir = Dir;
        try
        {
            return Files.WithLock(LockAnchor, () =>
            {
                Directory.CreateDirectory(dir);
                var tmpWav = Path.Combine(dir, "." + stem + ".wav.tmp");
                Wav.WriteMono(tmpWav, pcm);
                var sidecar = Sidecar(tmpWav, meta, when, id, stem);
                if (extra is not null)
                    foreach (var (key, value) in extra) sidecar[key] = value?.DeepClone();
                var dstWav = Path.Combine(dir, stem + ".wav");
                File.Move(tmpWav, dstWav, overwrite: true);
                var tmpJson = Path.Combine(dir, "." + stem + ".json.tmp");
                File.WriteAllText(tmpJson, sidecar.ToJsonString(Indented) + "\n", new UTF8Encoding(false));
                File.Move(tmpJson, Path.Combine(dir, stem + ".json"), overwrite: true);
                PruneUnlocked(maxGb ?? settings.MaxGb);
                return dstWav;
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

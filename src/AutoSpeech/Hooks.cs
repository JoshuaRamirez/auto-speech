using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AutoSpeech;

/// <summary>The Claude Code lifecycle hooks: <c>hook stop</c> (speak the end of a turn),
/// <c>hook narrator</c> (log a tool event for narration) and <c>hook bootstrap</c> (wake the daemon).
/// Hooks are on the hot path of every turn: no process spawns and at most one socket line when
/// things are well, every hook returns 0 and catches its own failures, and no hook ever sends
/// an interrupt (a prompt in session A must never stop session B's speech).</summary>
public static partial class Hooks
{
    public static string NarratorEventsFile => Path.Combine(Paths.RuntimeDir, "auto-speech-narrator-events.jsonl");

    /// <summary>Test seam for the stop hook's speak request. Null falls back to the socket.</summary>
    public static Func<JsonObject, JsonObject?>? Send { get; set; } = DefaultSend;

    public static JsonObject? DefaultSend(JsonObject request) =>
        SocketClient.Call(request, ensureDaemon: false, timeoutMs: 1500);

    public static readonly Dictionary<string, int> SummaryWords = new(StringComparer.Ordinal)
    {
        ["small"] = 120,
        ["medium"] = 250,
        ["large"] = 500,
    };

    public static int Run(string[] args, TextReader stdin, TextWriter stdout, TextWriter stderr)
    {
        var action = args.Length > 0 ? args[0].ToLowerInvariant() : null;
        if (action is not ("stop" or "stop-styled" or "narrator" or "bootstrap"))
        {
            stderr.WriteLine(action is null
                ? "hook: action required (stop | narrator | bootstrap)"
                : $"hook: unknown action {args[0]}");
            return CliDispatch.ExitInvalidInput;
        }
        if (action == "stop-styled")
        {
            if (args.Length < 2)
            {
                stderr.WriteLine("hook stop-styled: job file required");
                return CliDispatch.ExitInvalidInput;
            }
            return StopStyled(args[1], stderr);
        }
        var payload = ReadAll(stdin);
        return action switch
        {
            "stop" => Stop(payload, stderr),
            "narrator" => Narrator(payload, SafeCwd(), stderr),
            _ => Bootstrap(args.Contains("--force"), stderr),
        };
    }

    /// <summary>True when every hook should do nothing: a nested <c>claude -p</c> or the global mute.</summary>
    public static bool Suppressed() =>
        Environment.GetEnvironmentVariable("AUTO_SPEECH_SUPPRESS_HOOKS") == "1" || Paths.Muted;

    // ---------------------------------------------------------------- stop

    public static int Stop(string payloadJson, TextWriter stderr)
    {
        try
        {
            if (Suppressed()) return 0;
            var payload = ParseObject(payloadJson) ?? [];
            var sid = SessionId(payload) ?? "";
            if (!ConfigCommands.SessionAllowed(sid) || !ConfigCommands.IsEnrolled(sid)) return 0;
            TouchBeacon(sid);
            var text = SpeechText(payload);
            if (string.IsNullOrEmpty(text)) return 0;
            if (ConfigCommands.AutoplayMode().Mode != "raw" && StyleSkill.Configured(stderr) is not null
                && RawTurnText(payload) is { } source && StartStyledJob(sid, StopLineId(sid, text), source, text, stderr))
            {
                return 0;
            }
            var request = SocketClient.SpeakRequest(text, 3, sid, StopLineId(sid, text), sourceHash: null, source: "autoplay");
            var reply = (Send ?? DefaultSend)(request);
            if (reply is null) KickLaunchd();
        }
        catch (Exception e)
        {
            Complain(stderr, "stop", e);
        }
        return 0;
    }

    // ---------------------------------------------------------------- styled stop

    /// <summary>Test seam: start the styled worker for a job file; true when it started. The default runs
    /// <c>auto-speech hook stop-styled &lt;job&gt;</c> detached, its output to the styled log, so the Stop hook
    /// returns at once (a model rewrite takes longer than a hook may).</summary>
    public static Func<string, bool> StartStyled { get; set; } = DefaultStartStyled;

    public static string StyledLog => Path.Combine(Paths.RuntimeDir, "auto-speech-styled.log");

    /// <summary>The turn's own words before any cleaning: the payload's speech.spoken, its last assistant
    /// message, or the transcript's last assistant text.</summary>
    public static string? RawTurnText(JsonObject payload)
    {
        if (payload["speech"] is JsonObject speech && Files.Str(speech, "spoken")?.Trim() is { Length: > 0 } spoken) return spoken;
        var raw = StringValue(payload, "last_assistant_message");
        if (string.IsNullOrWhiteSpace(raw))
        {
            var transcript = StringValue(payload, "transcript_path") ?? StringValue(payload, "transcriptPath");
            raw = string.IsNullOrWhiteSpace(transcript) ? null : LastAssistantText(Paths.Expand(transcript));
        }
        return string.IsNullOrWhiteSpace(raw) ? null : raw;
    }

    /// <summary>Write the job (session, line id, the turn's own words, and the plain words to fall back on) and
    /// start the styled worker. False when it could not start; the caller then says the plain words now.</summary>
    public static bool StartStyledJob(string sid, string lineId, string source, string plain, TextWriter stderr)
    {
        try
        {
            Directory.CreateDirectory(Paths.RuntimeDir);
            var job = Path.Combine(Paths.RuntimeDir, $"auto-speech-styled-{lineId}.json");
            var body = new JsonObject { ["session_id"] = sid, ["line_id"] = lineId, ["source"] = source, ["plain"] = plain };
            Files.WriteAtomic(job, body.ToJsonString());
            if (StartStyled(job)) return true;
            File.Delete(job);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Complain(stderr, "stop", e);
        }
        return false;
    }

    public static bool DefaultStartStyled(string job)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return false;
        try
        {
            // sh backgrounds the worker with its own stdio, so nothing holds Claude's hook pipes open.
            var psi = new ProcessStartInfo("/bin/sh")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("\"$0\" hook stop-styled \"$1\" </dev/null >>\"$2\" 2>&1 &");
            psi.ArgumentList.Add(exe);
            psi.ArgumentList.Add(job);
            psi.ArgumentList.Add(StyledLog);
            using var sh = Process.Start(psi);
            if (sh is null) return false;
            sh.StandardInput.Close();
            return sh.WaitForExit(2000) && sh.ExitCode == 0;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>The styled worker: rewrite the turn in the configured style (its checker run, one retry), then
    /// say it on the turn's own line id. Any failure says the plain words instead, so a turn is never lost.</summary>
    public static int StopStyled(string jobFile, TextWriter stderr)
    {
        JsonObject? job;
        try
        {
            job = ParseObject(File.ReadAllText(jobFile));
            File.Delete(jobFile);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Complain(stderr, "stop-styled", e);
            return 0;
        }
        var sid = Files.Str(job, "session_id") ?? "";
        var lineId = Files.Str(job, "line_id") ?? "";
        var source = Files.Str(job, "source") ?? "";
        var plain = Files.Str(job, "plain") ?? "";
        if (sid.Length == 0 || lineId.Length == 0 || plain.Length == 0 || Suppressed()) return 0;
        try
        {
            var said = plain;
            var style = StyleSkill.Configured(stderr);
            if (style is not null && source.Length > 0)
            {
                var (mode, size) = ConfigCommands.AutoplayMode();
                var basePrompt = McpServer.RewritePrompt(mode == "summary" ? "summary" : "verbatim", size).Replace("{SOURCE}", source.Trim());
                var (text, passed, output) = StyleSkill.Rewrite(style, basePrompt);
                stderr.WriteLine($"{DateTimeOffset.Now:yyyy-MM-ddTHH:mm:sszzz} stop-styled {lineId} style={style.Name} "
                                 + (text is null ? "rewrite failed; plain words said" : $"checker={(style.Checker is null ? "none" : passed ? "passed" : "failed")}")
                                 + (output.Length > 0 ? $"\n{output}" : ""));
                if (text is not null) said = text;
            }
            var request = SocketClient.SpeakRequest(said, 3, sid, lineId, sourceHash: null, source: "autoplay");
            if ((Send ?? DefaultSend)(request) is null) KickLaunchd();
        }
        catch (Exception e)
        {
            Complain(stderr, "stop-styled", e);
        }
        return 0;
    }

    public static string StopLineId(string sid, string text)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12];
        return $"stop-{sid[..Math.Min(8, sid.Length)]}-{hash}";
    }

    public static void TouchBeacon(string sid)
    {
        try
        {
            ConfigCommands.Touch(Path.Combine(Paths.RuntimeDir, "auto-speech-last-stop." + sid));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    // ---------------------------------------------------------------- what is said

    /// <summary>What the stop hook would say for this payload; null to say nothing.</summary>
    public static string? SpeechText(JsonObject payload)
    {
        if (payload["speech"] is JsonObject speech)
        {
            if (Files.Bool(speech, "interesting") == false) return null;
            var spoken = Files.Str(speech, "spoken")?.Trim();
            if (!string.IsNullOrEmpty(spoken)) return spoken;
        }
        var raw = StringValue(payload, "last_assistant_message");
        if (string.IsNullOrWhiteSpace(raw))
        {
            var transcript = StringValue(payload, "transcript_path") ?? StringValue(payload, "transcriptPath");
            raw = string.IsNullOrWhiteSpace(transcript) ? null : LastAssistantText(Paths.Expand(transcript));
        }
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var (mode, size) = ConfigCommands.AutoplayMode();
        var cleaned = CleanForSpeech(raw);
        var said = mode == "summary" ? CapWords(cleaned, SummaryWords.GetValueOrDefault(size, 120)) : cleaned;
        return string.IsNullOrWhiteSpace(said) ? null : said;
    }

    /// <summary>The joined text blocks of the last assistant entry in a transcript JSONL that has any text.</summary>
    public static string? LastAssistantText(string transcriptPath)
    {
        if (!File.Exists(transcriptPath)) return null;
        string? last = null;
        foreach (var line in File.ReadLines(transcriptPath))
        {
            if (!line.Contains("\"assistant\"", StringComparison.Ordinal)) continue;
            var entry = ParseObject(line);
            if (entry is null || StringValue(entry, "type") != "assistant") continue;
            var text = MessageText(entry["message"]?["content"]);
            if (!string.IsNullOrWhiteSpace(text)) last = text;
        }
        return last;
    }

    public static string? MessageText(JsonNode? content)
    {
        if (content is JsonValue v && v.GetValueKind() == JsonValueKind.String) return v.GetValue<string>();
        if (content is not JsonArray blocks) return null;
        var texts = blocks
            .OfType<JsonObject>()
            .Where(b => StringValue(b, "type") == "text")
            .Select(b => StringValue(b, "text"))
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();
        return texts.Count == 0 ? null : string.Join("\n\n", texts);
    }

    /// <summary>Keep whole sentences, paragraph by paragraph, up to <paramref name="maxWords"/> words.
    /// A first sentence longer than the cap is cut at the cap.</summary>
    public static string CapWords(string text, int maxWords)
    {
        var kept = new List<string>();
        var count = 0;
        foreach (var paragraph in text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var sentences = new List<string>();
            foreach (var sentence in SentenceBreak().Split(paragraph.Trim()))
            {
                var words = sentence.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (count + words.Length > maxWords)
                {
                    if (count == 0) sentences.Add(string.Join(' ', words.Take(maxWords)));
                    if (sentences.Count > 0) kept.Add(string.Join(' ', sentences));
                    return string.Join("\n\n", kept);
                }
                count += words.Length;
                sentences.Add(sentence);
            }
            if (sentences.Count > 0) kept.Add(string.Join(' ', sentences));
        }
        return string.Join("\n\n", kept);
    }

    /// <summary>Markdown to plain speakable text: fenced code dropped, inline code unwrapped, heading,
    /// quote, bullet and number markers dropped, table rows and rules dropped, links reduced to their
    /// text, bare URLs and html tags dropped, whitespace collapsed, paragraph breaks kept as blank
    /// lines. [[rate N]] and [[slnc N]] speech markers pass through untouched.</summary>
    public static string CleanForSpeech(string markdown)
    {
        var paragraphs = new List<string>();
        var current = new List<string>();
        var inFence = false;
        foreach (var rawLine in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence || trimmed.StartsWith('|') || Rule().IsMatch(trimmed)) continue;
            if (trimmed.Length == 0)
            {
                Flush(paragraphs, current);
                continue;
            }
            var marked = LineMarker().IsMatch(trimmed);
            var line = CleanInline(LineMarker().Replace(trimmed, ""));
            if (line.Length == 0) continue;
            if (marked && !EndsSentence(line)) line += ".";
            current.Add(line);
        }
        Flush(paragraphs, current);
        return string.Join("\n\n", paragraphs);
    }

    public static string CleanInline(string line)
    {
        line = Image().Replace(line, "$1");
        line = Link().Replace(line, "$1");
        line = InlineCode().Replace(line, "$1");
        line = HtmlTag().Replace(line, "");
        line = BareUrl().Replace(line, "");
        line = Strong().Replace(line, "$2");
        line = Emphasis().Replace(line, "$1");
        return Spaces().Replace(line, " ").Trim();
    }

    static void Flush(List<string> paragraphs, List<string> current)
    {
        if (current.Count > 0) paragraphs.Add(string.Join(' ', current));
        current.Clear();
    }

    static bool EndsSentence(string line) => line[^1] is '.' or '!' or '?' or ':' or ';' or ']';

    // ---------------------------------------------------------------- narrator

    public static int Narrator(string payloadJson, string cwd, TextWriter stderr)
    {
        try
        {
            if (Suppressed()) return 0;
            var parsed = string.IsNullOrWhiteSpace(payloadJson) ? [] : ParseObject(payloadJson);
            var payload = parsed ?? new JsonObject { ["raw"] = payloadJson };
            var sid = SessionId(payload) ?? Paths.Env("CLAUDE_CODE_SESSION_ID");
            if (!ConfigCommands.NarrateEnabled(sid)) return 0;
            var record = new JsonObject
            {
                ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["cwd"] = cwd,
                ["pid"] = Environment.ProcessId,
                ["event"] = parsed is null ? "unknown" : StringValue(payload, "hook_event_name") ?? "unknown",
                ["payload"] = payload,
            };
            Directory.CreateDirectory(Path.GetDirectoryName(NarratorEventsFile)!);
            File.AppendAllText(NarratorEventsFile, record.ToJsonString() + "\n");
        }
        catch (Exception e)
        {
            Complain(stderr, "narrator", e);
        }
        return 0;
    }

    // ---------------------------------------------------------------- bootstrap

    /// <summary>Wake the daemon if it does not answer a ping. <paramref name="force"/> is accepted for
    /// the old hook command line; there is no environment to sync any more.</summary>
    public static int Bootstrap(bool force, TextWriter stderr)
    {
        try
        {
            if (Suppressed()) return 0;
            if (Client.Send(new JsonObject { ["action"] = "ping" }, 300) is null) KickLaunchd();
        }
        catch (Exception e)
        {
            Complain(stderr, "bootstrap", e);
        }
        return 0;
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Ask launchd to start the live daemon, without waiting. Never in a private runtime.</summary>
    public static void KickLaunchd()
    {
        if (Paths.IsPrivateRuntime) return;
        try
        {
            var psi = new ProcessStartInfo("/bin/launchctl")
            {
                UseShellExecute = false,
                RedirectStandardInput = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
            };
            psi.ArgumentList.Add("kickstart");
            psi.ArgumentList.Add(ConfigCommands.LaunchdTarget());
            Process.Start(psi)?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }
    }

    public static string? SessionId(JsonObject payload)
    {
        var sid = StringValue(payload, "session_id");
        if (string.IsNullOrEmpty(sid)) sid = StringValue(payload, "conversationId");
        return string.IsNullOrEmpty(sid) ? null : sid;
    }

    /// <summary>The value at <paramref name="key"/> as text (non-strings as their JSON), null if absent.</summary>
    public static string? StringValue(JsonObject o, string key) => Files.Str(o, key);

    public static JsonObject? ParseObject(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string ReadAll(TextReader stdin)
    {
        try
        {
            if (ReferenceEquals(stdin, Console.In) && !Console.IsInputRedirected) return "";
            return stdin.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            return "";
        }
    }

    public static string SafeCwd()
    {
        try
        {
            return Directory.GetCurrentDirectory();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    static void Complain(TextWriter stderr, string hook, Exception e)
    {
        try
        {
            stderr.WriteLine($"auto-speech hook {hook}: {e.GetType().Name}: {e.Message}");
        }
        catch (Exception)
        {
        }
    }

    [GeneratedRegex(@"(?<=[.!?])\s+")]
    private static partial Regex SentenceBreak();

    [GeneratedRegex(@"^(?:(?:#{1,6}\s+)|(?:>\s?)|(?:[-*+]\s+)|(?:\d+[.)]\s+))+")]
    private static partial Regex LineMarker();

    [GeneratedRegex(@"^([-*_])(?:\s*\1){2,}$")]
    private static partial Regex Rule();

    [GeneratedRegex(@"!\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex Image();

    [GeneratedRegex(@"(?<!\[)\[([^\[\]]+)\]\([^)]*\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"`+([^`]*)`+")]
    private static partial Regex InlineCode();

    [GeneratedRegex(@"</?[A-Za-z][^>]*>")]
    private static partial Regex HtmlTag();

    [GeneratedRegex(@"\b(?:https?://|www\.)\S+")]
    private static partial Regex BareUrl();

    [GeneratedRegex(@"(\*\*|__)(.+?)\1")]
    private static partial Regex Strong();

    [GeneratedRegex(@"(?<![\w*])\*(?!\s)([^*]+?)(?<!\s)\*(?![\w*])")]
    private static partial Regex Emphasis();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}

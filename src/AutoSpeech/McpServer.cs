using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoSpeech;

/// <summary>The stdio MCP server: newline-delimited JSON-RPC 2.0 on stdin/stdout, diagnostics on stderr.
/// Tools that make sound go through the daemon's socket ({"action": ...}); when the daemon cannot be
/// reached they say so and never play anything in this process. The global mute file silences every
/// tool that would speak.</summary>
public static class McpServer
{
    public const string ServerName = "auto-speech";
    public const string ServerVersion = "0.7.0";
    public const string DefaultProtocol = "2024-11-05";
    public const int MaxChars = 20000;

    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;

    const int PriorityExplicit = 2;
    const int PriorityAutoplay = 3;
    const string MuteNote = "auto-speech is globally muted (~/.claude/auto-speech.disabled)";
    const string Instructions =
        "Use the speak tool whenever the user asks to hear something out loud — say it, read it aloud, " +
        "speak it, voice it, text-to-speech it. It plays audio on this Mac. Write the text exactly as it " +
        "should be heard.";

    static readonly string[] SupportedProtocols = ["2025-06-18", "2025-03-26", "2024-11-05"];
    static readonly string[] Modes = ["summary", "verbatim", "raw"];
    static readonly string[] Sizes = ["small", "medium", "large"];
    static readonly string[] Switches = ["on", "off", "status"];
    static readonly string[] Scopes = ["all", "solo", "status"];
    static readonly string[] PlaybackActions = ["pause", "resume", "stop", "restart", "seek", "replay"];
    static readonly string[] MissedActions = ["list", "play", "clear"];

    static JsonArray? toolCache;

    // ---- transport -------------------------------------------------------------------------------

    /// <summary>Serve until stdin closes; one response line per request, flushed at once.</summary>
    public static int Run(string[] args)
    {
        var utf8 = new UTF8Encoding(false);
        using var input = new StreamReader(Console.OpenStandardInput(), utf8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true, NewLine = "\n" };
        return Serve(input, output);
    }

    /// <summary>The serve loop over any reader and writer (tests drive it with strings).</summary>
    public static int Serve(TextReader input, TextWriter output)
    {
        string? line;
        while ((line = input.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var response = HandleLine(line);
            if (response is not null)
            {
                output.Write(response.ToJsonString());
                output.Write('\n');
                output.Flush();
            }
        }
        return 0;
    }

    /// <summary>One raw line in; the response, or null when none is owed.</summary>
    public static JsonObject? HandleLine(string line)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(line);
        }
        catch (JsonException)
        {
            return Error(null, ParseError, "parse error");
        }
        return node is JsonObject request ? Handle(request) : Error(null, InvalidRequest, "invalid request");
    }

    /// <summary>One request in, its response out; null for a notification (no "id") or a stray response.</summary>
    public static JsonObject? Handle(JsonObject request)
    {
        var id = request["id"]?.DeepClone();
        var hasId = request.ContainsKey("id");
        if (request.TryGetPropertyValue("jsonrpc", out var version) && Files.Str(request, "jsonrpc") != "2.0" && version is not null)
            return hasId ? Error(id, InvalidRequest, "invalid request") : null;

        if (request["method"] is not JsonValue methodNode || methodNode.GetValueKind() != JsonValueKind.String)
        {
            if (hasId && (request.ContainsKey("result") || request.ContainsKey("error"))) return null;
            return Error(id, InvalidRequest, "invalid request");
        }
        var method = methodNode.GetValue<string>();
        if (!hasId) return null;

        var paramsNode = request["params"];
        if (paramsNode is not null && paramsNode is not JsonObject) return Error(id, InvalidParams, "params must be an object");
        var parameters = paramsNode as JsonObject ?? [];

        return method switch
        {
            "initialize" => Ok(id, Initialize(parameters)),
            "ping" => Ok(id, []),
            "tools/list" => Ok(id, new JsonObject { ["tools"] = ToolList() }),
            "tools/call" => ToolsCall(id, parameters),
            _ when method.StartsWith("notifications/", StringComparison.Ordinal) => null,
            _ => Error(id, MethodNotFound, $"method not found: {method}"),
        };
    }

    static JsonObject Initialize(JsonObject parameters)
    {
        var requested = Files.Str(parameters, "protocolVersion");
        return new JsonObject
        {
            ["protocolVersion"] = requested is not null && SupportedProtocols.Contains(requested) ? requested : DefaultProtocol,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = ServerName, ["version"] = ServerVersion },
            ["instructions"] = Instructions,
        };
    }

    static JsonObject ToolsCall(JsonNode? id, JsonObject parameters)
    {
        if (parameters["name"] is not JsonValue nameNode || nameNode.GetValueKind() != JsonValueKind.String)
            return Error(id, InvalidParams, "tools/call needs a tool name");
        var argsNode = parameters["arguments"];
        if (argsNode is not null && argsNode is not JsonObject) return Error(id, InvalidParams, "arguments must be an object");
        var arguments = (JsonObject?)argsNode?.DeepClone() ?? [];
        var name = nameNode.GetValue<string>();
        if (!ToolNames().Contains(name)) return Error(id, InvalidParams, $"unknown tool: {name}");
        return Ok(id, CallTool(name, arguments));
    }

    static JsonObject Ok(JsonNode? id, JsonObject result) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    static JsonObject Error(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    // ---- tools -----------------------------------------------------------------------------------

    /// <summary>The ten tool definitions, from the embedded mcp-tools.json (a fresh copy each call).</summary>
    public static JsonArray ToolList()
    {
        toolCache ??= LoadTools();
        return (JsonArray)toolCache.DeepClone();
    }

    static JsonArray LoadTools()
    {
        using var stream = typeof(McpServer).Assembly.GetManifestResourceStream("mcp-tools.json")
            ?? throw new InvalidOperationException("embedded resource mcp-tools.json is missing");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return JsonNode.Parse(reader.ReadToEnd()) as JsonArray
            ?? throw new InvalidOperationException("mcp-tools.json is not a JSON array");
    }

    /// <summary>Run one tool; always an MCP tool result {content:[{type:"text",text}], isError}.</summary>
    public static JsonObject CallTool(string name, JsonObject arguments)
    {
        (string Text, bool IsError) outcome;
        try
        {
            outcome = name switch
            {
                "speak" => Speak(arguments),
                "autoplay_turn" => AutoplayTurn(arguments),
                "narrate_event" => NarrateEvent(arguments),
                "playback_control" => PlaybackControl(arguments),
                "session_configure" => SessionConfigure(arguments),
                "sound_yield" => SoundYield.Tool(arguments),
                "missed" => MissedTool(arguments),
                "speaker" => SpeakerAttribution.Tool(arguments),
                "history" => SpeechHistory.Tool(arguments),
                "doctor" => Doctor.Tool(arguments),
                _ => Fail($"unknown tool: {name} (expected one of {string.Join(", ", ToolNames())})"),
            };
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[{ServerName}] {name} failed: {e}");
            outcome = Fail($"{name} failed: {e.Message}");
        }
        return ToolResult(outcome.Text, outcome.IsError);
    }

    public static JsonObject ToolResult(string text, bool isError) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = isError,
    };

    static IEnumerable<string> ToolNames() => ToolList().OfType<JsonObject>().Select(t => Files.Str(t, "name") ?? "");

    static (string, bool) Done(string text) => (text, false);

    static (string, bool) Fail(string text) => (text, true);

    static (string, bool) Unreachable(string what) =>
        Fail($"the auto-speech daemon is not answering at {Paths.Socket}; {what}. Nothing was played here: " +
             "start the daemon (launchd label dev.auto-speech.narrator, or `auto-speech daemon`) and try again.");

    // ---- speak -----------------------------------------------------------------------------------

    static (string, bool) Speak(JsonObject a)
    {
        if (!TryString(a, "text", out var text) || string.IsNullOrWhiteSpace(text)) return Fail("text must be a non-empty string");
        if (text.Length > MaxChars) return Fail($"text exceeds {MaxChars} characters");
        if (Paths.Muted) return Fail($"{MuteNote}; nothing was spoken");
        if (!TryString(a, "session_id", out var sessionId) || (sessionId is not null && sessionId.Trim().Length == 0))
            return Fail("session_id must be a non-empty string");
        if (!TryString(a, "line_id", out var lineId) || (lineId is not null && lineId.Trim().Length == 0))
            return Fail("line_id must be a non-empty string");

        var request = SpeakRequest(text, PriorityExplicit, sessionId ?? Paths.EnvSessionId(), lineId, null);
        var reply = Client.Send(request);
        if (reply is null) return Unreachable("nothing was spoken");
        if (IsErrorReply(reply)) return Fail($"the daemon did not queue the line: {ReplyMessage(reply)}");
        if (reply["line"] is JsonObject known)
            return Done($"Line {Files.Str(known, "line_id")} is already {Files.Str(known, "state")}; not queued again.");
        return Done($"Queued {text.Length} characters to speak.");
    }

    /// <summary>The daemon's speak request (the Python DaemonClient.speak payload). A line without an id
    /// gets one here, so a retried request is never queued twice.</summary>
    static JsonObject SpeakRequest(string text, int priority, string? sessionId, string? lineId, string? sourceHash) => new()
    {
        ["action"] = "speak",
        ["text"] = text,
        ["priority"] = priority,
        ["source_hash"] = sourceHash,
        ["session_id"] = sessionId,
        ["line_id"] = string.IsNullOrWhiteSpace(lineId) ? "client-" + Guid.NewGuid().ToString("N")[..16] : lineId.Trim(),
    };

    static bool IsErrorReply(JsonObject reply) => Files.Str(reply, "status") == "error";

    static string ReplyMessage(JsonObject reply) =>
        Files.Str(reply, "message") ?? Files.Str(reply, "error_code") ?? Files.Str(reply, "status") ?? "no reason given";

    // ---- autoplay_turn ---------------------------------------------------------------------------

    static (string, bool) AutoplayTurn(JsonObject a)
    {
        if (!TryString(a, "session_id", out var sessionId)) return Fail("session_id must be a string");
        if (sessionId is not null && sessionId.Trim().Length == 0) return Fail("session_id must be a non-empty string");
        if (!TryString(a, "transcript_path", out var transcriptPath)) return Fail("transcript_path must be a string");
        if (!TryString(a, "mode", out var modeArg) || (modeArg is not null && !Modes.Contains(modeArg)))
            return Fail("mode must be 'summary', 'verbatim', or 'raw'");
        if (!TryString(a, "size", out var sizeArg) || (sizeArg is not null && !Sizes.Contains(sizeArg)))
            return Fail("size must be 'small', 'medium', or 'large'");
        if (!TryInt(a, "ordinal", 1, out var ordinal) || ordinal < 1) return Fail("ordinal must be an integer >= 1");
        if (!TryBool(a, "bypass_llm", out var bypassArg)) return Fail("bypass_llm must be a boolean");
        if (Paths.Muted) return Fail($"{MuteNote}; nothing was spoken");

        sessionId ??= Paths.EnvSessionId();
        string transcript;
        if (!string.IsNullOrEmpty(transcriptPath))
        {
            if (!File.Exists(transcriptPath)) return Fail($"transcript not found: {transcriptPath}");
            transcript = transcriptPath;
        }
        else
        {
            var located = LocateTranscript(Directory.GetCurrentDirectory(), sessionId);
            if (located is null)
                return Fail(sessionId is null
                    ? "no transcript found for this session (no session id and no transcript for the working folder)"
                    : $"session transcript not found for session_id: {sessionId}");
            transcript = located;
        }

        var turns = AssistantTurns(transcript);
        if (turns.Count < ordinal)
            return Fail($"no qualifying assistant turn found: only {turns.Count} qualifying assistant messages available; you asked for #{ordinal}");
        var rawText = turns[^ordinal];

        var minLen = int.TryParse(Paths.Env("AUTO_SPEECH_AUTOPLAY_MIN_LEN"), out var m) ? m : 20;
        var rawLen = Encoding.UTF8.GetByteCount(rawText);
        if (rawLen < minLen) return Fail($"assistant turn text too short ({rawLen} chars < {minLen} chars); nothing to speak");

        var sourceHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawText + "\0system:1.0")));
        var (cfgMode, cfgSize, cfgBypass) = AutoplayConfig();
        var mode = modeArg ?? cfgMode;
        var size = sizeArg ?? cfgSize;
        var bypass = mode == "raw" || (bypassArg ?? cfgBypass);
        var toSpeak = bypass ? rawText : Rewrite(rawText, mode, size) ?? rawText;

        var reply = Client.Send(SpeakRequest(toSpeak, PriorityAutoplay, sessionId, null, sourceHash));
        if (reply is null) return Unreachable("the turn was not spoken");
        if (IsErrorReply(reply)) return Fail($"the daemon did not queue the turn: {ReplyMessage(reply)}");
        return Done($"Queued autoplay turn ({toSpeak.Length} chars, mode={mode}, hash={sourceHash[..16]}).");
    }

    /// <summary>The session transcript: ~/.claude/projects/&lt;slug&gt;/&lt;session&gt;.jsonl for the working folder
    /// (or a parent), else that session's file in any project; with no session, the newest transcript there.</summary>
    static string? LocateTranscript(string cwd, string? sessionId)
    {
        var root = Path.Combine(Paths.Home, ".claude", "projects");
        if (!Directory.Exists(root)) return null;
        var slugDir = ProjectSlugDir(root, cwd);
        if (sessionId is not null)
        {
            var own = slugDir is null ? null : Path.Combine(slugDir, sessionId + ".jsonl");
            if (own is not null && File.Exists(own)) return own;
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var candidate = Path.Combine(dir, sessionId + ".jsonl");
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }
        return slugDir is null
            ? null
            : new DirectoryInfo(slugDir).EnumerateFiles("*.jsonl").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName;
    }

    static string? ProjectSlugDir(string root, string cwd)
    {
        for (var dir = new DirectoryInfo(Path.GetFullPath(cwd)); dir is not null; dir = dir.Parent)
        {
            if (dir.Parent is null || dir.FullName == Paths.Home) break;
            foreach (var slug in SlugCandidates(dir.FullName).Distinct())
            {
                var candidate = Path.Combine(root, slug);
                if (Directory.Exists(candidate)) return candidate;
            }
            if (Directory.Exists(Path.Combine(dir.FullName, ".git"))) break;
        }
        return null;
    }

    static IEnumerable<string> SlugCandidates(string path)
    {
        yield return path.Replace('/', '-');
        yield return path.Replace('/', '-').Replace('.', '-');
        yield return new string(path.Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' ? c : '-').ToArray());
    }

    /// <summary>Every qualifying assistant turn's text, oldest first: an assistant record with at least one
    /// non-empty text block (joined by newlines), or a final PLANNER_RESPONSE.</summary>
    static List<string> AssistantTurns(string transcript)
    {
        var turns = new List<string>();
        foreach (var raw in File.ReadLines(transcript))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            JsonObject? record;
            try
            {
                record = JsonNode.Parse(raw) as JsonObject;
            }
            catch (JsonException)
            {
                continue;
            }
            var text = Files.Str(record, "type") switch
            {
                "assistant" when Files.Str(record?["message"], "role") == "assistant" => BlockText(record?["message"]?["content"]),
                "PLANNER_RESPONSE" when record?["tool_calls"] is not JsonArray { Count: > 0 } => BlockText(record?["content"]),
                _ => "",
            };
            if (text.Length > 0) turns.Add(text);
        }
        return turns;
    }

    static string BlockText(JsonNode? content)
    {
        if (content is JsonValue v && v.GetValueKind() == JsonValueKind.String) return v.GetValue<string>().Trim();
        if (content is not JsonArray blocks) return "";
        var texts = blocks
            .Select(b => b is JsonObject o
                ? (Files.Str(o, "type") is null or "text" ? Files.Str(o, "text") ?? "" : "")
                : b is JsonValue s && s.GetValueKind() == JsonValueKind.String ? s.GetValue<string>() : "")
            .Where(t => t.Trim().Length > 0);
        return string.Join("\n", texts).Trim();
    }

    /// <summary>[autoplay] mode / summary_size / bypass_llm from $AUTO_SPEECH_AUTOPLAY_CONFIG or
    /// autoplay.toml, with the AUTO_SPEECH_AUTOPLAY_MODE and AUTO_SPEECH_BYPASS_LLM overrides.</summary>
    static (string Mode, string Size, bool Bypass) AutoplayConfig()
    {
        var path = Paths.Env("AUTO_SPEECH_AUTOPLAY_CONFIG") ?? Paths.ConfigFile("autoplay.toml");
        var doc = Toml.Load(path);
        var mode = (Paths.Env("AUTO_SPEECH_AUTOPLAY_MODE") ?? doc.GetString("autoplay", "mode") ?? "summary").ToLowerInvariant();
        mode = mode switch
        {
            "raw" or "bypass" or "as_is" or "direct" => "raw",
            "summary" or "verbatim" => mode,
            _ => "summary",
        };
        var bypassEnv = Paths.Env("AUTO_SPEECH_BYPASS_LLM") ?? Paths.Env("AUTO_SPEECH_BYPASS_REWRITE");
        var bypass = bypassEnv is not null
            ? bypassEnv.ToLowerInvariant() is "1" or "true" or "yes" or "on"
            : doc.GetBool("autoplay", "bypass_llm") ?? doc.GetBool("autoplay", "bypass_rewrite") ?? false;
        if (bypass) mode = "raw";
        if (mode == "raw") bypass = true;
        var size = (doc.GetString("autoplay", "summary_size") ?? "small").ToLowerInvariant();
        if (!Sizes.Contains(size)) size = "small";
        return (mode, size, bypass);
    }

    /// <summary>The spoken rewrite of a turn through `claude -p`, started with the hook guard set and
    /// without this session's ids; null when it fails (the caller then speaks the raw turn).</summary>
    static string? Rewrite(string source, string mode, string size)
    {
        var prompt = RewritePrompt(mode, size).Replace("{SOURCE}", source.Trim());
        try
        {
            var psi = new ProcessStartInfo("claude")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in new[] { "-p", "--output-format", "text", "--allowed-tools", "" }) psi.ArgumentList.Add(arg);
            psi.Environment.Remove("CLAUDE_CODE_SESSION_ID");
            psi.Environment.Remove("CLAUDE_SESSION_ID");
            psi.Environment["AUTO_SPEECH_SUPPRESS_HOOKS"] = "1";
            using var process = Process.Start(psi);
            if (process is null) return null;
            var stdout = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            process.StandardInput.Write(prompt);
            process.StandardInput.Close();
            if (!process.WaitForExit(90_000))
            {
                process.Kill(entireProcessTree: true);
                Console.Error.WriteLine($"[{ServerName}] rewrite timed out; speaking the raw turn");
                return null;
            }
            var text = stdout.Result.Trim();
            return process.ExitCode == 0 && text.Length > 0 ? text : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Console.Error.WriteLine($"[{ServerName}] rewrite failed ({e.Message}); speaking the raw turn");
            return null;
        }
    }

    /// <summary>The rewrite prompt file for the mode and size, looked for in $AUTO_SPEECH_PROMPTS_DIR, the
    /// config folder's prompts/, and prompts/ beside the executable; a short built-in prompt otherwise.</summary>
    static string RewritePrompt(string mode, string size)
    {
        var file = mode == "verbatim" ? "audio_rewrite_prompt.txt" : $"audio_summary_{size}_prompt.txt";
        var dirs = new[] { Paths.Env("AUTO_SPEECH_PROMPTS_DIR"), Path.Combine(Paths.ConfigDir, "prompts"), Path.Combine(AppContext.BaseDirectory, "prompts") };
        foreach (var dir in dirs.OfType<string>())
        {
            var path = Path.Combine(dir, file);
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        var length = mode == "verbatim"
            ? "Keep every point; rewrite it only so it reads well aloud."
            : size switch
            {
                "large" => "Summarize it in at most eight sentences.",
                "medium" => "Summarize it in at most five sentences.",
                _ => "Summarize it in one to three sentences, at most 60 words.",
            };
        return "You are turning a prior assistant response into words to be read aloud. " + length +
               " Plain speakable prose: no markdown, no lists, no code, no file paths. Do not announce the summary; " +
               "start with the substance. Output only the words to speak.\n\nSOURCE:\n{SOURCE}\nEND SOURCE";
    }

    // ---- narrate_event ---------------------------------------------------------------------------

    static (string, bool) NarrateEvent(JsonObject a)
    {
        if (!TryString(a, "event", out var ev) || string.IsNullOrWhiteSpace(ev)) return Fail("event must be a non-empty string");
        var payloadNode = a["payload"];
        if (payloadNode is not null && payloadNode is not JsonObject) return Fail("payload must be an object");
        var payload = (JsonObject?)payloadNode?.DeepClone() ?? [];
        if (!TryString(a, "cwd", out var cwd)) return Fail("cwd must be a string");
        if (Paths.Muted) return Fail($"{MuteNote}; event not narrated");

        var sessionId = (NonBlank(Files.Str(a, "session_id"))
                         ?? NonBlank(Files.Str(payload, "session_id"))
                         ?? NonBlank(Files.Str(payload, "conversationId"))
                         ?? Paths.EnvSessionId() ?? "").Trim();
        if (sessionId.Length == 0)
            return Done("No session_id provided and session is not enrolled in narration; event ignored.");
        if (!File.Exists(Path.Combine(Paths.NarrateSessionsDir, sessionId)))
            return Done($"Session '{sessionId}' is not enrolled in narration; event ignored.");

        var record = new JsonObject
        {
            ["ts"] = (long)Files.Now(),
            ["cwd"] = cwd ?? Directory.GetCurrentDirectory(),
            ["pid"] = Environment.ProcessId,
            ["event"] = ev,
            ["payload"] = payload,
            ["session_id"] = sessionId,
        };
        if (NonBlank(Files.Str(a, "line_id")) is { } lineId) record["line_id"] = lineId.Trim();
        var eventsFile = NarratorEventsFile();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(eventsFile)!);
            File.AppendAllText(eventsFile, record.ToJsonString() + "\n", new UTF8Encoding(false));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Fail($"could not log narrator event: {e.Message}");
        }
        var note = Client.DaemonUp() ? "" : " The narrator daemon is not answering; the event waits in the log until it starts.";
        return Done($"Narrator event '{ev}' ingested for session '{sessionId}'.{note}");
    }

    /// <summary>The narrator's event log, beside the daemon's socket (the Python state_path).</summary>
    public static string NarratorEventsFile() => Path.Combine(Paths.RuntimeDir, "auto-speech-narrator-events.jsonl");

    // ---- playback_control ------------------------------------------------------------------------

    static (string, bool) PlaybackControl(JsonObject a)
    {
        var action = Files.Str(a, "action");
        if (action is null || !PlaybackActions.Contains(action))
            return Fail($"unknown action: {Quoted(a["action"])} (expected {string.Join(", ", PlaybackActions)})");
        return action switch
        {
            "stop" => PlaybackStop(),
            "resume" => PlaybackResume(),
            "pause" => PlaybackVerb(new JsonObject { ["action"] = "pause" }, "Playback paused."),
            "restart" => PlaybackVerb(new JsonObject { ["action"] = "restart" }, "Playback restarted."),
            "seek" => PlaybackSeek(Files.Str(a, "target")),
            _ => PlaybackReplay(a),
        };
    }

    static (string, bool) PlaybackStop()
    {
        var reply = Client.Send(new JsonObject { ["action"] = "interrupt", ["source"] = "mcp playback_control" });
        if (reply is null) return Unreachable("nothing could be stopped");
        if (IsErrorReply(reply)) return Fail($"the daemon did not stop: {ReplyMessage(reply)}");
        return Done("Playback stopped and queue cleared. Speech stays stopped: lines that arrive go on the missed list " +
                    "until playback_control resume (or the control's play).");
    }

    static (string, bool) PlaybackResume()
    {
        if (Paths.Muted) return Fail($"{MuteNote}; cannot resume playback");
        var reply = Client.Send(new JsonObject { ["action"] = "resume" });
        if (reply is null) return Fail("No active playback session: the auto-speech daemon is not answering.");
        if (IsErrorReply(reply)) return Fail($"the daemon did not resume: {ReplyMessage(reply)}");
        if (Files.Bool(reply, "was_stopped") == true)
        {
            var n = (int)(Files.Num(reply, "set_aside") ?? 0);
            return Done($"Speech resumed after a stop; new lines play. {n} line{(n != 1 ? "s" : "")} the stop set aside" +
                        $" stay{(n == 1 ? "s" : "")} on the missed list for Play all or Play from.");
        }
        return Done("Playback resumed.");
    }

    static (string, bool) PlaybackVerb(JsonObject request, string doneText)
    {
        var reply = Client.Send(request);
        if (reply is null) return Fail("No active playback session: the auto-speech daemon is not answering.");
        if (IsErrorReply(reply)) return Fail($"the daemon refused {Files.Str(request, "action")}: {ReplyMessage(reply)}");
        return Done(doneText);
    }

    /// <summary>seek: "+N"/"-N" relative seconds, "N" absolute seconds, "end" the end of the line.</summary>
    static (string, bool) PlaybackSeek(string? target)
    {
        const string usage = "seek requires a target (+N, -N, N, or 'end')";
        target = target?.Trim();
        if (string.IsNullOrEmpty(target)) return Fail(usage);
        var request = new JsonObject { ["action"] = "seek", ["target"] = target };
        if (target == "end")
        {
            request["end"] = true;
        }
        else
        {
            var relative = target[0] is '+' or '-';
            var number = target[0] == '+' ? target[1..] : target;
            if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                || !double.IsFinite(seconds) || (!relative && seconds < 0))
                return Fail(usage);
            request["seconds"] = seconds;
            request["relative"] = relative;
        }
        return PlaybackVerb(request, $"Seek to {target} successful.");
    }

    static (string, bool) PlaybackReplay(JsonObject a)
    {
        if (Paths.Muted) return Fail($"{MuteNote}; replay suppressed");
        if (!TryInt(a, "ordinal", 1, out var ordinal) || ordinal < 1)
            return Fail($"ordinal must be an integer >= 1, got {Quoted(a["ordinal"])}");
        var (pick, refusal) = PickHistoryLine(ordinal);
        if (pick is null) return Fail($"Nothing to replay: {refusal}");

        var reply = Client.Send(new JsonObject { ["action"] = "play_history", ["line_id"] = pick.Value.Id });
        if (reply is null) return Unreachable("the line was not replayed");
        var status = Files.Str(reply, "status");
        if (status is not ("ok" or "queued"))
            return Fail($"Replay not queued: the narrator did not queue line {pick.Value.Id}: {ReplyMessage(reply)}");
        var text = pick.Value.Text;
        var shown = text.Length > 80 ? text[..80] : text;
        return Done($"Replaying speech history line #{ordinal} (line {pick.Value.Id}): '{shown}'.");
    }

    /// <summary>The Nth newest speech history line that still has its WAV (sidecars are
    /// &lt;stamp&gt;-&lt;id&gt;.json, so name order is time order).</summary>
    static ((string Id, string Text)? Line, string Refusal) PickHistoryLine(int ordinal)
    {
        var dir = Paths.HistoryDir;
        var sidecars = Directory.Exists(dir)
            ? Directory.GetFiles(dir, "*.json").Where(f => !Path.GetFileName(f).StartsWith('.')).OrderByDescending(f => f, StringComparer.Ordinal).ToList()
            : [];
        if (sidecars.Count == 0) return (null, "the speech history is empty; nothing has been spoken yet.");
        if (ordinal > sidecars.Count)
            return (null, $"the speech history holds {sidecars.Count} line{(sidecars.Count != 1 ? "s" : "")}; you asked for #{ordinal}");
        var sidecar = sidecars[ordinal - 1];
        var stem = Path.GetFileNameWithoutExtension(sidecar);
        var data = Files.ReadJson(sidecar);
        var id = NonBlank(Files.Str(data, "id")) ?? stem[(stem.LastIndexOf('-') + 1)..];
        var wav = Path.ChangeExtension(sidecar, ".wav");
        if (!File.Exists(wav)) return (null, $"history line {id} has no audio file ({wav})");
        return ((id, Files.Str(data, "text") ?? ""), "");
    }

    // ---- session_configure -----------------------------------------------------------------------

    static (string, bool) SessionConfigure(JsonObject a)
    {
        var sessionId = NonBlank(Files.Str(a, "session_id"))?.Trim() ?? Paths.EnvSessionId() ?? "";
        var subsystem = Files.Str(a, "subsystem");
        var action = Files.Str(a, "action");
        var value = Files.Str(a, "value");
        var autoplay = Files.Str(a, "autoplay");
        var narrate = Files.Str(a, "narrate");
        var scope = Files.Str(a, "scope");
        var mode = Files.Str(a, "mode");
        var size = Files.Str(a, "size");

        if (subsystem is not null && subsystem is not ("autoplay" or "narrate"))
            return Fail($"invalid subsystem: '{subsystem}' (expected autoplay, narrate)");
        if (subsystem == "narrate" && action is not null)
        {
            if (!Switches.Contains(action)) return Fail($"invalid narrate action: '{action}' (expected on, off, status)");
            narrate ??= action;
        }
        else if (action is not null)
        {
            if (subsystem == "autoplay" && Switches.Contains(action))
            {
                autoplay ??= action;
            }
            else if (action is "mode" or "scope")
            {
                if (string.IsNullOrWhiteSpace(value)) return Fail($"action '{action}' requires 'value'");
                if (action == "scope") scope ??= value;
                else if (Sizes.Contains(value)) { mode ??= "summary"; size ??= value; }
                else mode ??= value;
            }
            else
            {
                return Fail(subsystem == "autoplay"
                    ? $"invalid autoplay action: '{action}' (expected on, off, status, mode, scope)"
                    : $"unhandled action '{action}' without valid subsystem");
            }
        }

        if (autoplay is not null && !Switches.Contains(autoplay)) return Fail($"invalid autoplay action: '{autoplay}' (expected on, off, status)");
        if (narrate is not null && !Switches.Contains(narrate)) return Fail($"invalid narrate action: '{narrate}' (expected on, off, status)");
        if (scope is not null && !Scopes.Contains(scope)) return Fail($"invalid scope action: '{scope}' (expected all, solo, status)");
        if (mode is not null && !Modes.Contains(mode)) return Fail($"invalid mode: '{mode}' (expected summary, verbatim, raw)");
        if (size is not null && !Sizes.Contains(size)) return Fail($"invalid size: '{size}' (expected small, medium, large)");
        if (sessionId.Length == 0 && (autoplay == "on" || narrate == "on" || scope == "solo"))
            return Fail($"{(autoplay == "on" ? "autoplay on" : narrate == "on" ? "narrate on" : "scope solo")} requires a session_id");

        var results = new List<string>();
        if (autoplay is not null) results.Add(ConfigureAutoplay(autoplay, sessionId));
        if (narrate is not null) results.Add(ConfigureNarrate(narrate, sessionId));
        if (scope is not null) results.Add(ConfigureScope(scope, sessionId));
        if (mode is not null || size is not null) results.Add(WriteAutoplayMode(mode, size));
        if (results.Count == 0)
        {
            var (cfgMode, cfgSize, _) = AutoplayConfig();
            results.Add(EnrollmentStatus(sessionId));
            results.Add(ScopeStatus(sessionId));
            results.Add($"mode={cfgMode} summary_size={cfgSize}");
        }
        return Done(string.Join("\n", results));
    }

    static string ConfigureAutoplay(string act, string sessionId)
    {
        switch (act)
        {
            case "on":
                TryDelete(Paths.MuteFile);
                Touch(Path.Combine(Paths.AutoplayEnabledDir, sessionId));
                return $"autoplay: enabled for session {sessionId}";
            case "off" when sessionId.Length > 0:
                TryDelete(Path.Combine(Paths.AutoplayEnabledDir, sessionId));
                return $"autoplay: disabled for session {sessionId}";
            case "off":
                Touch(Paths.MuteFile);
                return "autoplay: no session_id provided — set global mute marker (~/.claude/auto-speech.disabled)";
            default:
                return EnrollmentStatus(sessionId);
        }
    }

    static string ConfigureNarrate(string act, string sessionId)
    {
        var dir = Paths.NarrateSessionsDir;
        switch (act)
        {
            case "on":
                Touch(Path.Combine(dir, sessionId));
                TryDelete(Path.Combine(Directory.GetCurrentDirectory(), ".claude", "narrate.enabled"));
                return $"narrate: enabled for session {sessionId}" +
                       (Client.DaemonUp() ? "" : " (the narrator daemon is not answering yet; events wait in its log)");
            case "off" when sessionId.Length > 0:
                TryDelete(Path.Combine(dir, sessionId));
                return $"narrate: disabled for session {sessionId}";
            case "off":
                return "narrate off: no session_id provided";
            default:
                var enrolled = sessionId.Length > 0 && File.Exists(Path.Combine(dir, sessionId));
                var total = Directory.Exists(dir) ? Directory.EnumerateFileSystemEntries(dir).Count() : 0;
                var alive = Client.DaemonUp() ? "True" : "False";
                return $"narrate: session={(sessionId.Length > 0 ? sessionId : "<none>")}, enrolled={(enrolled ? "True" : "False")} " +
                       $"(total enrolled: {total}), daemon_alive={alive}";
        }
    }

    static string ConfigureScope(string act, string sessionId)
    {
        switch (act)
        {
            case "solo":
                Files.WriteAtomic(Paths.AutoplaySoloFile, sessionId);
                Touch(Path.Combine(Paths.AutoplayEnabledDir, sessionId));
                return $"autoplay scope: SOLO — only THIS session reads (spotlight={sessionId})";
            case "all":
                TryDelete(Paths.AutoplaySoloFile);
                return "autoplay scope: ALL — every enrolled session reads (default)";
            default:
                return ScopeStatus(sessionId);
        }
    }

    static string WriteAutoplayMode(string? mode, string? size)
    {
        var (cfgMode, cfgSize, _) = AutoplayConfig();
        var newMode = mode ?? cfgMode;
        var newSize = size ?? (newMode is "verbatim" or "raw" ? "small" : cfgSize);
        var path = Paths.ConfigFile("autoplay.toml");
        var doc = Toml.Load(path);
        var section = doc.Section("autoplay");
        section["mode"] = newMode;
        section["summary_size"] = newSize;
        Toml.Save(path, doc);
        return $"wrote {path}: mode={newMode} summary_size={newSize}";
    }

    static string EnrollmentStatus(string sessionId)
    {
        var dir = Paths.AutoplayEnabledDir;
        if (sessionId.Length > 0 && File.Exists(Path.Combine(dir, sessionId)))
            return $"autoplay: ON for this session (enrolled: {sessionId})";
        var count = Directory.Exists(dir) ? Directory.EnumerateFiles(dir).Count() : 0;
        var others = count > 0 ? $"; {count} other session(s) enrolled" : "";
        return sessionId.Length == 0
            ? $"autoplay: OFF — no session id to enroll{others}"
            : $"autoplay: OFF for this session (opt-in required){others}";
    }

    static string ScopeStatus(string sessionId)
    {
        var held = File.Exists(Paths.AutoplaySoloFile) ? NonBlank(File.ReadAllText(Paths.AutoplaySoloFile))?.Trim() : null;
        if (held is null) return "autoplay scope: ALL — every enrolled session reads (default)";
        return sessionId == held
            ? $"autoplay scope: SOLO — only THIS session reads (spotlight={held})"
            : $"autoplay scope: SOLO — only session {held} reads; this session is muted";
    }

    // ---- missed ----------------------------------------------------------------------------------

    static (string, bool) MissedTool(JsonObject a)
    {
        var raw = a["action"];
        var action = raw is null ? "list" : Files.Str(a, "action")?.Trim().ToLowerInvariant();
        if (raw is not null && (raw.GetValueKind() != JsonValueKind.String || !MissedActions.Contains(action)))
            return Fail($"invalid action: {Quoted(raw)} (expected {string.Join(", ", MissedActions)})");
        switch (action)
        {
            case "clear":
                var n = Missed.Clear();
                return Done($"missed speech: cleared {n} line{(n != 1 ? "s" : "")}");
            case "play":
                return PlayMissed();
            default:
                return Done(FormatMissed(Missed.Load(), Files.Now()));
        }
    }

    /// <summary>Queue every missed line, oldest first, over any other sound (hold false); the daemon
    /// takes each off the list once it has played. Held lines play by themselves.</summary>
    static (string, bool) PlayMissed()
    {
        var lines = Missed.Load();
        var toPlay = lines.Where(l => Files.Str(l, "status") == Missed.MissedStatus).ToList();
        var held = lines.Count(l => Files.Str(l, "status") == Missed.Held);
        var heldNote = held > 0 ? $"{held} held line{(held != 1 ? "s" : "")} will play by themselves when the sound stops" : "";
        if (toPlay.Count == 0) return Done("missed speech: nothing to replay" + (held > 0 ? "; " + heldNote : ""));

        var sent = 0;
        foreach (var line in toPlay)
        {
            var id = Files.Str(line, "id") ?? "";
            var request = MissedReplayRequest(line);
            if (request is null)
            {
                Missed.Remove(id);
                continue;
            }
            var reply = Client.Send(request);
            if (reply is null)
                return Fail($"missed speech: could not reach the auto-speech daemon at {Paths.Socket}; {sent} line(s) queued before that. Nothing was played here.");
            if (IsErrorReply(reply))
                return Fail($"missed speech: the daemon refused line {id}: {ReplyMessage(reply)}; {sent} line(s) queued before that");
            sent++;
        }
        var text = $"missed speech: replaying {sent} line{(sent != 1 ? "s" : "")}, oldest first, over any other sound; " +
                   "each leaves the list once it has played";
        return Done(held > 0 ? text + "\n" + heldNote : text);
    }

    static JsonObject? MissedReplayRequest(JsonObject line)
    {
        var id = Files.Str(line, "id");
        var text = Files.Str(line, "text");
        var sourceHash = Files.Str(line, "source_hash");
        JsonObject request;
        if (!string.IsNullOrEmpty(text))
        {
            request = new JsonObject
            {
                ["action"] = "speak",
                ["text"] = text,
                ["priority"] = PriorityExplicit,
                ["source_hash"] = sourceHash,
                ["voice_id"] = Files.Str(line, "voice_id") ?? "system",
                ["speed"] = Files.Num(line, "speed") ?? 1.0,
            };
            foreach (var key in new[] { "line_id", "session_id", "origin_file", "sender" })
                if (NonBlank(Files.Str(line, key)) is { } v) request[key] = v;
            request["line_id"] ??= "client-" + Guid.NewGuid().ToString("N")[..16];
        }
        else if (!string.IsNullOrEmpty(sourceHash))
        {
            request = new JsonObject { ["action"] = "play_cache", ["source_hash"] = sourceHash, ["priority"] = PriorityExplicit };
        }
        else
        {
            return null;
        }
        request["missed_id"] = id;
        request["hold"] = false;
        return request;
    }

    /// <summary>The missed list as `auto-speech missed` prints it.</summary>
    public static string FormatMissed(List<JsonObject> lines, double now)
    {
        if (lines.Count == 0) return "missed speech: nothing missed, nothing held";
        var held = lines.Count(l => Files.Str(l, "status") == Missed.Held);
        var missed = lines.Count(l => Files.Str(l, "status") == Missed.MissedStatus);
        var sb = new StringBuilder();
        sb.Append($"missed speech: {lines.Count} line{(lines.Count != 1 ? "s" : "")} you have not heard ({held} held, {missed} missed), oldest first");
        var i = 0;
        foreach (var l in lines)
        {
            i++;
            var queuedAt = Files.Num(l, "queued_at") ?? now;
            var waited = Files.Num(l, "waited_seconds") ?? 0;
            var who = l["held_for"] is JsonArray names && names.Any(n => !string.IsNullOrEmpty(n?.ToString()))
                ? string.Join(", ", names.Select(n => n?.ToString()).Where(n => !string.IsNullOrEmpty(n)))
                : "another app";
            var why = Files.Str(l, "status") == Missed.Held
                ? $"held {Math.Max(0, now - queuedAt):0} s so far while {who} plays"
                : Files.Str(l, "reason") switch
                {
                    "longest wait" => $"missed: longest wait ({waited:0} s) while {who} played",
                    "stale backlog" => $"missed: stale backlog ({waited:0} s old when its turn came)",
                    "interrupted" => $"missed: interrupted after {waited:0} s held",
                    "daemon restarted" => "missed: the daemon restarted while it was held",
                    "timed out" => "missed: timed out (its synthesis or playback ran past its budget)",
                    "meeting" => $"missed: in a meeting ({who})",
                    _ => "missed",
                };
            var text = Files.Str(l, "text");
            var hash = Files.Str(l, "source_hash");
            var label = !string.IsNullOrEmpty(text) ? text : !string.IsNullOrEmpty(hash) ? $"(cached audio {hash[..Math.Min(12, hash.Length)]})" : "(no text)";
            sb.Append($"\n  {i}. {Hms(queuedAt)}  {why}\n      {label}");
        }
        if (missed > 0)
            sb.Append("\nreplay the missed lines, oldest first: auto-speech missed --play\nmissed lines older than a day leave the list by themselves");
        if (held > 0) sb.Append($"\n{held} held line{(held != 1 ? "s" : "")} will play by themselves when the sound stops");
        sb.Append("\nforget all of them: auto-speech missed --clear");
        return sb.ToString();
    }

    static string Hms(double epoch)
    {
        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds((long)(epoch * 1000)).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return "--:--:--";
        }
    }

    // ---- argument helpers ------------------------------------------------------------------------

    /// <summary>An optional string argument: false when present (and not null) but not a string.</summary>
    static bool TryString(JsonObject a, string key, out string? value)
    {
        value = null;
        var node = a[key];
        if (node is null) return true;
        if (node.GetValueKind() != JsonValueKind.String) return false;
        value = node.GetValue<string>();
        return true;
    }

    /// <summary>An optional whole-number argument (default when absent): false when present but not one.</summary>
    static bool TryInt(JsonObject a, string key, int fallback, out int value)
    {
        value = fallback;
        var node = a[key];
        if (node is null) return true;
        if (node.GetValueKind() != JsonValueKind.Number) return false;
        var d = node.GetValue<double>();
        if (d != Math.Floor(d) || d > int.MaxValue || d < int.MinValue) return false;
        value = (int)d;
        return true;
    }

    /// <summary>An optional boolean argument: false when present but not true/false.</summary>
    static bool TryBool(JsonObject a, string key, out bool? value)
    {
        value = null;
        var node = a[key];
        if (node is null) return true;
        var kind = node.GetValueKind();
        if (kind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = kind == JsonValueKind.True;
        return true;
    }

    static string? NonBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    static string Quoted(JsonNode? node) => node is null ? "None" : node.ToJsonString();

    static void Touch(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path)) File.WriteAllBytes(path, []);
    }

    static void TryDelete(string path)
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

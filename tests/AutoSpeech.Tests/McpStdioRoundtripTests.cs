using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

/// <summary>A running `auto-speech mcp` on stdio: newline-delimited JSON-RPC 2.0, one message per line.</summary>
internal sealed class McpStdioClient : IDisposable
{
    public const string ProtocolVersion = "2025-06-18";
    public static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(60);

    readonly Process _process;
    readonly StringBuilder _stderr = new();
    int _nextId;

    public McpStdioClient(E2EDaemonHarness daemon)
    {
        var psi = E2E.StartInfo("mcp");
        daemon.ApplyEnvironment(psi);
        psi.Environment["CLAUDE_CODE_SESSION_ID"] = McpStdioRoundtripTests.SessionId;
        _process = new Process { StartInfo = psi };
        _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (_stderr) _stderr.AppendLine(e.Data); };
        _process.Start();
        _process.BeginErrorReadLine();
    }

    public string Stderr { get { lock (_stderr) return _stderr.ToString(); } }

    string Exited()
    {
        if (!_process.HasExited) return "still running";
        _process.WaitForExit();
        return $"exited with code {_process.ExitCode}; stderr: {Stderr.Trim()}";
    }

    async Task Write(JsonObject message)
    {
        try
        {
            await _process.StandardInput.WriteLineAsync(message.ToJsonString());
            await _process.StandardInput.FlushAsync();
        }
        catch (IOException e)
        {
            throw new InvalidOperationException($"auto-speech mcp did not take {message.ToJsonString()}: {e.Message}; {Exited()}", e);
        }
    }

    public Task Notify(string method, JsonObject? @params = null)
    {
        var msg = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (@params is not null) msg["params"] = @params;
        return Write(msg);
    }

    /// <summary>Send a request and return the response with the same id (server notifications and
    /// server-to-client requests in between are skipped).</summary>
    public async Task<JsonObject> Request(string method, JsonObject? @params = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        var msg = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (@params is not null) msg["params"] = @params;
        await Write(msg);

        using var cts = new CancellationTokenSource(ReplyTimeout);
        while (true)
        {
            string? line;
            try
            {
                line = await _process.StandardOutput.ReadLineAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"No reply to {method} within {ReplyTimeout.TotalSeconds:0}s; {Exited()}");
            }
            if (line is null) throw new InvalidOperationException($"auto-speech mcp closed stdout before answering {method}; {Exited()}");
            if (string.IsNullOrWhiteSpace(line)) continue;
            var reply = JsonNode.Parse(line) as JsonObject
                ?? throw new InvalidOperationException($"Not a JSON object on stdout: {line}");
            Assert.Equal("2.0", Files.Str(reply, "jsonrpc"));
            if (reply.ContainsKey("method")) continue;
            if (Files.Num(reply, "id") == id) return reply;
        }
    }

    public void Dispose()
    {
        try
        {
            _process.StandardInput.Close();
            if (!_process.WaitForExit(3000)) _process.Kill(entireProcessTree: true);
            _process.WaitForExit(5000);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            // Already gone.
        }
        _process.Dispose();
    }
}

/// <summary>`auto-speech mcp` end to end over stdio, with a private daemon behind it. Expected to fail
/// while Mcp.Run and Daemon.Run are still the "not built yet" stubs.</summary>
[Trait("Category", "E2E")]
public sealed class McpStdioRoundtripTests
{
    internal const string SessionId = "mcp-e2e";

    static readonly string[] ExpectedTools =
    [
        "speak", "autoplay_turn", "narrate_event", "playback_control", "session_configure",
        "sound_yield", "missed", "speaker", "history", "doctor",
    ];

    /// <summary>The smallest valid arguments for each tool, read off its inputSchema in mcp-tools.json
    /// (required fields only, plus a harmless status-style action where an action picks the behaviour).</summary>
    static JsonObject MinimalArguments(string tool, string speakLineId) => tool switch
    {
        "speak" => new() { ["text"] = "Model context protocol round trip test line.", ["session_id"] = SessionId, ["line_id"] = speakLineId },
        "autoplay_turn" => new() { ["session_id"] = SessionId },
        "narrate_event" => new() { ["event"] = "Stop", ["session_id"] = SessionId },
        "playback_control" => new() { ["action"] = "resume" },
        "session_configure" => new() { ["session_id"] = SessionId, ["autoplay"] = "status" },
        "sound_yield" => new() { ["action"] = "status" },
        "missed" => new() { ["action"] = "list" },
        "speaker" => new() { ["action"] = "status" },
        "history" => new() { ["action"] = "status" },
        "doctor" => new() { ["as_json"] = true },
        _ => throw new ArgumentOutOfRangeException(nameof(tool), tool, "no minimal arguments for this tool"),
    };

    static JsonObject Result(JsonObject reply, string what)
    {
        Assert.False(reply.ContainsKey("error"), $"{what} answered with a JSON-RPC error: {reply.ToJsonString()}");
        return reply["result"] as JsonObject ?? throw new Xunit.Sdk.XunitException($"{what} has no result object: {reply.ToJsonString()}");
    }

    [Fact]
    public async Task InitializeListAndCallEveryTool()
    {
        using var daemon = new E2EDaemonHarness();
        using var mcp = new McpStdioClient(daemon);

        var init = Result(await mcp.Request("initialize", new JsonObject
        {
            ["protocolVersion"] = McpStdioClient.ProtocolVersion,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "auto-speech-e2e", ["version"] = "1.0" },
        }), "initialize");
        Assert.Equal(McpStdioClient.ProtocolVersion, Files.Str(init, "protocolVersion"));
        Assert.True(init["capabilities"]?["tools"] is JsonObject, $"initialize does not offer tools: {init.ToJsonString()}");
        Assert.True(init["serverInfo"] is JsonObject, $"initialize has no serverInfo: {init.ToJsonString()}");

        await mcp.Notify("notifications/initialized");

        var list = Result(await mcp.Request("tools/list"), "tools/list");
        var tools = (list["tools"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var names = tools.Select(t => Files.Str(t, "name") ?? "").OrderBy(n => n, StringComparer.Ordinal).ToList();
        Assert.Equal(ExpectedTools.OrderBy(n => n, StringComparer.Ordinal), names);
        Assert.All(tools, t => Assert.True(t["inputSchema"] is JsonObject, $"{Files.Str(t, "name")} has no inputSchema"));

        var speakLineId = E2E.NewLineId("mcp");
        foreach (var tool in ExpectedTools)
        {
            var result = Result(await mcp.Request("tools/call", new JsonObject
            {
                ["name"] = tool,
                ["arguments"] = MinimalArguments(tool, speakLineId),
            }), $"tools/call {tool}");
            var content = result["content"] as JsonArray;
            Assert.True(content is { Count: > 0 }, $"tools/call {tool} returned no content: {result.ToJsonString()}");
            Assert.All(content!.OfType<JsonObject>(), c => Assert.False(string.IsNullOrEmpty(Files.Str(c, "type")), $"{tool} content item has no type"));

            if (tool == "speak")
            {
                Assert.NotEqual(true, Files.Bool(result, "isError"));
                var st = daemon.WaitStatus(speakLineId, s => Files.Str(s, Wire.State) is Wire.Queued or Wire.PlayingState or Wire.Done,
                    "to reach the daemon through the MCP speak tool", E2E.StartTimeout);
                Assert.NotEqual(Wire.Unknown, Files.Str(st, Wire.State));
                Assert.NotNull(daemon.LedgerLine(speakLineId));
            }
        }
    }
}

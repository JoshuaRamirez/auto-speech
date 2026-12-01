using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

/// <summary>The stdio MCP server: JSON-RPC framing, the tool list, and what each tool call
/// returns with the daemon down or answered by a fake daemon on the test socket.</summary>
[Collection(FeaturesTestEnv.Collection)]
public sealed class McpServerTests
{
    static readonly string[] ExpectedTools =
    [
        "speak", "autoplay_turn", "narrate_event", "playback_control", "session_configure",
        "sound_yield", "missed", "speaker", "history", "doctor",
    ];

    static JsonObject Request(object id, string method, JsonObject? @params = null)
    {
        var req = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonValue.Create(id), ["method"] = method };
        if (@params is not null) req["params"] = @params;
        return req;
    }

    static JsonObject ToolsCall(object id, string name, JsonObject? arguments = null) =>
        Request(id, "tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments ?? new JsonObject() });

    /// <summary>The text of the single text content item, after checking the result's shape.</summary>
    static string TextOf(JsonObject result)
    {
        var content = Assert.IsType<JsonArray>(result["content"]);
        Assert.NotEmpty(content);
        var item = Assert.IsType<JsonObject>(content[0]);
        Assert.Equal("text", (string?)item["type"]);
        var text = (string?)item["text"];
        Assert.NotNull(text);
        return text!;
    }

    static bool IsError(JsonObject result) => result["isError"] is JsonValue v && v.GetValue<bool>();

    [Fact]
    public void Initialize_ReturnsShape_AndEchoesRequestedVersion()
    {
        using var env = new FeaturesTestEnv();

        var reply = McpServer.Handle(Request(1, "initialize", new JsonObject { ["protocolVersion"] = "2024-11-05" }));

        Assert.NotNull(reply);
        Assert.Equal(1, (int?)reply!["id"]);
        var result = Assert.IsType<JsonObject>(reply["result"]);
        Assert.Equal("2024-11-05", (string?)result["protocolVersion"]);
        var capabilities = Assert.IsType<JsonObject>(result["capabilities"]);
        Assert.NotNull(capabilities["tools"]);
        Assert.Equal("auto-speech", (string?)result["serverInfo"]?["name"]);
    }

    [Fact]
    public void Initialize_WithoutVersion_DefaultsTo20241105()
    {
        using var env = new FeaturesTestEnv();

        var reply = McpServer.Handle(Request(2, "initialize"));

        Assert.Equal("2024-11-05", (string?)reply?["result"]?["protocolVersion"]);
    }

    [Fact]
    public void Notification_WithoutId_ReturnsNull()
    {
        using var env = new FeaturesTestEnv();

        var reply = McpServer.Handle(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });

        Assert.Null(reply);
    }

    [Fact]
    public void Ping_ReturnsEmptyResult()
    {
        using var env = new FeaturesTestEnv();

        var reply = McpServer.Handle(Request(3, "ping"));

        var result = Assert.IsType<JsonObject>(reply?["result"]);
        Assert.Empty(result);
        Assert.Null(reply!["error"]);
    }

    [Fact]
    public void ToolsList_ReturnsExactlyTheTenTools_EachWithInputSchema()
    {
        using var env = new FeaturesTestEnv();

        var reply = McpServer.Handle(Request(4, "tools/list"));

        var tools = Assert.IsType<JsonArray>(reply?["result"]?["tools"]);
        var names = tools.Select(t => (string?)t?["name"]).ToArray();
        Assert.Equal(ExpectedTools.OrderBy(n => n), names.OrderBy(n => n));
        foreach (var tool in tools) Assert.IsType<JsonObject>(tool?["inputSchema"]);
    }

    [Fact]
    public void ToolList_MatchesToolsListResult()
    {
        using var env = new FeaturesTestEnv();

        var names = McpServer.ToolList().Select(t => (string?)t?["name"]).OrderBy(n => n);

        Assert.Equal(ExpectedTools.OrderBy(n => n), names);
    }

    [Fact]
    public void UnknownMethod_IsMethodNotFound()
    {
        using var env = new FeaturesTestEnv();

        var reply = McpServer.Handle(Request(5, "no/such/method"));

        Assert.Equal(5, (int?)reply?["id"]);
        Assert.Equal(-32601, (int?)reply?["error"]?["code"]);
        Assert.Null(reply!["result"]);
    }

    [Fact]
    public void ToolsCall_WithoutName_IsInvalidParams()
    {
        using var env = new FeaturesTestEnv();

        var reply = McpServer.Handle(Request(6, "tools/call", new JsonObject { ["arguments"] = new JsonObject() }));

        Assert.Equal(-32602, (int?)reply?["error"]?["code"]);
    }

    [Fact]
    public void CallTool_UnknownTool_IsError()
    {
        using var env = new FeaturesTestEnv();

        var result = McpServer.CallTool("no_such_tool", new JsonObject());

        Assert.True(IsError(result));
        Assert.False(string.IsNullOrWhiteSpace(TextOf(result)));
    }

    [Fact]
    public void Speak_WithDaemonDown_IsErrorWithoutThrowing()
    {
        using var env = new FeaturesTestEnv();
        Assert.False(File.Exists(Paths.Socket));

        var reply = McpServer.Handle(ToolsCall(7, "speak", new JsonObject { ["text"] = "hello from a test" }));

        var result = Assert.IsType<JsonObject>(reply?["result"]);
        Assert.True(IsError(result));
        Assert.False(string.IsNullOrWhiteSpace(TextOf(result)));
    }

    [Fact]
    public void Speak_WithFakeDaemon_SendsActionAndText_AndSucceeds()
    {
        using var env = new FeaturesTestEnv();
        using var daemon = new FakeDaemon(Paths.Socket);
        const string text = "fake daemon line 7f3a";

        var result = McpServer.CallTool("speak", new JsonObject { ["text"] = text });

        Assert.False(IsError(result), TextOf(result));
        var sent = daemon.Received.ToArray();
        Assert.Contains(sent, r => r.ContainsKey("action") && r.ToJsonString().Contains(text));
    }

    [Fact]
    public void Missed_ListWithEmptyState_WorksWithoutDaemon()
    {
        using var env = new FeaturesTestEnv();

        var result = McpServer.CallTool("missed", new JsonObject { ["action"] = "list" });

        Assert.False(IsError(result), TextOf(result));
    }

    [Theory]
    [InlineData("doctor", null)]
    [InlineData("history", "list")]
    [InlineData("speaker", "status")]
    [InlineData("sound_yield", "status")]
    public void DelegatedTools_ReturnTextContent(string tool, string? action)
    {
        using var env = new FeaturesTestEnv();
        var arguments = new JsonObject();
        if (action is not null) arguments["action"] = action;

        var reply = McpServer.Handle(ToolsCall(8, tool, arguments));

        var result = Assert.IsType<JsonObject>(reply?["result"]);
        TextOf(result);
        Assert.IsAssignableFrom<JsonValue>(result["isError"]);
    }

    [Fact]
    public void Run_OverStdio_AnswersEachRequestLineWithMatchingId()
    {
        using var env = new FeaturesTestEnv();
        var input = string.Join("\n",
            Request(11, "initialize", new JsonObject { ["protocolVersion"] = "2024-11-05" }).ToJsonString(),
            new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }.ToJsonString(),
            Request(12, "tools/list").ToJsonString()) + "\n";
        var output = new StringWriter();
        var code = McpServer.Serve(new StringReader(input), output);

        Assert.Equal(0, code);
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(2, lines.Length);
        var first = Assert.IsType<JsonObject>(JsonNode.Parse(lines[0]));
        var second = Assert.IsType<JsonObject>(JsonNode.Parse(lines[1]));
        Assert.Equal(11, (int?)first["id"]);
        Assert.Equal("auto-speech", (string?)first["result"]?["serverInfo"]?["name"]);
        Assert.Equal(12, (int?)second["id"]);
        Assert.Equal(ExpectedTools.Length, second["result"]?["tools"]?.AsArray().Count);
    }

    /// <summary>A stand-in daemon: listens on the test socket, records each JSON line it
    /// receives and answers {"ok":true}, one request per connection like the real one.</summary>
    sealed class FakeDaemon : IDisposable
    {
        readonly Socket listener;
        readonly CancellationTokenSource stop = new();
        readonly Task loop;

        public ConcurrentQueue<JsonObject> Received { get; } = new();

        public FakeDaemon(string socketPath)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(socketPath)!);
            if (File.Exists(socketPath)) File.Delete(socketPath);
            listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            listener.Listen(8);
            loop = Task.Run(AcceptLoop);
        }

        async Task AcceptLoop()
        {
            while (!stop.IsCancellationRequested)
            {
                Socket conn;
                try
                {
                    conn = await listener.AcceptAsync(stop.Token);
                }
                catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }

                using (conn)
                {
                    try
                    {
                        var buf = new byte[65536];
                        var sb = new StringBuilder();
                        while (!sb.ToString().Contains('\n'))
                        {
                            var n = await conn.ReceiveAsync(buf, SocketFlags.None, stop.Token);
                            if (n <= 0) break;
                            sb.Append(Encoding.UTF8.GetString(buf, 0, n));
                        }

                        var line = sb.ToString().Split('\n')[0];
                        if (JsonNode.Parse(line) is JsonObject obj) Received.Enqueue(obj);
                        await conn.SendAsync(Encoding.UTF8.GetBytes("{\"ok\":true}\n"), SocketFlags.None, stop.Token);
                    }
                    catch (Exception e) when (e is OperationCanceledException or SocketException or System.Text.Json.JsonException)
                    {
                    }
                }
            }
        }

        public void Dispose()
        {
            stop.Cancel();
            listener.Dispose();
            try
            {
                loop.Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
            }

            stop.Dispose();
        }
    }
}

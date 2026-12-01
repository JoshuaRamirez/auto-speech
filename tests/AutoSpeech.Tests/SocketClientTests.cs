using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

[Collection("env")]
public sealed class SocketClientTests : IDisposable
{
    readonly CliTestEnv _env = new();

    public void Dispose() => _env.Dispose();

    // ---- request builders: exact JSON, null keys left out ----

    [Fact]
    public void SpeakRequest_AllNullOptionals_OmitsThem()
    {
        var req = SocketClient.SpeakRequest("hello", 2, null, null, null, null);

        Assert.Equal("""{"action":"speak","text":"hello","priority":2}""", req.ToJsonString());
    }

    [Fact]
    public void SpeakRequest_AllFields_WritesEveryKey()
    {
        var req = SocketClient.SpeakRequest("hi", 3, "s1", "l1", "abc", "autoplay");

        Assert.Equal(
            """{"action":"speak","text":"hi","priority":3,"session_id":"s1","line_id":"l1","source_hash":"abc","source":"autoplay"}""",
            req.ToJsonString());
    }

    [Fact]
    public void PlayCacheRequest_NoSession_OmitsSessionId()
    {
        var req = SocketClient.PlayCacheRequest("deadbeef", 2, null);

        Assert.Equal("""{"action":"play_cache","source_hash":"deadbeef","priority":2}""", req.ToJsonString());
    }

    [Fact]
    public void PlayCacheRequest_WithSession_WritesSessionId()
    {
        var req = SocketClient.PlayCacheRequest("deadbeef", 1, "s9");

        Assert.Equal("""{"action":"play_cache","source_hash":"deadbeef","priority":1,"session_id":"s9"}""", req.ToJsonString());
    }

    [Fact]
    public void PlayHistoryRequest_WritesLineId()
    {
        Assert.Equal("""{"action":"play_history","line_id":"L-7"}""", SocketClient.PlayHistoryRequest("L-7").ToJsonString());
    }

    [Fact]
    public void ReplayRequest_WritesOrdinal()
    {
        Assert.Equal("""{"action":"replay","ordinal":3}""", SocketClient.ReplayRequest(3).ToJsonString());
    }

    [Fact]
    public void InterruptRequest_NoSession_OmitsSessionId()
    {
        Assert.Equal("""{"action":"interrupt","source":"cli"}""", SocketClient.InterruptRequest(null, "cli").ToJsonString());
    }

    [Fact]
    public void InterruptRequest_WithSession_WritesSessionId()
    {
        Assert.Equal(
            """{"action":"interrupt","session_id":"s1","source":"cli"}""",
            SocketClient.InterruptRequest("s1", "cli").ToJsonString());
    }

    [Theory]
    [InlineData("ping")]
    [InlineData("resume")]
    [InlineData("pause")]
    [InlineData("restart")]
    [InlineData("queue")]
    [InlineData("shutdown")]
    [InlineData("missed_play")]
    [InlineData("missed_clear")]
    public void SimpleRequest_IsOnlyTheAction(string action)
    {
        Assert.Equal($$"""{"action":"{{action}}"}""", SocketClient.SimpleRequest(action).ToJsonString());
    }

    [Fact]
    public void StatusRequest_NoLineId_IsOnlyTheAction()
    {
        Assert.Equal("""{"action":"status"}""", SocketClient.StatusRequest(null).ToJsonString());
    }

    [Fact]
    public void StatusRequest_WithLineId_WritesLineId()
    {
        Assert.Equal("""{"action":"status","line_id":"x1"}""", SocketClient.StatusRequest("x1").ToJsonString());
    }

    [Fact]
    public void MissedAddRequest_OnlyText_OmitsTheRest()
    {
        var req = SocketClient.MissedAddRequest("missed me", null, null, null, null, null, null);

        Assert.Equal("""{"action":"missed_add","text":"missed me"}""", req.ToJsonString());
    }

    [Fact]
    public void MissedAddRequest_AllFields_WritesEveryKey()
    {
        var req = SocketClient.MissedAddRequest("t", "desk", 1.5, "id1", "line1", "f.txt", "s1");

        Assert.Equal(
            """{"action":"missed_add","text":"t","source":"desk","at":1.5,"id":"id1","line_id":"line1","origin_file":"f.txt","session_id":"s1"}""",
            req.ToJsonString());
    }

    // ---- seek targets ----

    [Theory]
    [InlineData("+5", "relative", 5.0)]
    [InlineData("-3", "relative", -3.0)]
    [InlineData("12.5", "absolute", 12.5)]
    [InlineData("0", "absolute", 0.0)]
    [InlineData(" +2 ", "relative", 2.0)]
    [InlineData("-0", "relative", 0.0)]
    public void TryParseSeek_ValidTarget_BuildsSeekRequest(string target, string mode, double seconds)
    {
        var ok = SocketClient.TryParseSeek(target, out var req, out var error);

        Assert.True(ok, error);
        Assert.NotNull(req);
        Assert.Equal("seek", req!["action"]!.GetValue<string>());
        Assert.Equal(mode, req["mode"]!.GetValue<string>());
        Assert.Equal(seconds, req["seconds"]!.GetValue<double>());
    }

    [Fact]
    public void TryParseSeek_End_BuildsEndMode()
    {
        var ok = SocketClient.TryParseSeek("end", out var req, out _);

        Assert.True(ok);
        Assert.Equal("end", req!["mode"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("+")]
    [InlineData("+inf")]
    [InlineData("+Infinity")]
    [InlineData("-Infinity")]
    [InlineData("nan")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void TryParseSeek_BadTarget_IsRefused(string? target)
    {
        var ok = SocketClient.TryParseSeek(target, out var req, out var error);

        Assert.False(ok);
        Assert.Null(req);
        Assert.False(string.IsNullOrEmpty(error));
    }

    // ---- IsOk ----

    [Theory]
    [InlineData("""{"status":"ok"}""", true)]
    [InlineData("""{"status":"queued"}""", true)]
    [InlineData("""{"status":"error","message":"no"}""", false)]
    [InlineData("""{}""", false)]
    public void IsOk_ReadsStatus(string json, bool expected)
    {
        Assert.Equal(expected, SocketClient.IsOk(JsonNode.Parse(json)!.AsObject()));
    }

    [Fact]
    public void IsOk_Null_IsFalse()
    {
        Assert.False(SocketClient.IsOk(null));
    }

    // ---- Call ----

    [Fact]
    public void Call_TransportSet_UsesTransportNotSocket()
    {
        _env.ReplyWith("""{"status":"ok","from":"fake"}""");

        var reply = SocketClient.Call(SocketClient.SimpleRequest("ping"), ensureDaemon: true);

        Assert.Equal("fake", reply!["from"]!.GetValue<string>());
        Assert.Single(_env.Requests);
        Assert.Equal("ping", _env.Requests[0]["action"]!.GetValue<string>());
    }

    [Fact]
    public void Call_MissingSocket_NoEnsure_ReturnsNullFast()
    {
        SocketClient.Transport = null;
        CliTestEnv.SetVar("AUTO_SPEECH_SOCKET", $"/tmp/as-test-{Guid.NewGuid().ToString("N")[..8]}.sock");
        var sw = Stopwatch.StartNew();

        var reply = SocketClient.Call(SocketClient.SimpleRequest("ping"), ensureDaemon: false, timeoutMs: 1000);

        sw.Stop();
        Assert.Null(reply);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Call_RealUnixSocket_RoundTripsOneLine()
    {
        var path = $"/tmp/as-test-{Guid.NewGuid().ToString("N")[..8]}.sock";
        try
        {
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(1);
            var server = Task.Run(() =>
            {
                using var conn = listener.Accept();
                var buf = new byte[4096];
                var sb = new StringBuilder();
                while (!sb.ToString().Contains('\n'))
                {
                    var n = conn.Receive(buf);
                    if (n <= 0) break;
                    sb.Append(Encoding.UTF8.GetString(buf, 0, n));
                }
                var request = JsonNode.Parse(sb.ToString().Split('\n')[0]);
                var reply = new JsonObject { ["status"] = "ok", ["echo"] = request };
                conn.Send(Encoding.UTF8.GetBytes(reply.ToJsonString() + "\n"));
            });
            SocketClient.Transport = null;
            CliTestEnv.SetVar("AUTO_SPEECH_SOCKET", path);

            var result = SocketClient.Call(SocketClient.ReplayRequest(4), ensureDaemon: false, timeoutMs: 3000);
            await server.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.NotNull(result);
            Assert.Equal("ok", result!["status"]!.GetValue<string>());
            Assert.Equal("replay", result["echo"]!["action"]!.GetValue<string>());
            Assert.Equal(4, result["echo"]!["ordinal"]!.GetValue<int>());
        }
        finally
        {
            File.Delete(path);
        }
    }
}

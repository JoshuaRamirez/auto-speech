using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

/// <summary>Runs the built auto-speech binary as a daemon in its own private runtime folder
/// (AUTO_SPEECH_TMP_ROOT and AUTO_SPEECH_HOME point at a fresh folder under /tmp, so the socket is
/// &lt;root&gt;/auto-speech-daemon.sock and the state is &lt;root&gt;/state) and talks to it over its socket.
/// Only the process started here is ever stopped.</summary>
public sealed class DaemonHarness : IDisposable
{
    readonly Process process;
    readonly StringBuilder output = new();

    public string Root { get; }
    public string Home => Path.Combine(Root, "home");
    public string Socket => Path.Combine(Root, "auto-speech-daemon.sock");
    public string StateDir => Path.Combine(Root, "state");
    public string LinesFile => Path.Combine(StateDir, "lines.json");
    public string MissedFile => Path.Combine(StateDir, "missed.json");
    public string HistoryDir => Path.Combine(StateDir, "history");
    public string ConfigDir => Path.Combine(Home, ".config", "auto-speech");
    public string LogFile => Path.Combine(Root, "auto-speech-narrator-daemon.log");
    public int Pid => process.Id;

    public DaemonHarness()
    {
        // A short path: Unix socket paths are limited to 104 bytes on macOS.
        Root = Path.Combine("/tmp", "asd-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Home);

        var start = new ProcessStartInfo(BinaryPath(), "daemon")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var v in new[] { "AUTO_SPEECH_STATE_DIR", "AUTO_SPEECH_CONFIG_DIR", "AUTO_SPEECH_SOCKET", "CLAUDE_CODE_SESSION_ID", "CLAUDE_SESSION_ID" })
            start.Environment.Remove(v);
        start.Environment["AUTO_SPEECH_TMP_ROOT"] = Root;
        start.Environment["AUTO_SPEECH_HOME"] = Home;

        process = Process.Start(start) ?? throw new InvalidOperationException("could not start the daemon");
        process.OutputDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited) throw new InvalidOperationException($"daemon exited with {process.ExitCode}: {Output}");
            if (TrySend(new JsonObject { ["action"] = "ping" }) is not null) return;
            Thread.Sleep(100);
        }
        throw new TimeoutException($"daemon did not answer ping within 15 s: {Output}");
    }

    public string Output { get { lock (output) return output.ToString(); } }

    /// <summary>The built binary: src/AutoSpeech/bin/&lt;the tests' own configuration&gt;/net10.0/osx-arm64/auto-speech
    /// under the repository (Debug locally, Release on CI).</summary>
    static string BinaryPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AutoSpeech.slnx"))) dir = dir.Parent;
        if (dir is null) throw new FileNotFoundException("AutoSpeech.slnx not found above " + AppContext.BaseDirectory);
        var config = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}") ? "Release" : "Debug";
        var bin = Path.Combine(dir.FullName, "src", "AutoSpeech", "bin", config, "net10.0", "osx-arm64", "auto-speech");
        if (!File.Exists(bin)) throw new FileNotFoundException("build the daemon first", bin);
        return bin;
    }

    JsonObject? TrySend(JsonObject request)
    {
        try
        {
            return Send(request);
        }
        catch (Exception e) when (e is SocketException or IOException)
        {
            return null;
        }
    }

    /// <summary>One JSON line in, one JSON line back.</summary>
    public JsonObject Send(JsonObject request)
    {
        using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        sock.ReceiveTimeout = 15000;
        sock.SendTimeout = 5000;
        sock.Connect(new UnixDomainSocketEndPoint(Socket));
        sock.Send(Encoding.UTF8.GetBytes(request.ToJsonString() + "\n"));
        var buf = new byte[65536];
        var sb = new StringBuilder();
        while (!sb.ToString().Contains('\n'))
        {
            var n = sock.Receive(buf);
            if (n <= 0) break;
            sb.Append(Encoding.UTF8.GetString(buf, 0, n));
        }
        return JsonNode.Parse(sb.ToString().Split('\n')[0]) as JsonObject
            ?? throw new InvalidOperationException("reply was not a JSON object: " + sb);
    }

    public JsonObject Send(string action) => Send(new JsonObject { ["action"] = action });

    public JsonObject Speak(string text, int priority = 2, string? session = null, string? lineId = null, bool hold = false)
    {
        var req = new JsonObject { ["action"] = "speak", ["text"] = text, ["priority"] = priority, ["hold"] = hold };
        if (session is not null) req["session_id"] = session;
        if (lineId is not null) req["line_id"] = lineId;
        return Send(req);
    }

    public JsonObject Status() => Send("status");

    /// <summary>The line playing now, or null.</summary>
    public JsonObject? Playing() => Status()["playing"] as JsonObject;

    static JsonObject? ReadJson(string path)
    {
        for (var i = 0; i < 20; i++)
        {
            try
            {
                if (!File.Exists(path)) return null;
                return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            }
            catch (Exception e) when (e is IOException or System.Text.Json.JsonException)
            {
                Thread.Sleep(25);
            }
        }
        return null;
    }

    /// <summary>The lines.json record for a line id, or null.</summary>
    public JsonObject? Ledger(string lineId) =>
        (ReadJson(LinesFile)?["lines"] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(l => (string?)l["line_id"] == lineId);

    public string? LedgerState(string lineId) => (string?)Ledger(lineId)?["state"];

    /// <summary>The missed.json entry for a line id, or null.</summary>
    public JsonObject? MissedEntry(string lineId) =>
        (ReadJson(MissedFile)?["lines"] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(l => (string?)l["line_id"] == lineId);

    /// <summary>The history sidecar path for a line id, or null.</summary>
    public string? SidecarFor(string lineId)
    {
        if (!Directory.Exists(HistoryDir)) return null;
        foreach (var f in Directory.GetFiles(HistoryDir, "*.json"))
        {
            var o = ReadJson(f);
            if (o is not null && (string?)o["line_id"] == lineId) return f;
        }
        return null;
    }

    /// <summary>Poll until the condition holds; fails the test with the daemon log when it does not.</summary>
    public void WaitFor(Func<bool> condition, double seconds, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            Thread.Sleep(50);
        }
        if (condition()) return;
        var log = File.Exists(LogFile) ? File.ReadAllText(LogFile) : "(no daemon log)";
        Assert.Fail($"timed out after {seconds} s waiting for {what}\n--- daemon log ---\n{log}");
    }

    /// <summary>Wait until the given line is the one playing, and return the playing object.</summary>
    public JsonObject WaitPlaying(string lineId, double seconds = 30, long minPositionMs = 0)
    {
        JsonObject? playing = null;
        WaitFor(() =>
        {
            playing = Playing();
            return playing is not null && (string?)playing["line_id"] == lineId && (long)playing["position_ms"]! >= minPositionMs;
        }, seconds, $"{lineId} playing past {minPositionMs} ms");
        return playing!;
    }

    public void Dispose()
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
                process.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException)
        {
        }
        process.Dispose();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

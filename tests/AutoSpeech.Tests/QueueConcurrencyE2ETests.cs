using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

/// <summary>Every request name, field name and state word the end-to-end tests rely on, in one place,
/// so a rename in the daemon's wire contract is one edit here.</summary>
internal static class Wire
{
    // Requests.
    public const string Action = "action";
    public const string Ping = "ping";
    public const string Speak = "speak";
    public const string Interrupt = "interrupt";
    public const string Queue = "queue";
    public const string Status = "status";

    // Request fields.
    public const string Text = "text";
    public const string Priority = "priority";
    public const string SessionId = "session_id";
    public const string LineId = "line_id";
    public const string Source = "source";

    // Reply fields.
    public const string ReplyStatus = "status";
    public const string Items = "items";
    public const string Playing = "playing";
    public const string Line = "line";
    public const string State = "state";
    public const string HeardMs = "heard_ms";
    public const string DurationMs = "duration_ms";
    public const string CutShortField = "cut_short";

    // States.
    public const string Queued = "queued";
    public const string PlayingState = "playing";
    public const string Done = "done";
    public const string CutShort = "cut_short";
    public const string Unknown = "unknown";

    // Ledger (lines.json) fields beyond the above.
    public const string LedgerLines = "lines";
    public const string PlayingAt = "playing_at";
    public const string DoneAt = "done_at";
    public const string Retries = "retries";

    // Missed list (missed.json).
    public const string MissedLines = "lines";
    public const string MissedLineId = "line_id";

    // Priorities.
    public const int UserInterrupt = 1;
    public const int DirectSpeak = 2;
    public const int TurnAutoplay = 3;
    public const int ToolNarration = 4;

    // Environment.
    public const string TmpRootEnv = "AUTO_SPEECH_TMP_ROOT";
    public const string HomeEnv = "AUTO_SPEECH_HOME";
    public const string SinkEnv = "AUTO_SPEECH_SINK";
    public const string NullSink = "null";
    public const string LiveAudioEnv = "AUTO_SPEECH_LIVE_AUDIO";

    /// <summary>Variables that would move a child away from its private temp folders; never inherited.</summary>
    public static readonly string[] Scrubbed =
    [
        "AUTO_SPEECH_SOCKET", "AUTO_SPEECH_STATE_DIR", "AUTO_SPEECH_CONFIG_DIR", SinkEnv,
        "CLAUDE_CODE_SESSION_ID", "CLAUDE_SESSION_ID",
    ];

    // File layout under AUTO_SPEECH_TMP_ROOT, mirroring Paths (Paths reads this process's environment,
    // so the tests cannot ask it about a child's private folders).
    public const string SocketName = "auto-speech-daemon.sock";
    public const string StateDirName = "state";
    public const string LinesName = "lines.json";
    public const string MissedName = "missed.json";

    public static JsonObject SpeakRequest(string text, int priority, string sessionId, string lineId) => new()
    {
        [Action] = Speak,
        [Text] = text,
        [Priority] = priority,
        [SessionId] = sessionId,
        [LineId] = lineId,
    };

    public static JsonObject StatusRequest(string lineId) => new() { [Action] = Status, [LineId] = lineId };

    public static JsonObject InterruptRequest() => new() { [Action] = Interrupt, [Source] = "test" };

    /// <summary>A stop scoped to one session (what a session's own stop or prompt sends): it stops that
    /// session's playing line and purges that session's queued lines, and nothing else.</summary>
    public static JsonObject SessionInterruptRequest(string sessionId) =>
        new() { [Action] = Interrupt, [SessionId] = sessionId, [Source] = "test" };

    public static JsonObject QueueRequest() => new() { [Action] = Queue };

    public static JsonObject PingRequest() => new() { [Action] = Ping };

    /// <summary>The line inside a status reply: either the reply itself or its "line" object.</summary>
    public static JsonObject LineOf(JsonObject reply) => reply[Line] as JsonObject ?? reply;

    public static bool IsCutShort(JsonObject line) =>
        Files.Str(line, State) == CutShort || (Files.Bool(line, CutShortField) == true && Files.Str(line, State) != Done);

    public static bool IsSettled(JsonObject line) =>
        Files.Str(line, State) is Done or CutShort or "dropped";
}

/// <summary>Shared end-to-end plumbing: finding the built binary, spawning it in private temp folders,
/// talking to its socket, and polling.</summary>
internal static class E2E
{
    public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan LineTimeout = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>The auto-speech apphost next to the test assembly (copied there by the project
    /// reference); null when only the dll is present, in which case it runs under dotnet.</summary>
    public static ProcessStartInfo StartInfo(params string[] args)
    {
        var dir = Path.GetDirectoryName(typeof(Paths).Assembly.Location)!;
        var apphost = Path.Combine(dir, "auto-speech");
        ProcessStartInfo psi;
        if (File.Exists(apphost))
        {
            psi = new ProcessStartInfo(apphost);
        }
        else
        {
            psi = new ProcessStartInfo("dotnet");
            psi.ArgumentList.Add(typeof(Paths).Assembly.Location);
        }
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.UseShellExecute = false;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardInputEncoding = new UTF8Encoding(false);
        psi.StandardOutputEncoding = Encoding.UTF8;
        foreach (var name in Wire.Scrubbed) psi.Environment.Remove(name);
        return psi;
    }

    /// <summary>One request over a Unix socket, one JSON line back; null when nothing answers.</summary>
    public static JsonObject? Send(string socketPath, JsonObject request, int timeoutMs = 5000)
    {
        try
        {
            using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            sock.ReceiveTimeout = timeoutMs;
            sock.SendTimeout = timeoutMs;
            sock.Connect(new UnixDomainSocketEndPoint(socketPath));
            sock.Send(Encoding.UTF8.GetBytes(request.ToJsonString() + "\n"));
            var buf = new byte[65536];
            var bytes = new List<byte>();
            while (true)
            {
                var n = sock.Receive(buf);
                if (n <= 0) break;
                bytes.AddRange(buf.AsSpan(0, n).ToArray());
                if (Array.IndexOf(buf, (byte)'\n', 0, n) >= 0) break;
            }
            var text = Encoding.UTF8.GetString(bytes.ToArray()).Split('\n')[0];
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (Exception e) when (e is SocketException or IOException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Poll <paramref name="probe"/> until <paramref name="done"/> holds; on timeout fail with
    /// the last value seen.</summary>
    public static T WaitFor<T>(Func<T> probe, Func<T, bool> done, TimeSpan timeout, string what, Action? alive = null)
    {
        var sw = Stopwatch.StartNew();
        var last = probe();
        while (!done(last))
        {
            alive?.Invoke();
            if (sw.Elapsed > timeout)
                throw new TimeoutException($"Timed out after {timeout.TotalSeconds:0}s waiting for {what}; last seen: {Describe(last)}");
            Thread.Sleep(PollInterval);
            last = probe();
        }
        return last;
    }

    public static string Describe(object? value) => value switch
    {
        null => "null",
        JsonNode n => n.ToJsonString(),
        System.Collections.IEnumerable e and not string => "[" + string.Join(", ", e.Cast<object?>().Select(Describe)) + "]",
        _ => value.ToString() ?? "",
    };

    public static string NewLineId(string tag) => $"e2e-{tag}-{Guid.NewGuid():N}";

    public static string NewTempDir(string prefix) =>
        // Kept short: a Unix socket path on macOS must stay under 104 bytes.
        Directory.CreateTempSubdirectory(prefix).FullName;
}

/// <summary>A private `auto-speech daemon`: its own runtime and home folders, killed and deleted on Dispose.</summary>
internal sealed class E2EDaemonHarness : IDisposable
{
    readonly Process _process;
    readonly StringBuilder _stderr = new();
    readonly StringBuilder _stdout = new();

    public string TmpRoot { get; }
    public string HomeDir { get; }
    public string SocketPath => Path.Combine(TmpRoot, Wire.SocketName);
    public string LinesFile => Path.Combine(TmpRoot, Wire.StateDirName, Wire.LinesName);
    public string MissedFile => Path.Combine(TmpRoot, Wire.StateDirName, Wire.MissedName);

    /// <param name="nullSink">Play to the null sink (the default; no test makes a sound).</param>
    /// <param name="sameFoldersAs">Run on another harness's runtime and home folders (its state dir), as the next
    /// daemon after a restart does; that harness keeps owning and deleting them.</param>
    public E2EDaemonHarness(bool nullSink = true, E2EDaemonHarness? sameFoldersAs = null)
    {
        OwnsFolders = sameFoldersAs is null;
        TmpRoot = sameFoldersAs?.TmpRoot ?? E2E.NewTempDir("ase2e-");
        HomeDir = sameFoldersAs?.HomeDir ?? E2E.NewTempDir("aseh-");
        var psi = E2E.StartInfo("daemon");
        ApplyEnvironment(psi, nullSink);
        _process = new Process { StartInfo = psi };
        _process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (_stdout) _stdout.AppendLine(e.Data); };
        _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (_stderr) _stderr.AppendLine(e.Data); };
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        try
        {
            E2E.WaitFor(() => Send(Wire.PingRequest(), 1000), r => r is not null, E2E.StartTimeout, "the daemon to answer ping", EnsureAlive);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The environment every child of this harness (daemon or MCP server) runs with.</summary>
    public void ApplyEnvironment(ProcessStartInfo psi, bool nullSink = true)
    {
        psi.Environment[Wire.TmpRootEnv] = TmpRoot;
        psi.Environment[Wire.HomeEnv] = HomeDir;
        if (nullSink) psi.Environment[Wire.SinkEnv] = Wire.NullSink;
        // Another app's sound on this Mac (a browser tab, music) would hold every test line: sound-yield off here.
        var config = Path.Combine(HomeDir, ".config", "auto-speech");
        Directory.CreateDirectory(config);
        File.WriteAllText(Path.Combine(config, "sound-yield.toml"), "[sound_yield]\nenabled = false\n");
    }

    public string Stderr { get { lock (_stderr) return _stderr.ToString(); } }


    public bool OwnsFolders { get; init; }

    /// <summary>Fails the test at once (with the daemon's own words) when the daemon has exited.</summary>
    public void EnsureAlive()
    {
        if (!_process.HasExited) return;
        _process.WaitForExit();
        throw new InvalidOperationException(
            $"auto-speech daemon exited with code {_process.ExitCode}. stderr: {Stderr.Trim()} stdout: {_stdout.ToString().Trim()}");
    }

    public JsonObject? Send(JsonObject request, int timeoutMs = 5000) => E2E.Send(SocketPath, request, timeoutMs);

    public JsonObject Must(JsonObject request)
    {
        EnsureAlive();
        var reply = Send(request);
        Assert.True(reply is not null, $"No reply from the daemon to {request.ToJsonString()}. stderr: {Stderr}");
        return reply!;
    }

    /// <summary>Speak a line and assert it was queued under its own id.</summary>
    public void SpeakQueued(string text, int priority, string sessionId, string lineId)
    {
        var reply = Must(Wire.SpeakRequest(text, priority, sessionId, lineId));
        Assert.Equal(Wire.Queued, Files.Str(reply, Wire.ReplyStatus));
        Assert.Equal(lineId, Files.Str(reply, Wire.LineId));
    }

    public JsonObject Status(string lineId) => Wire.LineOf(Must(Wire.StatusRequest(lineId)));

    public JsonObject WaitStatus(string lineId, Func<JsonObject, bool> done, string what, TimeSpan? timeout = null) =>
        E2E.WaitFor(() => Status(lineId), done, timeout ?? E2E.LineTimeout, $"{lineId} {what}", EnsureAlive);

    public JsonObject WaitSettled(string lineId) => WaitStatus(lineId, Wire.IsSettled, "to settle (done or cut short)");

    public JsonObject Queue() => Must(Wire.QueueRequest());

    /// <summary>Line ids in the queue reply, playing one included.</summary>
    public List<string> QueuedIds(JsonObject queue)
    {
        var ids = (queue[Wire.Items] as JsonArray ?? []).OfType<JsonObject>().Select(i => Files.Str(i, Wire.LineId) ?? "").ToList();
        if (queue[Wire.Playing] is JsonObject p) ids.Add(Files.Str(p, Wire.LineId) ?? "");
        return ids;
    }

    public List<JsonObject> LedgerLines() =>
        (Files.ReadJson(LinesFile)?[Wire.LedgerLines] as JsonArray ?? []).OfType<JsonObject>().ToList();

    public JsonObject? LedgerLine(string lineId) => LedgerLines().FirstOrDefault(l => Files.Str(l, Wire.LineId) == lineId);

    public List<JsonObject> MissedLines() =>
        (Files.ReadJson(MissedFile)?[Wire.MissedLines] as JsonArray ?? []).OfType<JsonObject>().ToList();

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            _process.WaitForExit(5000);
        }
        catch (InvalidOperationException)
        {
            // Never started or already gone.
        }
        _process.Dispose();
        if (!OwnsFolders) return;
        foreach (var dir in new[] { TmpRoot, HomeDir })
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // A child still closing a file; the OS temp folder is swept anyway.
            }
        }
    }


    /// <summary>Send a signal ("TERM", "KILL", …) to this harness's own daemon, never any other process.</summary>
    public void Signal(string signal)
    {
        if (_process.HasExited) return;
        using var kill = Process.Start(new ProcessStartInfo("/bin/kill", ["-s", signal, _process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]) { UseShellExecute = false })!;
        kill.WaitForExit();
    }


    /// <summary>Whether the daemon exited within the timeout.</summary>
    public bool WaitExit(System.TimeSpan timeout) => _process.WaitForExit(timeout);


    /// <summary>The daemon log in its private runtime folder.</summary>
    public string LogText()
    {
        var log = Path.Combine(TmpRoot, "auto-speech-narrator-daemon.log");
        return File.Exists(log) ? File.ReadAllText(log) : "";
    }
}

/// <summary>The daemon's queue under several callers and sessions, against a real-time null sink.
/// Expected to fail while Daemon.Run is still the "not built yet" stub.</summary>
[Trait("Category", "E2E")]
public sealed class QueueConcurrencyE2ETests
{
    /// <summary>How much shorter than the line's length "heard" may be for an uninterrupted line.</summary>
    internal const long NoCutoffToleranceMs = 50;

    /// <summary>Time between two lines' playback that still counts as "one after the other".</summary>
    const double OverlapToleranceSeconds = 0.05;

    const string ShortText = "This is a short end to end test line.";
    const string MediumText = "This end to end test line runs for a few seconds so it can be heard from start to finish.";
    const string LongText =
        "This is a long end to end test line. It keeps going for a good while, sentence after sentence, " +
        "so that the test has time to interrupt it in the middle. It talks about nothing in particular, " +
        "the weather, the queue, the speaker, and the order in which lines are played, until it is stopped.";

    [Fact]
    public async Task ConcurrentDirectSpeakersAllFinishInArrivalOrderWithoutPreemption()
    {
        using var d = new E2EDaemonHarness();
        const int callers = 4;
        const int linesPerCaller = 3;
        var sent = new List<string>[callers];

        var tasks = Enumerable.Range(0, callers).Select(c => Task.Run(() =>
        {
            sent[c] = [];
            for (var i = 0; i < linesPerCaller; i++)
            {
                var id = E2E.NewLineId($"c{c}l{i}");
                d.SpeakQueued($"Caller {c}, line {i}. {ShortText}", Wire.DirectSpeak, $"caller-{c}", id);
                sent[c].Add(id);
            }
        })).ToArray();
        await Task.WhenAll(tasks).WaitAsync(E2E.StartTimeout);

        var all = sent.SelectMany(s => s).ToList();
        Assert.Equal(callers * linesPerCaller, all.Count);

        foreach (var id in all)
        {
            var st = d.WaitSettled(id);
            Assert.Equal(Wire.Done, Files.Str(st, Wire.State));
            Assert.False(Wire.IsCutShort(st), $"{id} was cut short: {st.ToJsonString()}");
        }

        var ledger = all.ToDictionary(id => id, id => d.LedgerLine(id) ?? throw new Xunit.Sdk.XunitException($"{id} missing from the ledger"));
        foreach (var (id, rec) in ledger)
        {
            Assert.Equal(Wire.Done, Files.Str(rec, Wire.State));
            Assert.NotEqual(true, Files.Bool(rec, Wire.CutShortField));
            Assert.True((Files.Num(rec, Wire.Retries) ?? 0) == 0, $"{id} was put back in the queue (pre-empted): {rec.ToJsonString()}");
        }

        // Arrival order per caller.
        foreach (var ids in sent)
        {
            var starts = ids.Select(id => Files.Num(ledger[id], Wire.PlayingAt) ?? double.NaN).ToList();
            for (var i = 1; i < starts.Count; i++)
                Assert.True(starts[i - 1] <= starts[i], $"Caller's lines played out of arrival order: {E2E.Describe(ids)} started at {E2E.Describe(starts)}");
        }

        // No line started while another was still playing: a P2 never pre-empts the playing line.
        var byStart = ledger.Values.OrderBy(r => Files.Num(r, Wire.PlayingAt)).ToList();
        for (var i = 1; i < byStart.Count; i++)
        {
            var prevDone = Files.Num(byStart[i - 1], Wire.DoneAt) ?? double.NaN;
            var nextStart = Files.Num(byStart[i], Wire.PlayingAt) ?? double.NaN;
            Assert.True(nextStart >= prevDone - OverlapToleranceSeconds,
                $"{Files.Str(byStart[i], Wire.LineId)} started at {nextStart} before {Files.Str(byStart[i - 1], Wire.LineId)} finished at {prevDone}");
        }
    }

    [Fact]
    public void SessionInterruptNeverTouchesAnotherSession()
    {
        using var d = new E2EDaemonHarness();
        var b1 = E2E.NewLineId("b1");
        var a1 = E2E.NewLineId("a1");
        var a2 = E2E.NewLineId("a2");
        var b2 = E2E.NewLineId("b2");
        var b3 = E2E.NewLineId("b3");
        var a3 = E2E.NewLineId("a3");

        d.SpeakQueued($"Session B, first. {MediumText}", Wire.TurnAutoplay, "B", b1);
        d.WaitStatus(b1, s => Files.Str(s, Wire.State) == Wire.PlayingState, "to start playing", E2E.StartTimeout);

        d.SpeakQueued($"Session A, autoplay. {ShortText}", Wire.TurnAutoplay, "A", a1);
        d.SpeakQueued($"Session A, narration. {ShortText}", Wire.ToolNarration, "A", a2);
        d.SpeakQueued($"Session B, autoplay. {ShortText}", Wire.TurnAutoplay, "B", b2);
        d.SpeakQueued($"Session B, narration. {ShortText}", Wire.ToolNarration, "B", b3);
        d.SpeakQueued($"Session A, direct. {ShortText}", Wire.DirectSpeak, "A", a3);

        Assert.Equal(Wire.PlayingState, Files.Str(d.Status(b1), Wire.State));
        d.Must(Wire.SessionInterruptRequest("A"));

        var queue = d.Queue();
        var ids = d.QueuedIds(queue);
        Assert.DoesNotContain(a1, ids);
        Assert.DoesNotContain(a2, ids);
        Assert.DoesNotContain(a3, ids);
        Assert.Contains(b1, ids);
        Assert.Equal(b1, Files.Str(queue[Wire.Playing], Wire.LineId));

        foreach (var id in new[] { b1, b2, b3 })
        {
            var st = d.WaitSettled(id);
            Assert.Equal(Wire.Done, Files.Str(st, Wire.State));
            Assert.False(Wire.IsCutShort(st), $"{id} was cut short by another session's prompt: {st.ToJsonString()}");
            var rec = d.LedgerLine(id);
            Assert.NotNull(rec);
            Assert.Equal(Wire.Done, Files.Str(rec, Wire.State));
            Assert.True((Files.Num(rec, Wire.Retries) ?? 0) == 0, $"{id} was interrupted and requeued: {rec!.ToJsonString()}");
        }

        foreach (var id in new[] { a1, a2, a3 })
        {
            var st = d.Status(id);
            Assert.NotEqual(Wire.Done, Files.Str(st, Wire.State));
            Assert.NotEqual(Wire.PlayingState, Files.Str(st, Wire.State));
            Assert.NotEqual(Wire.Queued, Files.Str(st, Wire.State));
            Assert.True(Files.Num(d.LedgerLine(id), Wire.PlayingAt) is null, $"{id} was purged but had played: {E2E.Describe(d.LedgerLine(id))}");
        }
    }

    [Fact]
    public void InterruptMidLineRecordsCutShortHeardAndMissed()
    {
        using var d = new E2EDaemonHarness();
        var id = E2E.NewLineId("cut");
        d.SpeakQueued(LongText, Wire.DirectSpeak, "S", id);

        d.WaitStatus(id, s => Files.Str(s, Wire.State) == Wire.PlayingState, "to start playing", E2E.StartTimeout);
        // Let some of it be heard: wait until the daemon reports progress (or a second of play has passed).
        var playing = Stopwatch.StartNew();
        d.WaitStatus(id, s => (Files.Num(s, Wire.HeardMs) ?? 0) >= 500 || playing.Elapsed >= TimeSpan.FromSeconds(1),
            "to be partly heard", E2E.StartTimeout);
        d.Must(Wire.InterruptRequest());

        var st = d.WaitSettled(id);
        Assert.True(Wire.IsCutShort(st), $"Interrupted line not recorded as cut short: {st.ToJsonString()}");
        var heard = Files.Num(st, Wire.HeardMs) ?? -1;
        var duration = Files.Num(st, Wire.DurationMs) ?? -1;
        Assert.True(duration > 0, $"status has no duration_ms: {st.ToJsonString()}");
        Assert.True(heard > 0 && heard < duration, $"Expected 0 < heard_ms < duration_ms, got {heard} / {duration}");

        // Give a requeue (if any) the chance to play it out; it must not end up heard in full.
        E2E.WaitFor(() => d.Queue(), q => d.QueuedIds(q).Count == 0, E2E.LineTimeout, "the queue to empty", d.EnsureAlive);
        st = d.Status(id);
        Assert.NotEqual(Wire.Done, Files.Str(st, Wire.State));

        var rec = d.LedgerLine(id);
        Assert.NotNull(rec);
        Assert.NotEqual(Wire.Done, Files.Str(rec, Wire.State));
        Assert.Equal(true, Files.Bool(rec, Wire.CutShortField));
        var ledgerHeard = Files.Num(rec, Wire.HeardMs) ?? -1;
        Assert.True(ledgerHeard > 0 && ledgerHeard < duration, $"Ledger heard_ms {ledgerHeard} not in (0, {duration})");

        var missed = d.MissedLines();
        Assert.True(missed.Any(m => Files.Str(m, Wire.MissedLineId) == id), $"{id} not on the missed list: {E2E.Describe(missed)}");
    }

    [Fact]
    public void UninterruptedLineIsHeardToTheEnd() => NoEarlyCutoff.Check(new E2EDaemonHarness());
}

/// <summary>The no-early-cutoff check, shared by the null-sink test and the live-audio test.</summary>
internal static class NoEarlyCutoff
{
    const string Text = "This line is played from start to finish, and every bit of it should be heard.";

    public static void Check(E2EDaemonHarness harness)
    {
        using var d = harness;
        var id = E2E.NewLineId("full");
        d.SpeakQueued(Text, Wire.DirectSpeak, "S", id);

        var st = d.WaitSettled(id);
        Assert.Equal(Wire.Done, Files.Str(st, Wire.State));
        Assert.False(Wire.IsCutShort(st), $"Uninterrupted line recorded as cut short: {st.ToJsonString()}");
        var heard = Files.Num(st, Wire.HeardMs) ?? -1;
        var duration = Files.Num(st, Wire.DurationMs) ?? -1;
        Assert.True(duration > 0, $"status has no duration_ms: {st.ToJsonString()}");
        Assert.True(heard >= duration - QueueConcurrencyE2ETests.NoCutoffToleranceMs,
            $"Line cut off early: heard {heard} ms of {duration} ms (tolerance {QueueConcurrencyE2ETests.NoCutoffToleranceMs} ms)");

        var rec = d.LedgerLine(id);
        Assert.NotNull(rec);
        Assert.Equal(Wire.Done, Files.Str(rec, Wire.State));
        Assert.True((Files.Num(rec, Wire.HeardMs) ?? -1) >= duration - QueueConcurrencyE2ETests.NoCutoffToleranceMs,
            $"Ledger heard_ms short of the line: {rec!.ToJsonString()}");
    }
}

/// <summary>The no-early-cutoff check on the real speaker with the real `say`. Runs only when
/// AUTO_SPEECH_LIVE_AUDIO=1. xunit 2.9.3 has no dynamic skip, so without it the test returns early
/// and passes; filter with Category!=Live to leave it out entirely.</summary>
[Trait("Category", "Live")]
public sealed class QueueLiveAudioTests
{
    [Fact]
    public void UninterruptedLineIsHeardToTheEndOnTheRealSpeaker()
    {
        if (Environment.GetEnvironmentVariable(Wire.LiveAudioEnv) != "1")
        {
            Console.WriteLine($"Skipped: set {Wire.LiveAudioEnv}=1 to play through the real speaker.");
            return;
        }
        NoEarlyCutoff.Check(new E2EDaemonHarness(nullSink: false));
    }
}

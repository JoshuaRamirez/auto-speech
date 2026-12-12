using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace AutoSpeech;

/// <summary>The always-on audio host. One actor loop owns every piece of state (the queue, the line
/// playing, pause, holds) and reads one channel; socket requests, finished clips, finished renders and
/// a 250 ms tick are all messages on it, so nothing races. Audio goes out through the one persistent
/// <see cref="AudioOut"/> stream.</summary>
public static partial class Daemon
{
    sealed record Msg(string Kind, JsonObject? Request = null, TaskCompletionSource<JsonObject>? Reply = null, Line? Line = null, long Heard = 0);

    static readonly Channel<Msg> Inbox = Channel.CreateUnbounded<Msg>(new UnboundedChannelOptions { SingleReader = true });
    static readonly List<Line> Queue = [];
    static Line? _current;
    static bool _paused;
    static long _seq;
    static DateTime _startedAt;
    static double _lastConfigCheck;
    static QueueConfig _config = QueueConfig.Load();
    static readonly Dictionary<string, short[]> Pcm = [];
    static string? _lastGroup;
    static double _lastFinishedAt;
    static string? _inflightShape;
    static long _inflightHeard;
    static Action? _requestStop;
    const double BreathSeconds = 0.35;

    public static void Log(string line) => Files.AppendLog(Paths.DaemonLog, line);

    /// <summary>Queue limits from ~/.config/auto-speech/queue.toml and sound-yield.toml.</summary>
    public sealed record QueueConfig(double StaleP2, double StaleP3, double StaleP4, int MaxDepth, double HoldMaxWait, double IdleCloseSeconds)
    {
        public static QueueConfig Load()
        {
            var q = Toml.Load(Paths.ConfigFile("queue.toml"));
            var sy = Toml.Load(Paths.ConfigFile("sound-yield.toml"));
            return new QueueConfig(
                q.GetNumber("queue", "stale_seconds_p2") ?? 0,
                q.GetNumber("queue", "stale_seconds_p3") ?? 1800,
                q.GetNumber("queue", "stale_seconds_p4") ?? 120,
                (int)(q.GetNumber("queue", "max_depth") ?? 200),
                sy.GetNumber("sound_yield", "max_wait_seconds") ?? 180,
                q.GetNumber("audio", "idle_close_seconds") ?? 300);
        }

        /// <summary>Seconds a line may wait before it is set aside as stale; 0 never. An alarm and a P1 never go stale.</summary>
        public double StaleFor(int priority) => priority switch { AlarmPriority or 1 => 0, 2 => StaleP2, 3 => StaleP3, _ => StaleP4 };
    }

    public static int Run(string[] args)
    {
        if (Client.DaemonUp())
        {
            Console.Error.WriteLine($"auto-speech daemon: already running on {Paths.Socket}");
            return 0;
        }
        _startedAt = DateTime.UtcNow;
        Directory.CreateDirectory(Paths.RuntimeDir);
        Directory.CreateDirectory(Paths.StateDir);
        File.WriteAllText(Paths.PidFile, Environment.ProcessId.ToString());
        Log($"daemon start pid={Environment.ProcessId} socket={Paths.Socket} state={Paths.StateDir}");
        VoiceCheck.Warm();
        SettleLeftovers();

        try { File.Delete(Paths.Socket); } catch (IOException) { }
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(Paths.Socket));
        listener.Listen(64);

        using var stop = new CancellationTokenSource();
        var stopped = 0;
        void RequestStop()
        {
            // ProcessExit also runs after Run returns, when stop is already disposed.
            if (Interlocked.Exchange(ref stopped, 1) == 0) stop.Cancel();
        }
        _requestStop = RequestStop;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RequestStop();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; RequestStop(); };
        // Held for the whole run: a registration nobody references is finalized at the next collection, and then
        // SIGTERM (launchctl bootout) kills the process outright, before the clean stop below (the 11 Dec cut).
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; RequestStop(); });

        _ = Task.Run(() => AcceptLoop(listener, stop.Token));
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(250, stop.Token).ContinueWith(_ => { });
                Inbox.Writer.TryWrite(new Msg("tick"));
            }
        });

        try
        {
            ActorLoop(stop.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
        }
        Log("daemon stopping");
        KeepForNextDaemon();
        try { File.Delete(Paths.Socket); File.Delete(Paths.PidFile); } catch (IOException) { }
        return 0;
    }

    /// <summary>What a previous daemon left: the lines in its in-flight file come back (RestoreInflight); any other
    /// line the ledger still shows queued or playing (no record of its words) is settled as dropped, a playing one as
    /// cut short; held lines become missed.</summary>
    static void SettleLeftovers()
    {
        var restored = RestoreInflight();
        foreach (var l in Ledger.Load().Where(l => Files.Str(l, "state") is "queued" or "playing"))
        {
            var id = Files.Str(l, "line_id")!;
            if (restored.Contains(id)) continue;
            Ledger.Dropped(id, "daemon restarted", 0, "", Files.Str(l, "state") == "playing");
        }
        Missed.SettleHeld("daemon restarted");
        SaveInflight(false);
    }

    static async Task AcceptLoop(Socket listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket conn;
            try { conn = await listener.AcceptAsync(ct); }
            catch (OperationCanceledException) { return; }
            catch (SocketException e) { Log($"accept failed: {e.Message}"); continue; }
            _ = Task.Run(() => Serve(conn, ct));
        }
    }

    static async Task Serve(Socket conn, CancellationToken ct)
    {
        using (conn)
        {
            JsonObject reply;
            try
            {
                var buf = new byte[65536];
                var sb = new StringBuilder();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(5000);
                while (!sb.ToString().Contains('\n'))
                {
                    var n = await conn.ReceiveAsync(buf, timeout.Token);
                    if (n <= 0) break;
                    sb.Append(Encoding.UTF8.GetString(buf, 0, n));
                }
                var text = sb.ToString().Split('\n')[0].Trim();
                var req = JsonNode.Parse(text) as JsonObject ?? throw new FormatException("request must be a JSON object");
                if (req["action"] is null && req["command"] is not null) req["action"] = req["command"]!.DeepClone();
                var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
                await Inbox.Writer.WriteAsync(new Msg("request", req, tcs), ct);
                reply = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or SocketException or TimeoutException or OperationCanceledException)
            {
                reply = Error("", e.Message);
            }
            try { await conn.SendAsync(Encoding.UTF8.GetBytes(reply.ToJsonString() + "\n"), SocketFlags.None); }
            catch (SocketException) { }
        }
    }

    static async Task ActorLoop(CancellationToken ct)
    {
        await foreach (var msg in Inbox.Reader.ReadAllAsync(ct))
        {
            try
            {
                switch (msg.Kind)
                {
                    case "request":
                        msg.Reply!.TrySetResult(Handle(msg.Request!));
                        break;
                    case "finished":
                        OnFinished(msg.Line!, msg.Heard);
                        break;
                    case "tick":
                        OnTick();
                        break;
                }
                Pump();
                SaveInflight(false);
            }
            catch (Exception e)
            {
                Log($"actor error on {msg.Kind}: {e}");
                msg.Reply?.TrySetResult(Error(Files.Str(msg.Request, "action") ?? "", e.Message));
            }
        }
    }

    static JsonObject Ok(string action, JsonObject? extra = null, string status = "ok")
    {
        var o = new JsonObject { ["status"] = status, ["action"] = action };
        if (extra is not null)
            foreach (var (k, v) in extra) o[k] = v?.DeepClone();
        return o;
    }

    static JsonObject Error(string action, string message) =>
        new() { ["status"] = "error", ["action"] = action, ["message"] = message };

    static JsonObject Handle(JsonObject req)
    {
        var action = Files.Str(req, "action") ?? "";
        switch (action)
        {
            case "ping":
                return Ok(action, new JsonObject { ["pid"] = Environment.ProcessId });
            case "speak":
                return Speak(req);
            case "play_history":
                return PlayHistory(req);
            case "missed_play":
                return MissedPlay();
            case "interrupt":
                return Interrupt(Files.Str(req, "session_id"), Files.Str(req, "source"));
            case "session_prompt":
                return SessionPrompt(Files.Str(req, "session_id"));
            case "replay":
                {
                    var ordinal = (int)(Files.Num(req, "ordinal") ?? 1);
                    var copy = new JsonObject { ["action"] = "play_history", ["line_id"] = ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture) };
                    var r = PlayHistory(copy);
                    r["action"] = "replay";
                    return r;
                }
            case "missed_clear":
                return Ok(action, new JsonObject { ["cleared"] = Missed.Clear() });
            case "stop":
                {
                    var n = Queue.Count;
                    StopCurrent("stopped", false);
                    foreach (var l in Queue) Ledger.Dropped(l.LineId, "stopped");
                    Queue.Clear();
                    _paused = false;
                    return Ok(action, new JsonObject { ["purged"] = n });
                }
            case "skip":
                StopCurrent("skipped", false);
                return Ok(action);
            case "pause":
                _paused = true;
                if (_current is not null) AudioOut.Pause();
                return Ok(action, new JsonObject { ["playing"] = _current?.LineId });
            case "resume":
                {
                    var wasStopped = _paused;
                    _paused = false;
                    if (_current is not null) AudioOut.Resume();
                    var setAside = Missed.Load().Count(l => Files.Str(l, "status") == Missed.MissedStatus);
                    return Ok(action, new JsonObject { ["playing"] = _current?.LineId, ["was_stopped"] = wasStopped, ["set_aside"] = setAside });
                }
            case "restart":
                if (_current is null) return Error(action, "nothing is playing");
                AudioOut.Restart();
                return Ok(action);
            case "seek":
                return Seek(SeekTarget(req));
            case "status":
                {
                    var lineId = Files.Str(req, "line_id");
                    var status = Status();
                    if (!string.IsNullOrEmpty(lineId))
                    {
                        var line = Ledger.Answer(lineId);
                        // While it plays, heard_ms is the live position, not the last settled value.
                        if (_current?.LineId == lineId) line["heard_ms"] = AudioOut.PositionMs;
                        status["line"] = line;
                    }
                    return status;
                }
            case "was_said":
                {
                    // the one owner of "was it said": the same answer the said verb gives, over the socket
                    var ids = (req["line_ids"] as JsonArray)?.Select(static n => n?.GetValue<string>() ?? "").ToList() ?? [];
                    if (Files.Str(req, "line_id") is { } one && ids.Count == 0) ids.Add(one);
                    if (ids.Count == 0) return Error(action, "give line_id or line_ids");
                    return Ok(action, WasItSaid.Answer(ids, Files.Str(req, "session_id"), Files.Bool(req, "past_deadline") == true,
                        Files.Bool(req, "check_autoplay") != false));
                }
            case "queue":
                {
                    var items = QueueJson();
                    return Ok(action, new JsonObject { ["items"] = items, ["lines"] = items.DeepClone(), ["playing"] = PlayingJson() });
                }
            case "missed_add":
                {
                    var text = Files.Str(req, "text") ?? "";
                    if (string.IsNullOrWhiteSpace(text)) return Error(action, "text must be a non-empty string");
                    var id = Missed.Add(text, Files.Str(req, "source"), Files.Num(req, "at"), Files.Str(req, "id"),
                        Files.Str(req, "line_id"), Files.Str(req, "origin_file"), Files.Str(req, "session_id"));
                    return Ok(action, new JsonObject { ["id"] = id });
                }
            case "play_cache":
                return Error(action, "the C# daemon keeps no source-hash cache; speak the text instead");
            case "shutdown":
                Log("shutdown requested over the socket");
                // The same clean stop as SIGTERM (lines kept for the next daemon), after this reply is sent.
                _ = Task.Run(async () => { await Task.Delay(200); _requestStop?.Invoke(); });
                return Ok(action, new JsonObject { ["pid"] = Environment.ProcessId });
            case "reload":
                _config = QueueConfig.Load();
                return Ok(action);
            case "collect":
                // Diagnostic: a full garbage collection with finalizers, what hours of running do to anything the
                // daemon holds only weakly. Tests use it to stand in for a long-running daemon.
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                return Ok(action, new JsonObject { ["heap_bytes"] = GC.GetTotalMemory(false) });
            default:
                return Error(action, $"unknown action: {action}");
        }
    }

    static JsonObject Speak(JsonObject req)
    {
        // A line is words to say, or a WAV file to play (the alarm's siren); with a WAV the text only labels it.
        var wav = Files.Str(req, "wav");
        if (wav is not null && (!Path.IsPathFullyQualified(wav) || !File.Exists(wav)))
            return Error("speak", $"wav must be the full path of a WAV file that exists, got '{wav}'");
        var text = Files.Str(req, "text") ?? "";
        if (string.IsNullOrWhiteSpace(text))
        {
            if (wav is null) return Error("speak", "text must be a non-empty string (or give wav)");
            text = "[sound " + Path.GetFileName(wav) + "]";
        }
        var priority = Math.Clamp((int)(Files.Num(req, "priority") ?? 2), AlarmPriority, 4);
        // Mute silences speech, never the alarm: the alarm exists to reach him.
        if (Paths.Muted && priority != AlarmPriority) return Ok("speak", new JsonObject { ["muted"] = true });
        var lineId = Files.Str(req, "line_id");
        if (string.IsNullOrWhiteSpace(lineId)) lineId = "daemon-" + Guid.NewGuid().ToString("N")[..16];
        var now = Files.Now();
        var existing = Ledger.Admit(lineId, text, now);
        if (existing is not null)
        {
            existing["id"] = lineId;
            return Ok("speak", new JsonObject { ["line"] = existing, ["line_id"] = lineId });
        }
        if (Queue.Count >= _config.MaxDepth)
        {
            Ledger.Dropped(lineId, "queue full");
            return Error("speak", $"queue full ({_config.MaxDepth} lines)");
        }
        var sessionId = Files.Str(req, "session_id");
        var line = new Line
        {
            LineId = lineId,
            Text = text,
            Priority = priority,
            SessionId = sessionId,
            QueuedAt = now,
            Seq = ++_seq,
            Hold = Files.Bool(req, "hold") ?? true,
            MissedId = Files.Str(req, "missed_id") ?? "",
            Source = Files.Str(req, "source"),
            OriginFile = Files.Str(req, "origin_file"),
            Sender = Files.Str(req, "sender") ?? Speaker.NameOf(sessionId),
            WavPath = wav,
        };
        Enqueue(line);
        return Ok("speak", new JsonObject { ["line_id"] = lineId, ["position"] = Queue.IndexOf(line) + (_current is null ? 0 : 1) }, "queued");
    }

    static void Enqueue(Line line)
    {
        Queue.Add(line);
        Log($"queued {line.LineId} p{line.Priority} session={line.SessionId ?? "-"} depth={Queue.Count}: {Synth.Preview(line.Text)}");
        // Only an alarm, or a user interrupt/replay, takes the speaker from the line playing; every other line
        // queues behind it, whatever its priority. The cut line goes back in the queue.
        if (_current is not null && Preempts(line.Priority, _current.Priority))
        {
            var cut = _current;
            var heard = AudioOut.StopClip();
            _current = null;
            Ledger.Requeued(cut.LineId, heard);
            cut.HeardMs = heard;
            Queue.Add(cut);
            Log($"preempted {cut.LineId} after {heard} ms for {line.LineId}");
        }
    }

    static JsonObject PlayHistory(JsonObject req)
    {
        var id = Files.Str(req, "line_id") ?? Files.Str(req, "id");
        var wav = Files.Str(req, "wav");
        string? text = Files.Str(req, "text");
        if (wav is null && id is not null)
        {
            var found = History.Find(id);
            if (found is null) return Error("play_history", $"no history line {id}");
            (wav, text) = found.Value;
        }
        if (wav is null || !File.Exists(wav)) return Error("play_history", "no such WAV");
        var line = new Line
        {
            LineId = "replay-" + Guid.NewGuid().ToString("N")[..12],
            Text = text ?? "",
            Priority = 1,
            Seq = ++_seq,
            Hold = false,
            WavPath = wav,
        };
        Enqueue(line);
        return Ok("play_history", new JsonObject { ["line_id"] = line.LineId }, "queued");
    }

    static JsonObject MissedPlay()
    {
        var missed = Missed.Load().Where(l => Files.Str(l, "status") == Missed.MissedStatus)
            .OrderBy(l => Files.Num(l, "queued_at") ?? 0).ToList();
        var ids = new JsonArray();
        foreach (var m in missed)
        {
            var mid = Files.Str(m, "id") ?? Missed.NewId();
            var lineId = "missed-" + mid + "-" + Guid.NewGuid().ToString("N")[..6];
            Ledger.Admit(lineId, Files.Str(m, "text") ?? "", Files.Now());
            Enqueue(new Line
            {
                LineId = lineId,
                Text = Files.Str(m, "text") ?? "",
                Priority = 2,
                SessionId = Files.Str(m, "session_id"),
                Seq = ++_seq,
                Hold = false,
                MissedId = mid,
                Sender = Files.Str(m, "sender"),
            });
            ids.Add((JsonNode)lineId);
        }
        return Ok("missed_play", new JsonObject { ["queued"] = ids.Count, ["line_ids"] = ids });
    }

    /// <summary>With a session: stops that session's speech only, never another's. Without one (his `auto-speech
    /// stop`): the line playing is cut and every waiting line is set aside on the missed list, so nothing he did not
    /// hear is lost and nothing stalls; `missed play` brings them back.</summary>
    static JsonObject Interrupt(string? sessionId, string? source)
    {
        var stopped = false;
        if (_current is not null && (sessionId is null || _current.SessionId == sessionId))
        {
            StopCurrent("interrupted", setAside: true);
            stopped = true;
        }
        var purged = 0;
        var setAside = 0;
        if (sessionId is null)
        {
            foreach (var l in Queue.ToList())
            {
                Queue.Remove(l);
                if (l.WavPath is not null) { Ledger.Dropped(l.LineId, "stopped"); continue; }
                var mid = Missed.Put(l, Missed.MissedStatus, "stopped");
                Ledger.Dropped(l.LineId, "stopped", 0, mid);
                setAside++;
            }
        }
        else
        {
            foreach (var l in Queue.Where(l => l.SessionId == sessionId).ToList())
            {
                Ledger.Dropped(l.LineId, "interrupted");
                if (!string.IsNullOrEmpty(l.MissedId)) Missed.Remove(l.MissedId);
                Queue.Remove(l);
                purged++;
            }
        }
        Log($"interrupt session={sessionId ?? "-"} source={source ?? "-"} stopped={stopped} purged={purged} set_aside={setAside}");
        return Ok("interrupt", new JsonObject { ["stopped"] = stopped, ["purged"] = purged, ["set_aside"] = setAside });
    }

    /// <summary>He typed a new prompt in one session: that session's tool narration (P4) is out of date, so it
    /// goes. Its spoken replies (P3, how the Desk says a turn) and direct speech (P1/P2) are kept and play in
    /// turn, and no other session's line is touched (the 2026-12-01 queuing fix: lines queue, never interrupt).</summary>
    static JsonObject SessionPrompt(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return Error("session_prompt", "session_id is required");
        var stopped = false;
        if (_current is not null && _current.SessionId == sessionId && _current.Priority >= 4)
        {
            StopCurrent("superseded by a new prompt", false);
            stopped = true;
        }
        var purged = 0;
        foreach (var l in Queue.Where(l => l.SessionId == sessionId && l.Priority >= 4).ToList())
        {
            Ledger.Dropped(l.LineId, "superseded by a new prompt");
            if (!string.IsNullOrEmpty(l.MissedId)) Missed.Remove(l.MissedId);
            Queue.Remove(l);
            purged++;
        }
        Log($"session_prompt session={sessionId} stopped={stopped} purged={purged}");
        return Ok("session_prompt", new JsonObject { ["stopped"] = stopped, ["purged"] = purged });
    }

    /// <summary>Whether a "finished" clip ended before its end. A clip that plays out reports its whole length
    /// (a seek to the end still plays to the last sample); only a lost output finishes it early. 100 ms of slack
    /// covers rounding.</summary>
    public static bool EndedShort(long heardMs, long durationMs) => heardMs + 100 < durationMs;

    static void StopCurrent(string reason, bool setAside = false)
    {
        if (_current is null) return;
        var line = _current;
        _current = null;
        var heard = AudioOut.StopClip();
        CutShort(reason, setAside, line, heard);
    }

    static JsonObject? PlayingJson() => _current is null ? null : new JsonObject
    {
        ["line_id"] = _current.LineId,
        ["text"] = _current.Text,
        ["priority"] = _current.Priority,
        ["session_id"] = _current.SessionId,
        ["position_ms"] = AudioOut.PositionMs,
        ["duration_ms"] = AudioOut.DurationMs,
        ["paused"] = AudioOut.Paused,
    };

    /// <summary>Seek requests come as {to: "+N"|"-N"|"N"|"end"} or {mode: relative|absolute|end, seconds}.</summary>
    static string SeekTarget(JsonObject req)
    {
        var to = Files.Str(req, "to") ?? Files.Str(req, "target");
        if (to is not null) return to;
        var mode = Files.Str(req, "mode") ?? "absolute";
        var seconds = Files.Num(req, "seconds") ?? 0;
        var n = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return mode switch
        {
            "end" => "end",
            "relative" => seconds >= 0 ? "+" + n : n,
            _ => n,
        };
    }

    static JsonObject Seek(string to)
    {
        if (_current is null) return Error("seek", "nothing is playing");
        to = to.Trim();
        if (to == "end") AudioOut.SeekEnd();
        else if (double.TryParse(to.TrimStart('+'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s))
            AudioOut.Seek(s, relative: to.StartsWith('+') || to.StartsWith('-'));
        else return Error("seek", $"seek wants +N, -N, N or end, got '{to}'");
        return Ok("seek", new JsonObject { ["position_ms"] = AudioOut.PositionMs });
    }

    static void OnFinished(Line line, long heard)
    {
        if (!ReferenceEquals(line, _current)) return;
        _current = null;
        _lastFinishedAt = Files.Now();
        if (Pcm.TryGetValue(line.LineId, out var played) && EndedShort(heard, (long)(Wav.Seconds(played.Length) * 1000)))
        {
            // The output was lost mid-line (a reopen on a new device failed): not heard in full, so set aside.
            CutShort("output lost", setAside: true, line, heard);
            return;
        }
        Ledger.Done(line.LineId, heard);
        if (!string.IsNullOrEmpty(line.MissedId)) Missed.Remove(line.MissedId);
        if (line.WavPath is null && Pcm.TryGetValue(line.LineId, out var pcm)) History.ExportLater(line, pcm, heard, cutShort: false);
        Pcm.Remove(line.LineId);
        Log($"done {line.LineId} heard {heard} ms");
    }

    static void OnTick()
    {
        var now = Files.Now();
        if (now - _lastConfigCheck > 5)
        {
            _lastConfigCheck = now;
            _config = QueueConfig.Load();
        }
        if (_current is null) AudioOut.CloseIfIdle(TimeSpan.FromSeconds(_config.IdleCloseSeconds));
    }

    /// <summary>The scheduler: settle stale lines, honour holds, start the next line when the speaker is free,
    /// and keep the line after it rendering while this one plays.</summary>
    static void Pump()
    {
        var now = Files.Now();
        foreach (var l in Queue.ToList())
        {
            var stale = _config.StaleFor(l.Priority);
            if (stale > 0 && now - l.QueuedAt > stale)
            {
                Queue.Remove(l);
                var mid = Missed.Put(l, Missed.MissedStatus, "stale backlog");
                Ledger.Dropped(l.LineId, "stale", 0, mid);
                Log($"stale {l.LineId} after {now - l.QueuedAt:0} s, set aside as missed {mid}");
            }
        }
        var ordered = PlayOrder();
        foreach (var l in ordered.Take(2)) StartRender(l);
        if (_current is not null || _paused || ordered.Count == 0) return;
        // A short breath between lines; the open stream already carries the last syllable to the headset.
        if (now - _lastFinishedAt < BreathSeconds) return;

        var head = ordered[0];
        // An alarm and a P1 are never held, yielded or set aside for a meeting.
        if (head.Hold && head.Priority > 1)
        {
            var (holders, inMeeting) = YieldCheck();
            if (holders.Count > 0)
            {
                if (inMeeting)
                {
                    // In a meeting a line is never held: it is set aside at once for later.
                    Queue.Remove(head);
                    var mid = Missed.Put(head, Missed.MissedStatus, "meeting", holders, now - head.QueuedAt);
                    Ledger.Dropped(head.LineId, "meeting", 0, mid);
                    Log($"meeting: set aside {head.LineId} as missed {mid}");
                    return;
                }
                if (head.HoldStartedAt == 0)
                {
                    head.HoldStartedAt = now;
                    head.HeldFor = holders;
                    Missed.Put(head, Missed.Held, "held", holders);
                    Log($"holding {head.LineId} for {string.Join(", ", holders)}");
                }
                else if (now - head.HoldStartedAt > _config.HoldMaxWait)
                {
                    Queue.Remove(head);
                    var mid = Missed.Put(head, Missed.MissedStatus, "longest wait", holders, now - head.HoldStartedAt);
                    Ledger.Dropped(head.LineId, "held too long", 0, mid);
                    Log($"held too long {head.LineId}: missed {mid}");
                }
                return;
            }
        }

        if (head.Render is null || !head.Render.IsCompleted) return;
        if (!head.Render.IsCompletedSuccessfully)
        {
            Queue.Remove(head);
            Ledger.Dropped(head.LineId, "synth failed");
            Log($"synth failed {head.LineId}: {head.Render.Exception?.GetBaseException().Message}");
            return;
        }
        Queue.Remove(head);
        var pcm = head.Render.Result;
        Pcm[head.LineId] = pcm;
        _current = head;
        _lastGroup = ReplyGroup(head);
        Ledger.Playing(head.LineId, (long)(Wav.Seconds(pcm.Length) * 1000));
        var line = head;
        AudioOut.Play(pcm, heard => Inbox.Writer.TryWrite(new Msg("finished", Line: line, Heard: heard)));
        Log($"playing {head.LineId} p{head.Priority} {Wav.Seconds(pcm.Length):0.0}s session={head.SessionId ?? "-"}");
        foreach (var l in PlayOrder().Take(1)) StartRender(l);
    }

    /// <summary>The order lines play in: an alarm first; then a P1 barge-in; then the rest of the reply now being
    /// said (its clips turn-x, turn-x-c2, … from the same session), so no other line lands in the middle of a
    /// reply; then by priority, first in first out.</summary>
    static List<Line> PlayOrder() =>
        Queue.OrderBy(l => l.Priority <= 1 ? l.Priority : _lastGroup is not null && ReplyGroup(l) == _lastGroup ? 2 : 3)
            .ThenBy(l => l.Priority)
            .ThenBy(l => l.Seq)
            .ToList();

    /// <summary>A reply's clips share a group: the session plus the line id without its "-cN" suffix.</summary>
    public static string ReplyGroup(Line line) =>
        (line.SessionId ?? "") + "|" + System.Text.RegularExpressions.Regex.Replace(line.LineId, @"-c\d+$", "");

    /// <summary>The gate's one question per tick: who holds speech and whether that is a meeting, both from a
    /// single <see cref="SoundYield.Assess()"/> (one Core Audio read, native process lookups, no /bin/ps).
    /// Fails open: an error holds nothing.</summary>
    public static (List<string> Holders, bool InMeeting) YieldCheck()
    {
        try
        {
            var a = SoundYield.Assess();
            return (SoundYield.Holders(a), a.InMeeting);
        }
        catch (Exception e)
        {
            Log($"sound-yield check failed: {e.Message}");
            return ([], false);
        }
    }

    static bool SafeSelfAnnounced(Line line)
    {
        try { return SpeakerAttribution.IsSelfAnnounced(line.Text, line.SessionId); }
        catch (Exception e) { Log($"self-announced check failed: {e.Message}"); return false; }
    }

    static void StartRender(Line line)
    {
        if (line.Render is not null) return;
        if (line.WavPath is not null)
        {
            var path = line.WavPath;
            line.Render = Task.Run(() => Wav.ReadMono(path));
        }
        else
        {
            // A line that already opens with "<desk> here," is not named a second time.
            var prefix = SafeSelfAnnounced(line) ? null : SafePrefix(line.SessionId);
            line.Spoken = prefix is null ? line.Text : prefix + " " + line.Text;
            Ledger.SynthStarted(line.LineId);
            var spoken = line.Spoken;
            line.Render = Task.Run(async () =>
            {
                var (pcm, voice) = await Synth.RenderWithVoiceAsync(spoken, CancellationToken.None);
                line.Voice = voice;
                return pcm;
            });
        }
        line.Render.ContinueWith(_ => Inbox.Writer.TryWrite(new Msg("rendered")), TaskScheduler.Default);
    }

    static string? SafePrefix(string? sessionId)
    {
        try { return Speaker.Prefix(sessionId, Files.Now()); }
        catch (Exception e) { Log($"speaker prefix failed: {e.Message}"); return null; }
    }

    static JsonArray QueueJson()
    {
        var arr = new JsonArray();
        foreach (var l in PlayOrder())
            arr.Add((JsonNode)new JsonObject
            {
                ["line_id"] = l.LineId,
                ["text"] = l.Text,
                ["priority"] = l.Priority,
                ["session_id"] = l.SessionId,
                ["queued_at"] = l.QueuedAt,
                ["state"] = l.HoldStartedAt > 0 ? "held" : l.Render is { IsCompleted: true } ? "rendered" : l.Render is null ? "waiting" : "rendering",
            });
        return arr;
    }

    static JsonObject Status()
    {
        var playing = PlayingJson();
        var head = PlayOrder().FirstOrDefault();
        return Ok("status", new JsonObject
        {
            ["pid"] = Environment.ProcessId,
            ["uptime_s"] = Math.Round((DateTime.UtcNow - _startedAt).TotalSeconds, 1),
            ["implementation"] = "csharp",
            ["playing"] = playing,
            ["paused"] = _paused,
            ["queue_depth"] = Queue.Count,
            ["queue"] = QueueJson(),
            ["holding"] = head is { HoldStartedAt: > 0 }
                ? new JsonObject { ["for"] = new JsonArray(head.HeldFor.Select(h => (JsonNode?)h).ToArray()), ["since"] = head.HoldStartedAt }
                : null,
            ["audio"] = AudioOut.Telemetry(),
            ["yield"] = SoundYield.Telemetry(),
            ["replays_history"] = true,
            ["socket"] = Paths.Socket,
            ["state_dir"] = Paths.StateDir,
        });
    }


    /// <summary>Record a line that was not heard in full: dropped in the ledger with what was heard, exported to
    /// the history as cut short, and (when <paramref name="setAside"/>) put on the missed list to be played again.</summary>
    static void CutShort(string reason, bool setAside, Line line, long heard)
    {
        var missedId = setAside && line.WavPath is null ? Missed.Put(line, Missed.MissedStatus, "cut short") : "";
        Ledger.Dropped(line.LineId, reason, heard, missedId);
        if (line.WavPath is null && Pcm.TryGetValue(line.LineId, out var pcm))
            History.ExportLater(line, pcm, heard, cutShort: true);
        Pcm.Remove(line.LineId);
        Log($"{reason} {line.LineId} after {heard} ms");
    }

    /// <summary>Priority 0: an alarm (the siren and its message). It cuts any line playing but another alarm,
    /// plays first, is never held, yielded, set aside in a meeting, or dropped as stale.</summary>
    public const int AlarmPriority = 0;

    /// <summary>Whether a line arriving at <paramref name="arriving"/> priority cuts the line playing at
    /// <paramref name="playing"/>. Only an alarm (cuts anything but an alarm) and a P1 user interrupt/replay
    /// (cuts P2–P4, never an alarm) do; every other line queues behind the one playing.</summary>
    public static bool Preempts(int arriving, int playing) =>
        arriving == AlarmPriority ? playing > AlarmPriority : arriving == 1 && playing > 1;


    /// <summary>The clean stop (SIGTERM, a socket shutdown): nothing is lost. The line playing is recorded cut short with
    /// what was heard and kept to be played again from the start, every queued line is kept, and the in-flight file is
    /// written final for the next daemon. A line that had already played to its end is recorded done instead.</summary>
    private static void KeepForNextDaemon()
    {
        var cut = _current;
        if (cut is not null)
        {
            var heard = AudioOut.StopClip();
            if (Pcm.TryGetValue(cut.LineId, out var pcm) && !EndedShort(heard, (long)(Wav.Seconds(pcm.Length) * 1000)))
            {
                Ledger.Done(cut.LineId, heard);
                if (!string.IsNullOrEmpty(cut.MissedId)) Missed.Remove(cut.MissedId);
                _current = cut = null;
            }
            else
            {
                Ledger.Requeued(cut.LineId, heard);
                cut.HeardMs = heard;
            }
        }
        SaveInflight(true);
        _current = null;
        Log($"daemon stopped: kept {Queue.Count} line(s) for the next daemon" +
            (cut is null ? "" : $", {cut.LineId} cut after {cut.HeardMs} ms and kept to play again"));
    }


    /// <summary>Bring back what the last daemon left in its in-flight file. After a clean stop every line is re-queued,
    /// the one cut first (played again from the start, as a pre-empted line is). After a stop it could not handle
    /// (SIGKILL, a crash) the line that was playing is recorded cut short with the last position the daemon wrote and
    /// set aside as missed, so a line that brought the daemon down cannot do it again on its own; the queued lines are
    /// re-queued. The usual stale rules apply to every re-queued line. Returns the line ids brought back.</summary>
    private static HashSet<string> RestoreInflight()
    {
        var ids = new HashSet<string>();
        if (Files.ReadJson(Paths.InflightFile) is not JsonObject file) return ids;
        var clean = Files.Bool(file, "clean") == true;
        var restored = new List<Line>();
        if (file["playing"] is JsonObject playing && LineFrom(playing) is { } line)
        {
            ids.Add(line.LineId);
            var heard = (long)(Files.Num(playing, "heard_ms") ?? 0);
            line.HeardMs = heard;
            if (clean)
            {
                // The stopping daemon recorded it re-queued; only an older record still shows it playing.
                if (Files.Str(Ledger.Get(line.LineId), "state") == "playing") Ledger.Requeued(line.LineId, heard);
                restored.Add(line);
            }
            else
            {
                var mid = line.WavPath is null ? Missed.Put(line, Missed.MissedStatus, "daemon died") : "";
                Ledger.Dropped(line.LineId, "daemon died", heard, mid, cutShort: true);
                Log($"daemon died while {line.LineId} played: cut after {heard} ms, set aside as missed {mid}");
            }
        }
        foreach (var q in (file["queue"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (LineFrom(q) is not { } l || !ids.Add(l.LineId)) continue;
            restored.Add(l);
        }
        var heldIds = Missed.Load().Where(m => Files.Str(m, "status") == Missed.Held).Select(m => Files.Str(m, "id")).ToHashSet();
        foreach (var l in restored)
        {
            // Back in the queue, it is held again (under the same id) if it must be; not missed meanwhile.
            if (heldIds.Contains(l.MissedId)) { Missed.Remove(l.MissedId); l.MissedId = ""; }
            if (Ledger.Get(l.LineId) is null) Ledger.Admit(l.LineId, l.Text, Files.Now());
            Queue.Add(l);
        }
        if (clean && restored.Count > 0 && file["playing"] is JsonObject) _lastGroup = ReplyGroup(restored[0]);
        Log($"restored {restored.Count} line(s) left by the last daemon ({(clean ? "clean stop" : "it died")}): " +
            string.Join(", ", restored.Select(l => l.LineId)));
        return ids;
    }


    /// <summary>Keep the in-flight file current: rewritten when the line playing or the queue changes, and once a second
    /// of play so a daemon that dies leaves the position it had reached; <paramref name="clean"/> marks the final write
    /// of a clean stop.</summary>
    private static void SaveInflight(bool clean)
    {
        // At a clean stop the clip is already stopped: what was heard is on the line.
        var heard = _current is null ? 0 : clean ? _current.HeardMs : AudioOut.PositionMs;
        var shape = (_current?.LineId ?? "-") + "|" + string.Join(",", Queue.Select(l => l.LineId));
        if (!clean && shape == _inflightShape && (_current is null || heard - _inflightHeard < 1000)) return;
        _inflightShape = shape;
        _inflightHeard = heard;
        var file = new JsonObject
        {
            ["version"] = 1,
            ["pid"] = Environment.ProcessId,
            ["written_at"] = Files.Now(),
            ["clean"] = clean,
            ["playing"] = _current is null ? null : LineJson(_current, heard),
            ["queue"] = new JsonArray(Queue.Select(l => (JsonNode?)LineJson(l, l.HeardMs)).ToArray()),
        };
        try { Files.WriteJson(Paths.InflightFile, file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log($"in-flight write failed: {e.Message}"); }
    }

    /// <summary>A line back from the in-flight file (a fresh queue number, in file order); null when it has no id or words.</summary>
    private static Line? LineFrom(JsonObject o)
    {
        var id = Files.Str(o, "line_id");
        var text = Files.Str(o, "text");
        if (string.IsNullOrEmpty(id) || text is null) return null;
        return new Line
        {
            LineId = id,
            Text = text,
            Priority = (int)(Files.Num(o, "priority") ?? 2),
            SessionId = Files.Str(o, "session_id"),
            QueuedAt = Files.Num(o, "queued_at") ?? Files.Now(),
            Seq = ++_seq,
            Hold = Files.Bool(o, "hold") ?? true,
            MissedId = Files.Str(o, "missed_id") ?? "",
            Source = Files.Str(o, "source"),
            OriginFile = Files.Str(o, "origin_file"),
            Sender = Files.Str(o, "sender"),
            WavPath = Files.Str(o, "wav"),
            HeardMs = (long)(Files.Num(o, "heard_ms") ?? 0),
        };
    }


    /// <summary>A line as the in-flight file keeps it: everything needed to queue it again, words in full.</summary>
    private static JsonObject LineJson(Line line, long heard) => new()
    {
        ["line_id"] = line.LineId,
        ["text"] = line.Text,
        ["priority"] = line.Priority,
        ["session_id"] = line.SessionId,
        ["queued_at"] = line.QueuedAt,
        ["hold"] = line.Hold,
        ["missed_id"] = line.MissedId,
        ["source"] = line.Source,
        ["origin_file"] = line.OriginFile,
        ["sender"] = line.Sender,
        ["wav"] = line.WavPath,
        ["heard_ms"] = heard,
    };
}

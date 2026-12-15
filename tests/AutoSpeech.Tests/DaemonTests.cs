using System.Buffers.Binary;
using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

/// <summary>End-to-end tests of the daemon: the built binary runs as its own process in a private
/// runtime folder and these tests talk to it over its Unix socket. It plays to the null sink at real
/// speed (<see cref="QuietAudio"/>), so lines are short and the class sits in the "audio" collection. Lines are sent with
/// hold=false so another app's sound on this Mac cannot hold them.</summary>
[Collection("audio")]
public sealed class DaemonTests : IClassFixture<DaemonHarness>
{
    // About three seconds of speech: long enough to catch playing, pause, seek and cut.
    const string Long = "Daemon test line, a few more words to keep it going.";
    const string Short = "Daemon test.";

    readonly DaemonHarness d;

    public DaemonTests(DaemonHarness harness)
    {
        d = harness;
        d.Send("stop");
        d.Send("resume");
    }

    static string Id(string name) => $"t-{name}-{Guid.NewGuid().ToString("N")[..8]}";

    [Fact]
    public void Ping_answers_ok_with_the_daemon_pid()
    {
        var r = d.Send("ping");
        Assert.Equal("ok", (string?)r["status"]);
        Assert.Equal("ping", (string?)r["action"]);
        Assert.Equal(d.Pid, (int)r["pid"]!);
    }

    [Fact]
    public void Was_said_answers_over_the_socket_from_the_ledger()
    {
        var id = Id("said");
        var r = d.Send(new JsonObject { ["action"] = "was_said", ["line_ids"] = new JsonArray(id), ["check_autoplay"] = false, ["past_deadline"] = true });
        Assert.Equal("ok", (string?)r["status"]);
        Assert.Equal("auto-speech", (string?)r["source"]);
        Assert.Equal(WasItSaid.NeverPlayed, (string?)r["verdict"]); // no record of the line, and past the deadline
        Assert.Equal("error", (string?)d.Send("was_said")["status"]);
    }

    [Fact]
    public void Speak_plays_to_done_and_writes_history()
    {
        var id = Id("speak");
        var r = d.Speak(Short, priority: 2, session: "sess-speak", lineId: id);
        Assert.Equal("queued", (string?)r["status"]);
        Assert.Equal(id, (string?)r["line_id"]);

        d.WaitFor(() => d.LedgerState(id) == "done", 30, $"{id} done");
        var rec = d.Ledger(id)!;
        Assert.True((long)rec["heard_ms"]! > 0, rec.ToJsonString());
        Assert.False((bool)rec["cut_short"]!);
        Assert.Equal(1, (int)rec["plays"]!);

        string? sidecar = null;
        d.WaitFor(() => (sidecar = d.SidecarFor(id)) is not null, 10, $"history sidecar for {id}");
        var side = JsonNode.Parse(File.ReadAllText(sidecar!))!.AsObject();
        Assert.Equal(id, (string?)side["line_id"]);
        Assert.True((long)side["heard_ms"]! > 0);
        Assert.False((bool)side["cut_short"]!);
        Assert.Equal("explicit", (string?)side["priority_name"]);
        Assert.Equal(2, (int)side["priority"]!);
        var wav = Path.Combine(d.HistoryDir, (string)side["wav"]!);
        Assert.True(File.Exists(wav), wav);
        var wavBytes = File.ReadAllBytes(wav);
        Assert.True(wavBytes.Length > 44, "WAV has audio after its header");
        Assert.Equal(48000u, BinaryPrimitives.ReadUInt32LittleEndian(wavBytes.AsSpan(24, 4)));
    }

    [Fact]
    public void Duplicate_line_id_answers_with_the_existing_line_and_is_not_queued_twice()
    {
        var id = Id("dup");
        Assert.Equal("queued", (string?)d.Speak(Short, lineId: id)["status"]);

        var again = d.Speak(Short, lineId: id);
        Assert.Equal("ok", (string?)again["status"]);
        var line = Assert.IsType<JsonObject>(again["line"]);
        Assert.Equal(id, (string?)line["line_id"]);
        Assert.Contains((string?)line["state"], new[] { "queued", "playing", "done" });

        var queued = (JsonArray)d.Send("queue")["lines"]!;
        Assert.True(queued.Count(l => (string?)l!["line_id"] == id) <= 1);

        d.WaitFor(() => d.LedgerState(id) == "done", 30, $"{id} done");
        var rec = d.Ledger(id)!;
        Assert.Equal(1, (int)rec["plays"]!);
        Assert.Equal(2, (int)rec["sends"]!);

        // Done today: still answered with the existing record, still not queued.
        var third = d.Speak(Short, lineId: id);
        Assert.Equal("ok", (string?)third["status"]);
        Assert.Equal("done", (string?)third["line"]!["state"]);
        Assert.Equal(0, (int)d.Status()["queue_depth"]!);
    }

    [Fact]
    public void Interrupt_from_another_session_leaves_the_playing_line_and_purges_only_that_sessions_queue()
    {
        var a = Id("a");
        var b1 = Id("b1");
        var b2 = Id("b2");
        var a2 = Id("a2");
        d.Speak(Long, session: "sess-A", lineId: a);
        d.WaitPlaying(a);
        d.Speak(Short, session: "sess-B", lineId: b1);
        d.Speak(Short, session: "sess-B", lineId: b2);
        d.Speak(Short, session: "sess-A", lineId: a2);

        var r = d.Send(new JsonObject { ["action"] = "interrupt", ["session_id"] = "sess-B" });
        Assert.Equal("ok", (string?)r["status"]);
        Assert.False((bool)r["stopped"]!);
        Assert.Equal(2, (int)r["purged"]!);

        var status = d.Status();
        Assert.Equal(a, (string?)status["playing"]!["line_id"]);
        var queue = ((JsonArray)status["queue"]!).Select(l => (string?)l!["line_id"]).ToList();
        Assert.Equal([a2], queue);
        foreach (var b in new[] { b1, b2 })
        {
            var rec = d.Ledger(b)!;
            Assert.Equal("dropped", (string?)rec["state"]);
            Assert.Equal("interrupted", (string?)rec["reason"]);
        }

        d.WaitFor(() => d.LedgerState(a) == "done", 30, $"{a} done");
        d.WaitFor(() => d.LedgerState(a2) == "done", 30, $"{a2} done");
    }

    [Fact]
    public void Interrupt_from_the_playing_session_cuts_its_line()
    {
        var a = Id("cut");
        d.Speak(Long, session: "sess-cut", lineId: a);
        var playing = d.WaitPlaying(a, minPositionMs: 300);
        var duration = (long)playing["duration_ms"]!;

        var r = d.Send(new JsonObject { ["action"] = "interrupt", ["session_id"] = "sess-cut" });
        Assert.True((bool)r["stopped"]!);
        Assert.Null(d.Playing());

        var rec = d.Ledger(a)!;
        Assert.Equal("dropped", (string?)rec["state"]);
        Assert.Equal("interrupted", (string?)rec["reason"]);
        Assert.True((bool)rec["cut_short"]!);
        var heard = (long)rec["heard_ms"]!;
        Assert.InRange(heard, 1, duration);

        string? sidecar = null;
        d.WaitFor(() => (sidecar = d.SidecarFor(a)) is not null, 10, $"history sidecar for cut {a}");
        var side = JsonNode.Parse(File.ReadAllText(sidecar!))!.AsObject();
        Assert.True((bool)side["cut_short"]!);
        Assert.Equal(heard, (long)side["heard_ms"]!);
    }

    [Fact]
    public void Stop_purges_everything()
    {
        var ids = new[] { Id("s1"), Id("s2"), Id("s3") };
        d.Speak(Long, session: "sess-1", lineId: ids[0]);
        d.Speak(Short, session: "sess-2", lineId: ids[1]);
        d.Speak(Short, session: "sess-3", lineId: ids[2]);
        d.WaitPlaying(ids[0]);

        var r = d.Send("stop");
        Assert.Equal("ok", (string?)r["status"]);
        Assert.Equal(2, (int)r["purged"]!);

        var status = d.Status();
        Assert.Null(status["playing"]);
        Assert.Equal(0, (int)status["queue_depth"]!);
        foreach (var id in ids)
        {
            var rec = d.Ledger(id)!;
            Assert.Equal("dropped", (string?)rec["state"]);
            Assert.Equal("stopped", (string?)rec["reason"]);
        }
    }

    [Fact]
    public void A_replys_next_clip_plays_before_a_P2_line_that_arrived_first()
    {
        var reply = Id("turn");
        var clip2 = reply + "-c2";
        var other = Id("other");
        d.Speak(Long, priority: 3, session: "sess-reply", lineId: reply);
        d.WaitPlaying(reply, minPositionMs: 200);
        d.Speak(Short, priority: 2, session: "sess-other", lineId: other);
        d.Speak(Short, priority: 3, session: "sess-reply", lineId: clip2);

        d.WaitFor(() => d.LedgerState(other) == "done", 40, $"{other} done");
        var c2 = d.Ledger(clip2)!;
        Assert.Equal("done", (string?)c2["state"]);
        Assert.True((double)c2["done_at"]! <= (double)d.Ledger(other)!["playing_at"]!,
            "the reply's second clip should play before a P2 line from another session lands in the middle of it");
    }

    [Fact]
    public void Session_prompt_drops_only_that_sessions_narration_and_keeps_its_reply()
    {
        var playing = Id("b");
        var reply = Id("a-reply");
        var narration = Id("a-narr");
        d.Speak(Long, priority: 3, session: "sess-b", lineId: playing);
        d.WaitPlaying(playing, minPositionMs: 200);
        d.Speak(Short, priority: 3, session: "sess-a", lineId: reply);
        d.Speak(Short, priority: 4, session: "sess-a", lineId: narration);

        var r = d.Send(new JsonObject { ["action"] = "session_prompt", ["session_id"] = "sess-a" });
        Assert.Equal(1, (int)r["purged"]!);
        Assert.Equal("dropped", d.LedgerState(narration));
        d.WaitFor(() => d.LedgerState(reply) == "done", 40, $"{reply} done");
        Assert.False((bool)d.Ledger(playing)!["cut_short"]!);
    }

    [Fact]
    public void P1_preempts_a_playing_P3_line_which_is_requeued_and_later_finishes()
    {
        var low = Id("p3");
        var high = Id("p1");
        d.Speak(Long, priority: 3, session: "sess-pre", lineId: low);
        d.WaitPlaying(low, minPositionMs: 300);

        Assert.Equal("queued", (string?)d.Speak(Short, priority: 1, session: "sess-pre", lineId: high)["status"]);
        var cut = d.Ledger(low)!;
        Assert.Equal("queued", (string?)cut["state"]);
        Assert.Equal(1, (int)cut["retries"]!);
        var playing = d.Playing();
        Assert.NotEqual(low, (string?)playing?["line_id"]);

        d.WaitFor(() => d.LedgerState(high) == "done", 30, $"{high} done");
        d.WaitFor(() => d.LedgerState(low) == "done", 40, $"{low} done after requeue");
        var rec = d.Ledger(low)!;
        Assert.Equal(2, (int)rec["plays"]!);
        Assert.False((bool)rec["cut_short"]!);
        Assert.True((double)rec["done_at"]! > (double)d.Ledger(high)!["done_at"]!);
    }

    [Fact]
    public void Pause_holds_position_and_resume_continues()
    {
        var id = Id("pause");
        d.Speak(Long, lineId: id);
        d.WaitPlaying(id, minPositionMs: 300);

        Assert.Equal("ok", (string?)d.Send("pause")["status"]);
        Thread.Sleep(400);
        var p1 = d.Playing()!;
        Assert.True((bool)p1["paused"]!);
        Thread.Sleep(800);
        var p2 = d.Playing()!;
        Assert.Equal(id, (string?)p2["line_id"]);
        Assert.Equal((long)p1["position_ms"]!, (long)p2["position_ms"]!);

        Assert.Equal("ok", (string?)d.Send("resume")["status"]);
        var held = (long)p2["position_ms"]!;
        d.WaitFor(() =>
        {
            var p = d.Playing();
            return p is null || (long)p["position_ms"]! > held;
        }, 5, "position to move after resume");
        d.WaitFor(() => d.LedgerState(id) == "done", 30, $"{id} done after resume");
    }

    [Fact]
    public void Seek_end_finishes_the_line()
    {
        var id = Id("seek");
        d.Speak(Long, lineId: id);
        var playing = d.WaitPlaying(id, minPositionMs: 100);
        var remaining = (long)playing["duration_ms"]! - (long)playing["position_ms"]!;
        Assert.True(remaining > 1000, $"line too short to test seek: {remaining} ms left");

        var r = d.Send(new JsonObject { ["action"] = "seek", ["to"] = "end" });
        Assert.Equal("ok", (string?)r["status"]);
        d.WaitFor(() => d.LedgerState(id) == "done", 2, $"{id} done soon after seek end");
        Assert.Null(d.Playing());
    }

    [Fact]
    public void Stale_P4_line_behind_a_P2_line_is_dropped_and_set_aside_as_missed()
    {
        var toml = Path.Combine(d.ConfigDir, "queue.toml");
        Directory.CreateDirectory(d.ConfigDir);
        File.WriteAllText(toml, "[queue]\nstale_seconds_p4 = 1\n");
        try
        {
            Assert.Equal("ok", (string?)d.Send("reload")["status"]);
            var front = Id("p2");
            var stale = Id("p4");
            d.Speak(Long, priority: 2, session: "sess-stale", lineId: front);
            d.WaitPlaying(front);
            d.Speak(Short, priority: 4, session: "sess-stale", lineId: stale);

            d.WaitFor(() => d.LedgerState(stale) == "dropped", 5, $"{stale} dropped as stale");
            var rec = d.Ledger(stale)!;
            Assert.Equal("stale", (string?)rec["reason"]);
            Assert.False(string.IsNullOrEmpty((string?)rec["missed_id"]));

            var missed = d.MissedEntry(stale);
            Assert.NotNull(missed);
            Assert.Equal("missed", (string?)missed["status"]);
            Assert.Equal("stale backlog", (string?)missed["reason"]);
            Assert.Equal((string?)rec["missed_id"], (string?)missed["id"]);
            Assert.Equal(4, (int)missed["priority"]!);
        }
        finally
        {
            File.Delete(toml);
            d.Send("reload");
        }
    }

    [Fact]
    public void Status_reports_implementation_queue_depth_and_audio_telemetry()
    {
        var a = Id("st1");
        var b = Id("st2");
        d.Speak(Long, lineId: a);
        d.WaitPlaying(a);
        d.Speak(Short, lineId: b);

        var s = d.Status();
        Assert.Equal("ok", (string?)s["status"]);
        Assert.Equal("csharp", (string?)s["implementation"]);
        Assert.Equal(d.Pid, (int)s["pid"]!);
        Assert.Equal(1, (int)s["queue_depth"]!);
        Assert.Equal(b, (string?)s["queue"]![0]!["line_id"]);
        Assert.True((bool)s["replays_history"]!);
        var audio = Assert.IsType<JsonObject>(s["audio"]);
        Assert.True((bool)audio["open"]!);
        // No test makes a sound: the daemon under test plays to the null sink (QuietAudio).
        Assert.Equal("null", (string?)audio["sink"]);
        Assert.True((int)audio["buffers"]! > 0);
        Assert.NotNull(audio["underruns"]);
        Assert.True((long)s["playing"]!["duration_ms"]! > 0);
    }
}

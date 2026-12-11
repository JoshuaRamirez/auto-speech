using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

/// <summary>The pre-emption rule on its own: only an alarm (cuts anything but an alarm) and a P1 user
/// interrupt/replay (cuts P2 to P4, never an alarm) take the speaker; everything else queues.</summary>
public sealed class PreemptionRuleTests
{
    [Theory]
    [InlineData(0, 1, true)]
    [InlineData(0, 2, true)]
    [InlineData(0, 3, true)]
    [InlineData(0, 4, true)]
    [InlineData(0, 0, false)]
    [InlineData(1, 0, false)]
    [InlineData(1, 1, false)]
    [InlineData(1, 3, true)]
    [InlineData(2, 3, false)]
    [InlineData(2, 4, false)]
    [InlineData(3, 4, false)]
    [InlineData(3, 2, false)]
    public void Only_an_alarm_or_a_P1_cuts_the_line_playing(int arriving, int playing, bool cuts) =>
        Assert.Equal(cuts, Daemon.Preempts(arriving, playing));
}

/// <summary>Priority 0, the alarm, end to end against the null sink: it cuts what is playing (which goes
/// back in the queue and plays after), can be a WAV file (the siren), and a P1 never cuts it. A non-alarm
/// line of higher priority than the one playing queues behind it.</summary>
[Trait("Category", "E2E")]
public sealed class AlarmE2ETests
{
    const int Alarm = Daemon.AlarmPriority;

    const string LongText =
        "This alarm test line keeps going for a good few seconds, so that there is time for something " +
        "else to arrive while it is still playing, and then it carries on to its end.";

    const string ShortText = "A short alarm test line.";

    static JsonObject Rec(E2EDaemonHarness d, string id) =>
        d.LedgerLine(id) ?? throw new Xunit.Sdk.XunitException($"{id} missing from the ledger");

    static double At(JsonObject rec, string key) => Files.Num(rec, key) ?? double.NaN;

    static void WaitPlaying(E2EDaemonHarness d, string id) =>
        d.WaitStatus(id, s => Files.Str(s, Wire.State) == Wire.PlayingState && (Files.Num(s, Wire.HeardMs) ?? 0) >= 300,
            "to be playing", E2E.StartTimeout);

    static void SpeakAlarm(E2EDaemonHarness d, string lineId, string text, string? wav = null)
    {
        var req = Wire.SpeakRequest(text, Alarm, "alarm", lineId);
        if (wav is not null) req["wav"] = wav;
        var reply = d.Must(req);
        Assert.Equal(Wire.Queued, Files.Str(reply, Wire.ReplyStatus));
    }

    [Fact]
    public void Siren_and_message_cut_a_playing_P3_which_is_requeued_and_plays_after_them()
    {
        using var d = new E2EDaemonHarness();
        var siren = Path.Combine(d.TmpRoot, "siren.wav");
        var tone = new short[Wav.SampleRate * 3 / 2];
        for (var i = 0; i < tone.Length; i++) tone[i] = (short)(3000 * Math.Sin(2 * Math.PI * 880 * i / Wav.SampleRate));
        Wav.WriteMono(siren, tone);

        var p3 = E2E.NewLineId("p3");
        var sirenId = E2E.NewLineId("siren");
        var message = E2E.NewLineId("message");
        d.SpeakQueued(LongText, Wire.TurnAutoplay, "S", p3);
        WaitPlaying(d, p3);

        SpeakAlarm(d, sirenId, "", siren);
        SpeakAlarm(d, message, "A blocker needs you.");

        var cut = Rec(d, p3);
        Assert.Equal(Wire.Queued, Files.Str(cut, Wire.State));
        Assert.Equal(1, (int)(Files.Num(cut, Wire.Retries) ?? 0));

        foreach (var id in new[] { sirenId, message, p3 })
            Assert.Equal(Wire.Done, Files.Str(d.WaitSettled(id), Wire.State));

        var s = Rec(d, sirenId);
        var m = Rec(d, message);
        var p = Rec(d, p3);
        Assert.True(At(s, Wire.DurationMs) >= 1400, $"the siren WAV was not what played: {s.ToJsonString()}");
        Assert.Equal(0, (int)(Files.Num(s, Wire.Retries) ?? 0));
        Assert.Equal(0, (int)(Files.Num(m, Wire.Retries) ?? 0));
        Assert.Equal(2, (int)(Files.Num(p, "plays") ?? 0));
        Assert.NotEqual(true, Files.Bool(p, Wire.CutShortField));
        Assert.True(At(m, Wire.PlayingAt) >= At(s, Wire.DoneAt), "the message should play after the siren");
        Assert.True(At(p, Wire.PlayingAt) >= At(m, Wire.DoneAt), "the cut P3 line should play again after the alarm");
        NoOverlapE2ETests.AssertNoOverlap([s, m, p]);
    }

    [Fact]
    public void A_P2_arriving_while_a_P3_plays_queues_behind_it()
    {
        using var d = new E2EDaemonHarness();
        var p3 = E2E.NewLineId("p3");
        var p2 = E2E.NewLineId("p2");
        d.SpeakQueued(LongText, Wire.TurnAutoplay, "S1", p3);
        WaitPlaying(d, p3);
        d.SpeakQueued(ShortText, Wire.DirectSpeak, "S2", p2);

        Assert.Equal(Wire.PlayingState, Files.Str(d.Status(p3), Wire.State));
        foreach (var id in new[] { p3, p2 })
            Assert.Equal(Wire.Done, Files.Str(d.WaitSettled(id), Wire.State));

        var low = Rec(d, p3);
        Assert.Equal(0, (int)(Files.Num(low, Wire.Retries) ?? 0));
        Assert.NotEqual(true, Files.Bool(low, Wire.CutShortField));
        Assert.True(At(Rec(d, p2), Wire.PlayingAt) >= At(low, Wire.DoneAt) - 0.05, "the P2 line cut in on the P3 line");
    }

    [Fact]
    public void A_P1_does_not_cut_an_alarm()
    {
        using var d = new E2EDaemonHarness();
        var alarm = E2E.NewLineId("alarm");
        var p1 = E2E.NewLineId("p1");
        SpeakAlarm(d, alarm, LongText);
        WaitPlaying(d, alarm);
        d.SpeakQueued(ShortText, Wire.UserInterrupt, "S", p1);

        Assert.Equal(Wire.PlayingState, Files.Str(d.Status(alarm), Wire.State));
        foreach (var id in new[] { alarm, p1 })
            Assert.Equal(Wire.Done, Files.Str(d.WaitSettled(id), Wire.State));

        var a = Rec(d, alarm);
        Assert.Equal(0, (int)(Files.Num(a, Wire.Retries) ?? 0));
        Assert.NotEqual(true, Files.Bool(a, Wire.CutShortField));
        Assert.True(At(Rec(d, p1), Wire.PlayingAt) >= At(a, Wire.DoneAt) - 0.05, "the P1 line cut in on the alarm");
    }

    [Fact]
    public void Mute_silences_speech_but_never_the_alarm()
    {
        using var d = new E2EDaemonHarness();
        var claude = Path.Combine(d.HomeDir, ".claude");
        Directory.CreateDirectory(claude);
        File.WriteAllText(Path.Combine(claude, "auto-speech.disabled"), "");

        var spoken = d.Must(Wire.SpeakRequest(ShortText, Wire.DirectSpeak, "S", E2E.NewLineId("muted")));
        Assert.Equal(true, Files.Bool(spoken, "muted"));

        var alarm = E2E.NewLineId("alarm");
        SpeakAlarm(d, alarm, ShortText);
        Assert.Equal(Wire.Done, Files.Str(d.WaitSettled(alarm), Wire.State));
    }

    [Fact]
    public void A_wav_that_does_not_exist_is_refused()
    {
        using var d = new E2EDaemonHarness();
        var req = Wire.SpeakRequest("", Alarm, "alarm", E2E.NewLineId("nowav"));
        req["wav"] = "/nonexistent/siren.wav";
        var reply = d.Must(req);
        Assert.Equal("error", Files.Str(reply, Wire.ReplyStatus));
    }
}

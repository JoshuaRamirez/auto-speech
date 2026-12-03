using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

/// <summary>auto-speech is the one owner of "was it said" (his Go of 2026-12-02): the verdict over a line's clips comes
/// from its own records, through the said verb and the was_said socket action. These rules moved here from the Desk.</summary>
[Collection("env")]
public sealed class WasItSaidTests : IDisposable
{
    readonly TestEnv env = new();

    public void Dispose() => env.Dispose();

    static LineRecord R(string state, string reason = "", double? synth = 1, double? playing = 2, double? done = 12, double expected = 10) =>
        new("l", state, reason, synth, playing, done, expected);

    static string V(LineRecord r, bool late = false, bool muted = false, bool autoplay = true) =>
        WasItSaid.Judge(muted, autoplay, r, late).Verdict;

    [Fact]
    public void A_line_is_judged_from_its_records()
    {
        Assert.Equal(WasItSaid.Played, V(R("done")));
        Assert.Equal(WasItSaid.Muted, V(R("done"), muted: true));
        Assert.Equal(WasItSaid.AutoplayOff, V(R("done"), autoplay: false));
        // played to its end though the clock shows less than its length: he skipped ahead
        var skipped = WasItSaid.Judge(false, true, R("done", done: 6), false);
        Assert.Equal(WasItSaid.Played, skipped.Verdict);
        Assert.Contains("4 s of 10 s", skipped.Why, StringComparison.Ordinal);
        Assert.Equal(WasItSaid.CutOff, V(R("dropped", "interrupted", done: null)));
        Assert.Equal(WasItSaid.SynthFailed, V(R("dropped", "failed: the voice did not answer", playing: null, done: null)));
        Assert.Equal(WasItSaid.DeviceGone, V(R("dropped", "failed: output device unavailable", playing: null, done: null)));
        Assert.Equal(WasItSaid.SetAside, V(R("dropped", "meeting", playing: null, done: null)));
        Assert.Equal(WasItSaid.SetAside, V(R("dropped", "held while another app played sound", playing: null, done: null)));
        Assert.Equal(WasItSaid.NeverPlayed, V(R("dropped", "stopped", synth: null, playing: null, done: null)));
        Assert.Equal(WasItSaid.Waiting, V(R("queued", synth: null, playing: null, done: null)));
        Assert.Equal(WasItSaid.NeverPlayed, V(R("queued", synth: null, playing: null, done: null), late: true));
        Assert.Equal(WasItSaid.SynthFailed, V(R("queued", playing: null, done: null), late: true));
        Assert.Equal(WasItSaid.CutOff, V(R("playing", done: null), late: true));
        Assert.Equal(WasItSaid.Waiting, V(R("")));
        Assert.Equal(WasItSaid.NeverPlayed, V(R(""), late: true));
    }

    [Fact]
    public void A_lines_clips_are_judged_together()
    {
        static LineRecord C(string state, double playing, double done, string reason = "") => new("c", state, reason, 1, playing, done, 10);
        var all = WasItSaid.Combine([C("done", 0, 10), C("done", 12, 22), C("done", 25, 35)]);
        var verdict = WasItSaid.Judge(false, true, all, false);
        Assert.Equal(WasItSaid.Played, verdict.Verdict);
        Assert.Equal(30, verdict.PlayedSeconds);
        Assert.Equal(WasItSaid.CutOff, WasItSaid.Judge(false, true, WasItSaid.Combine([C("done", 0, 10), C("dropped", 12, 0, "interrupted"), C("done", 15, 25)]), false).Verdict);
        // every clip done is the line played, however short one clip's clock time (he skipped ahead in it)
        Assert.Equal(WasItSaid.Played, WasItSaid.Judge(false, true, WasItSaid.Combine([C("done", 0, 10), C("done", 12, 14), C("done", 15, 25), C("done", 26, 36)]), false).Verdict);
        // a dropped clip is the line's miss once the others have settled
        Assert.Equal(WasItSaid.DeviceGone, WasItSaid.Judge(false, true, WasItSaid.Combine([C("done", 0, 10), new("d", "dropped", "failed: output device unavailable", 1, null, null, 10)]), false).Verdict);
        // a clip still to play comes before a dropped one: the line is still being said
        Assert.Equal(WasItSaid.Waiting, WasItSaid.Judge(false, true, WasItSaid.Combine([C("dropped", 1, 0, "interrupted"), C("queued", 0, 0)]), false).Verdict);
    }

    [Fact]
    public void Said_answers_from_the_ledger_with_each_clips_verdict_and_the_unplayed_clips()
    {
        var now = Files.Now();
        Ledger.Admit("turn-x", "one", now);
        Ledger.Playing("turn-x", 4000);
        Ledger.Done("turn-x", 4000);
        Ledger.Admit("turn-x-c2", "two", now);
        Ledger.Playing("turn-x-c2", 3000);
        Ledger.Dropped("turn-x-c2", "interrupted", 1000);
        Directory.CreateDirectory(Paths.AutoplayEnabledDir);
        File.WriteAllText(Path.Combine(Paths.AutoplayEnabledDir, "s1"), "");

        var answer = WasItSaid.Answer(["turn-x", "turn-x-c2"], "s1", pastDeadline: false);
        Assert.Equal("auto-speech", Files.Str(answer, "source"));
        Assert.Equal(WasItSaid.CutOff, Files.Str(answer, "verdict"));
        Assert.Equal("dropped", Files.Str(answer, "line_state"));
        Assert.True(Files.Bool(answer, "settled"));
        Assert.Equal(2.0, Files.Num(answer, "clip_count"));
        Assert.Equal(["turn-x-c2"], ((JsonArray)answer["unplayed"]!).Select(static n => n!.GetValue<string>()));
        Assert.Equal(WasItSaid.Played, Files.Str(answer["clips"]![0], "verdict"));
        Assert.Equal(4.0, Files.Num(answer["clips"]![0], "expected_seconds"));
        Assert.NotNull(Files.Num(answer, "was_it_said_ms"));

        Assert.Equal(WasItSaid.AutoplayOff, Files.Str(WasItSaid.Answer(["turn-x"], "other", false), "verdict"));
        Assert.Equal(WasItSaid.Played, Files.Str(WasItSaid.Answer(["turn-x"], "", false, checkAutoplay: false), "verdict"));
        Directory.CreateDirectory(Paths.ClaudeDir);
        File.WriteAllText(Paths.MuteFile, "");
        Assert.Equal(WasItSaid.Muted, Files.Str(WasItSaid.Answer(["turn-x"], "s1", false), "verdict"));
    }

    [Fact]
    public void The_said_verb_prints_the_answer_and_refuses_no_line_id()
    {
        var now = Files.Now();
        Ledger.Admit("v1", "hello", now);
        var o = new StringWriter();
        var e = new StringWriter();
        Assert.Equal(CliDispatch.ExitOk, CliDispatch.Run(["said", "--line-id", "v1", "--no-autoplay-check", "--json"], TextReader.Null, o, e, false));
        var answer = JsonNode.Parse(o.ToString())!;
        Assert.Equal(WasItSaid.Waiting, Files.Str(answer, "verdict"));
        Assert.Equal("queued", Files.Str(answer, "line_state"));

        o = new StringWriter();
        Assert.Equal(CliDispatch.ExitOk, CliDispatch.Run(["was-it-said", "--line-id", "v1", "--no-autoplay-check", "--past-deadline"], TextReader.Null, o, e, false));
        Assert.StartsWith("never-played: ", o.ToString(), StringComparison.Ordinal);

        Assert.Equal(CliDispatch.ExitBadArg, CliDispatch.Run(["said"], TextReader.Null, new StringWriter(), new StringWriter(), false));

        // a blank line id is still asked (a turn that queued nothing): mute and autoplay are judged before the ledger
        o = new StringWriter();
        Assert.Equal(CliDispatch.ExitOk, CliDispatch.Run(["said", "--line-id", "", "--session-id", "none", "--past-deadline", "--json"], TextReader.Null, o, e, false));
        Assert.Equal(WasItSaid.AutoplayOff, Files.Str(JsonNode.Parse(o.ToString()), "verdict"));
    }
}

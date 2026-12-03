using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;

namespace AutoSpeech;

/// <summary>What auto-speech's own records hold for one line id: its ledger state and times, and its audio length.</summary>
/// <param name="LineId">The line id asked about.</param>
/// <param name="State">The ledger's state: queued, playing, done, dropped; empty when it has no record of the line.</param>
/// <param name="Reason">The ledger's reason for a dropped line.</param>
/// <param name="SynthStarted">When synthesis started (epoch seconds), or null.</param>
/// <param name="PlayingAt">When the player started it (epoch seconds), or null.</param>
/// <param name="DoneAt">When it played to its end (epoch seconds), or null.</param>
/// <param name="ExpectedSeconds">How long the line's audio is (the ledger's duration, else its history sidecar), 0 when unknown.</param>
public sealed record LineRecord(
    string LineId,
    string State,
    string Reason,
    double? SynthStarted,
    double? PlayingAt,
    double? DoneAt,
    double ExpectedSeconds)
{
    /// <summary>True once the line has left the queue for good: played to its end, or dropped.</summary>
    public bool Settled => State is "done" or "dropped";

    /// <summary>Seconds between the player starting and finishing the line; 0 when it did not finish.</summary>
    public double PlayedSeconds => PlayingAt is { } p && DoneAt is { } d ? Math.Max(0, d - p) : 0;
}

/// <summary>auto-speech's answer to "was it said": one verdict, why in plain words, and the seconds it played.</summary>
public sealed record SaidVerdict(string Verdict, string Why, double PlayedSeconds)
{
    public bool Played => Verdict == WasItSaid.Played;
}

/// <summary>
/// The one owner of "was it said" (his Go of 2026-12-02, prompt:6c35eb7de432: "auto-speech owns was it said: yes").
/// Reads auto-speech's own records (the line ledger, the history sidecars, the global mute file, the autoplay enrollment)
/// and gives one verdict over a line's clips, in order: the Desk and any other caller ask this instead of reading
/// lines.json and inferring the state machine themselves.
/// </summary>
public static class WasItSaid
{
    public const string Played = "played";
    public const string Waiting = "waiting";
    public const string Muted = "muted";
    public const string AutoplayOff = "autoplay-off";
    public const string SynthFailed = "synth-failed";
    public const string CutOff = "cut-off";
    public const string NeverPlayed = "never-played";
    public const string DeviceGone = "device-gone";
    public const string SetAside = "set-aside";

    /// <summary>Every verdict this class can give, in the order a reader meets them.</summary>
    public static readonly string[] Verdicts = [Played, Waiting, Muted, AutoplayOff, SynthFailed, CutOff, NeverPlayed, DeviceGone, SetAside];

    /// <summary>The ledger's record of a line id, with its audio length; an empty state when the ledger has none.</summary>
    public static LineRecord Read(string lineId)
    {
        var rec = string.IsNullOrEmpty(lineId) ? null : Ledger.Get(lineId);
        if (rec is null) return new(lineId ?? "", "", "", null, null, null, 0);
        var durationMs = Files.Num(rec, "duration_ms") ?? 0;
        var expected = durationMs > 0 ? durationMs / 1000.0 : SidecarSeconds(lineId!);
        return new(lineId!, Files.Str(rec, "state") ?? "", Files.Str(rec, "reason") ?? "",
            Files.Num(rec, "synth_started"), Files.Num(rec, "playing_at"), Files.Num(rec, "done_at"), expected);
    }

    /// <summary>The line's length from its history sidecar (newest first), 0 when there is none.</summary>
    static double SidecarSeconds(string lineId)
    {
        if (!Directory.Exists(Paths.HistoryDir)) return 0;
        foreach (var file in Directory.EnumerateFiles(Paths.HistoryDir, "*.json").OrderByDescending(static f => f, StringComparer.Ordinal).Take(200))
        {
            var s = Files.ReadJson(file);
            if (Files.Str(s, "line_id") == lineId && Files.Num(s, "duration_seconds") is { } d) return d;
        }
        return 0;
    }

    /// <summary>
    /// The clips of a line together, as one record: the first clip still queued or playing (or not yet recorded) comes
    /// first, since the line is still being said; else the first dropped clip; when every clip is done, done, with the
    /// time each clip played added up (the pauses between clips are not playing) against their lengths added up.
    /// </summary>
    public static LineRecord Combine(IReadOnlyList<LineRecord> clips)
    {
        ArgumentNullException.ThrowIfNull(clips);
        if (clips.Count == 0) throw new ArgumentException("a line has at least one clip", nameof(clips));
        if (clips.Count == 1) return clips[0];
        var first = clips.FirstOrDefault(static c => !c.Settled) ?? clips.FirstOrDefault(static c => c.State == "dropped");
        if (first is not null) return first;
        var start = clips[0].PlayingAt ?? 0;
        var expected = clips.All(static c => c.ExpectedSeconds > 0) ? clips.Sum(static c => c.ExpectedSeconds) : 0;
        return clips[0] with { PlayingAt = start, DoneAt = start + clips.Sum(static c => c.PlayedSeconds), ExpectedSeconds = expected };
    }

    /// <summary>Judges one line (or its clips combined) from auto-speech's records.</summary>
    /// <param name="muted">The global mute is on.</param>
    /// <param name="autoplayOn">Autoplay is on for the asking session.</param>
    /// <param name="r">The line's record.</param>
    /// <param name="pastDeadline">The caller has stopped waiting for the line to settle.</param>
    public static SaidVerdict Judge(bool muted, bool autoplayOn, LineRecord r, bool pastDeadline)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (muted) return new(Muted, "speech is muted for every session (the file ~/.claude/auto-speech.disabled exists), so nothing was said", 0);
        if (!autoplayOn) return new(AutoplayOff, "autoplay is off for this session (auto-speech autoplay on turns it on), so the turn was not said", 0);
        var reason = (r.Reason ?? "").Trim();
        switch (r.State)
        {
            case "done":
                // done is written only once the line played to its end (a stop or an interrupt settles it as dropped), so
                // a done line is played even when its clock time is short of its length (he skipped ahead)
                var played = r.PlayedSeconds;
                return new(Played, r.ExpectedSeconds > 0
                    ? $"played to its end: {Secs(played)} of {Secs(r.ExpectedSeconds)}"
                    : $"played to its end in {Secs(played)}", played);
            case "dropped":
                return Dropped(reason, r);
            case "queued" or "playing" when !pastDeadline:
                return new(Waiting, $"the line is {r.State}", 0);
            case "queued":
                return r.SynthStarted is null
                    ? new(NeverPlayed, "the line was still waiting in auto-speech's queue when the caller stopped waiting", 0)
                    : new(SynthFailed, "the line was still being made into audio when the caller stopped waiting", 0);
            case "playing":
                return new(CutOff, "the line was still playing long after its length; the player looks stuck", 0);
            default:
                return pastDeadline
                    ? new(NeverPlayed, "auto-speech has no record of the line: the speech service did not take it", 0)
                    : new(Waiting, "auto-speech has not recorded the line yet", 0);
        }
    }

    static SaidVerdict Dropped(string reason, LineRecord r)
    {
        var said = reason.Length > 0 ? reason : "no reason given";
        if (reason.Contains("device", StringComparison.OrdinalIgnoreCase) || reason.Contains("output", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("sink", StringComparison.OrdinalIgnoreCase) || reason.Contains("audio unit", StringComparison.OrdinalIgnoreCase))
            return new(DeviceGone, $"the sound output was not there to play it (auto-speech: {said})", 0);
        if (reason.Contains("meeting", StringComparison.OrdinalIgnoreCase) || reason.Contains("yield", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("held", StringComparison.OrdinalIgnoreCase) || reason.Contains("another app", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("set aside", StringComparison.OrdinalIgnoreCase))
            return new(SetAside, $"it was set aside while another app played sound and is on auto-speech's missed list (auto-speech: {said})", 0);
        if (r.PlayingAt is not null) return new(CutOff, $"it started playing and was cut off (auto-speech: {said})", 0);
        return r.SynthStarted is not null && reason.StartsWith("failed", StringComparison.OrdinalIgnoreCase)
            ? new(SynthFailed, $"the voice could not make the audio (auto-speech: {said})", 0)
            : new(NeverPlayed, $"it was dropped before it played (auto-speech: {said})", 0);
    }

    static string Secs(double seconds) => $"{seconds.ToString("0.#", CultureInfo.InvariantCulture)} s";

    /// <summary>Autoplay is on for a session: its enrollment marker exists (a session with no id is never enrolled).</summary>
    public static bool AutoplayOn(string? sessionId) => ConfigCommands.IsEnrolled(sessionId);

    /// <summary>
    /// The whole answer for a line's clips, in order: the verdict over them all, each clip's own state and verdict, the
    /// clips not played to their end (what one repair may say again), and how long the answer took (wasItSaidMs).
    /// </summary>
    /// <param name="lineIds">The line ids of the line's clips, in order; at least one.</param>
    /// <param name="sessionId">The session that asks, for its autoplay; null or empty when autoplay is not in question.</param>
    /// <param name="pastDeadline">The caller has stopped waiting for the line to settle.</param>
    /// <param name="checkAutoplay">False when the caller does not hold autoplay against the line (a line said for him, not a session's turn).</param>
    public static JsonObject Answer(IReadOnlyList<string> lineIds, string? sessionId, bool pastDeadline, bool checkAutoplay = true)
    {
        ArgumentNullException.ThrowIfNull(lineIds);
        if (lineIds.Count == 0) throw new ArgumentException("ask about at least one line id", nameof(lineIds));
        var clock = Stopwatch.StartNew();
        var muted = Paths.Muted;
        var autoplay = !checkAutoplay || AutoplayOn(sessionId);
        var clips = lineIds.Select(Read).ToList();
        var combined = Combine(clips);
        var verdict = Judge(muted, autoplay, combined, pastDeadline);
        var clipsJson = new JsonArray();
        var unplayed = new JsonArray();
        foreach (var c in clips)
        {
            // each clip judged on its own as if past the deadline: only a clip played to its end counts as heard
            var own = Judge(false, true, c, pastDeadline: true);
            clipsJson.Add((JsonNode)new JsonObject
            {
                ["line_id"] = c.LineId,
                ["state"] = c.State,
                ["reason"] = c.Reason,
                ["verdict"] = own.Verdict,
                ["played_seconds"] = Math.Round(c.PlayedSeconds, 3),
                ["expected_seconds"] = Math.Round(c.ExpectedSeconds, 3),
            });
            // a JsonValue made here, not JsonArray.Add<T>: the generic Add asks the serializer for metadata NativeAOT trims away
            if (!own.Played) unplayed.Add((JsonNode)JsonValue.Create(c.LineId));
        }
        return new JsonObject
        {
            ["source"] = "auto-speech",
            ["line_id"] = lineIds[0],
            ["verdict"] = verdict.Verdict,
            ["why"] = verdict.Why,
            ["played_seconds"] = Math.Round(verdict.PlayedSeconds, 3),
            ["expected_seconds"] = Math.Round(combined.ExpectedSeconds, 3),
            ["line_state"] = combined.State,
            ["settled"] = clips.All(static c => c.Settled),
            ["muted"] = muted,
            ["autoplay_on"] = autoplay,
            ["past_deadline"] = pastDeadline,
            ["clip_count"] = clips.Count,
            ["clips"] = clipsJson,
            ["unplayed"] = unplayed,
            ["was_it_said_ms"] = Math.Round(clock.Elapsed.TotalMilliseconds, 2),
        };
    }

    public const string Usage = """
        usage: auto-speech said --line-id ID [--line-id ID2 ...] [--session-id ID] [--past-deadline] [--no-autoplay-check] [--json]

        Was it said: auto-speech's own verdict on a line and its clips, read from its records (ledger, history,
        mute, autoplay). Verdicts: played, waiting, muted, autoplay-off, synth-failed, cut-off, never-played,
        device-gone, set-aside. Needs no daemon. --json prints the whole answer; otherwise one line: verdict, why.
        """;

    /// <summary>The <c>said</c> verb (alias <c>was-it-said</c>).</summary>
    public static int Cli(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var ids = new List<string>();
        string? session = null;
        bool late = false, json = false, checkAutoplay = true;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--line-id" when i + 1 < args.Length: ids.Add(args[++i]); break;
                case "--session-id" when i + 1 < args.Length: session = args[++i]; break;
                case "--past-deadline": late = true; break;
                case "--no-autoplay-check": checkAutoplay = false; break;
                case "--json": json = true; break;
                case "-h" or "--help": stdout.Write(Usage); return CliDispatch.ExitOk;
                default:
                    stderr.Write(Usage);
                    stderr.WriteLine($"auto-speech said: unknown argument '{args[i]}'");
                    return CliDispatch.ExitBadArg;
            }
        }
        // a blank id is kept: a turn that queued nothing (muted, autoplay off) is still asked, and mute and autoplay are
        // judged before the ledger
        ids = [.. ids.Select(static s => s.Trim())];
        if (ids.Count == 0)
        {
            stderr.Write(Usage);
            stderr.WriteLine("auto-speech said: give at least one --line-id");
            return CliDispatch.ExitBadArg;
        }
        var answer = Answer(ids, session, late, checkAutoplay);
        stdout.WriteLine(json ? Files.ToJson(answer) : $"{Files.Str(answer, "verdict")}: {Files.Str(answer, "why")}");
        return CliDispatch.ExitOk;
    }
}

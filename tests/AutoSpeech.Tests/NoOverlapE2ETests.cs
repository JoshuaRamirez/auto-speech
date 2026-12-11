namespace AutoSpeech.Tests;

/// <summary>Never two lines at once: two speak requests at different priorities, sent together or about a
/// second apart, play one after the other. Judged from the ledger's playing_at and done_at, against the
/// null sink at real speed.</summary>
[Trait("Category", "E2E")]
public sealed class NoOverlapE2ETests
{
    /// <summary>Time between two lines' playback that still counts as "one after the other".</summary>
    const double OverlapToleranceSeconds = 0.05;

    const string Text = "This no overlap test line runs for a couple of seconds, start to finish.";

    [Theory]
    [InlineData(Wire.TurnAutoplay, Wire.DirectSpeak, 0)]
    [InlineData(Wire.TurnAutoplay, Wire.DirectSpeak, 1000)]
    [InlineData(Wire.DirectSpeak, Wire.TurnAutoplay, 0)]
    [InlineData(Wire.DirectSpeak, Wire.TurnAutoplay, 1000)]
    public void Two_lines_at_different_priorities_never_play_at_the_same_time(int firstPriority, int secondPriority, int gapMs)
    {
        using var d = new E2EDaemonHarness();
        var first = E2E.NewLineId($"first-p{firstPriority}");
        var second = E2E.NewLineId($"second-p{secondPriority}");

        d.SpeakQueued($"First. {Text}", firstPriority, "S1", first);
        if (gapMs > 0) Thread.Sleep(gapMs);
        d.SpeakQueued($"Second. {Text}", secondPriority, "S2", second);

        foreach (var id in new[] { first, second })
        {
            var st = d.WaitSettled(id);
            Assert.Equal(Wire.Done, Files.Str(st, Wire.State));
        }

        var lines = new[] { first, second }
            .Select(id => d.LedgerLine(id) ?? throw new Xunit.Sdk.XunitException($"{id} missing from the ledger"))
            .ToList();
        foreach (var rec in lines)
        {
            Assert.NotEqual(true, Files.Bool(rec, Wire.CutShortField));
            Assert.True((Files.Num(rec, Wire.Retries) ?? 0) == 0, $"a non-alarm line was pre-empted: {rec.ToJsonString()}");
        }
        AssertNoOverlap(lines);
    }

    /// <summary>Each line started only after the one before it (by start time) was done.</summary>
    internal static void AssertNoOverlap(IEnumerable<System.Text.Json.Nodes.JsonObject> ledgerLines)
    {
        var byStart = ledgerLines.OrderBy(r => Files.Num(r, Wire.PlayingAt)).ToList();
        for (var i = 1; i < byStart.Count; i++)
        {
            var prevDone = Files.Num(byStart[i - 1], Wire.DoneAt) ?? double.NaN;
            var nextStart = Files.Num(byStart[i], Wire.PlayingAt) ?? double.NaN;
            Assert.True(nextStart >= prevDone - OverlapToleranceSeconds,
                $"{Files.Str(byStart[i], Wire.LineId)} started at {nextStart} before {Files.Str(byStart[i - 1], Wire.LineId)} finished at {prevDone}");
        }
    }
}

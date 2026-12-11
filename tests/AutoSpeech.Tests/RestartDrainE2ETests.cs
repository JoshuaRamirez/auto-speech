using System.Diagnostics;

namespace AutoSpeech.Tests;

/// <summary>A daemon restart never cuts a line silently, and never loses or misreports one (task:auto-speech-restart-drain,
/// 11 Dec 2026: an install restarted the live daemon mid-line, the old daemon logged nothing on the way down, and the
/// new one wrote the line off as dropped, heard 0 ms, not cut short). Every daemon here is a private test instance on
/// the null sink; the second daemon of each test runs on the first one's folders.</summary>
[Trait("Category", "E2E")]
public sealed class RestartDrainE2ETests
{
    const string CutText =
        "This restart test line runs for several seconds, so the daemon can be stopped while it is in the middle " +
        "of it, and the next daemon can play it again from the start.";

    const string QueuedText = "A restart test line that waited in the queue.";

    [Fact]
    public void Sigterm_while_a_line_plays_keeps_it_cut_short_and_the_next_daemon_plays_all_three()
    {
        using var first = new E2EDaemonHarness();
        var cut = E2E.NewLineId("term-cut");
        var q1 = E2E.NewLineId("term-q1");
        var q2 = E2E.NewLineId("term-q2");
        first.SpeakQueued(CutText, Wire.DirectSpeak, "S1", cut);
        first.WaitStatus(cut, s => Files.Str(s, Wire.State) == Wire.PlayingState && (Files.Num(s, Wire.HeardMs) ?? 0) >= 1500,
            "to be 1.5 s in", E2E.StartTimeout);
        first.SpeakQueued($"First. {QueuedText}", Wire.DirectSpeak, "S2", q1);
        first.SpeakQueued($"Second. {QueuedText}", Wire.DirectSpeak, "S2", q2);
        // A full collection with finalizers, as hours of running gave the live daemon: anything the daemon holds
        // only weakly (the 11 Dec cause: a SIGTERM registration nobody kept a reference to) is gone after it.
        Assert.Equal("ok", Files.Str(first.Must(new System.Text.Json.Nodes.JsonObject { [Wire.Action] = "collect" }), Wire.ReplyStatus));

        first.Signal("TERM");
        Assert.True(first.WaitExit(TimeSpan.FromSeconds(10)), "the daemon did not exit within 10 s of SIGTERM");
        Assert.Contains("daemon stopping", first.LogText());

        var stopped = first.LedgerLine(cut);
        Assert.NotNull(stopped);
        Assert.Equal(true, Files.Bool(stopped, Wire.CutShortField));
        Assert.True((Files.Num(stopped, Wire.HeardMs) ?? 0) >= 1000, $"heard_ms not kept at the stop: {stopped!.ToJsonString()}");
        foreach (var id in new[] { cut, q1, q2 })
            Assert.Equal(Wire.Queued, Files.Str(first.LedgerLine(id), Wire.State));

        using var second = new E2EDaemonHarness(sameFoldersAs: first);
        var ids = second.QueuedIds(second.Queue());
        foreach (var id in new[] { cut, q1, q2 })
            Assert.Contains(id, ids);
        var rec = second.LedgerLine(cut);
        Assert.NotNull(rec);
        Assert.Equal(true, Files.Bool(rec, Wire.CutShortField));
        Assert.True((Files.Num(rec, Wire.HeardMs) ?? 0) > 0, $"cut line heard_ms lost by the next daemon: {rec!.ToJsonString()}");
        Assert.True((Files.Num(rec, Wire.Retries) ?? 0) >= 1, $"cut line not recorded as re-queued: {rec.ToJsonString()}");

        foreach (var id in new[] { cut, q1, q2 })
            Assert.Equal(Wire.Done, Files.Str(second.WaitSettled(id), Wire.State));
        var replay = second.LedgerLine(cut)!;
        Assert.True((Files.Num(replay, Wire.HeardMs) ?? 0) + QueueConcurrencyE2ETests.NoCutoffToleranceMs >= (Files.Num(replay, Wire.DurationMs) ?? double.MaxValue),
            $"cut line was not played again from the start: {replay.ToJsonString()}");
        // The cut line went first, as a pre-empted line does.
        Assert.True(Files.Num(replay, Wire.PlayingAt) <= Files.Num(second.LedgerLine(q1), Wire.PlayingAt),
            "the cut line did not play before the lines that were waiting behind it");
    }

    [Fact]
    public void Sigkill_while_a_line_plays_reports_it_cut_short_and_set_aside_and_requeues_the_rest()
    {
        using var first = new E2EDaemonHarness();
        var cut = E2E.NewLineId("kill-cut");
        var q1 = E2E.NewLineId("kill-q1");
        var q2 = E2E.NewLineId("kill-q2");
        first.SpeakQueued(CutText, Wire.DirectSpeak, "S1", cut);
        first.WaitStatus(cut, s => Files.Str(s, Wire.State) == Wire.PlayingState && (Files.Num(s, Wire.HeardMs) ?? 0) >= 2500,
            "to be 2.5 s in", E2E.StartTimeout);
        first.SpeakQueued($"First. {QueuedText}", Wire.DirectSpeak, "S2", q1);
        first.SpeakQueued($"Second. {QueuedText}", Wire.DirectSpeak, "S2", q2);
        Thread.Sleep(600);

        first.Signal("KILL");
        Assert.True(first.WaitExit(TimeSpan.FromSeconds(10)), "the daemon did not exit after SIGKILL");

        using var second = new E2EDaemonHarness(sameFoldersAs: first);
        var rec = second.LedgerLine(cut);
        Assert.NotNull(rec);
        Assert.Equal(true, Files.Bool(rec, Wire.CutShortField));
        Assert.True((Files.Num(rec, Wire.HeardMs) ?? 0) >= 1000, $"cut line heard_ms not the best known position: {rec!.ToJsonString()}");
        Assert.True(second.MissedLines().Any(m => Files.Str(m, Wire.MissedLineId) == cut),
            $"cut line not set aside as missed: {E2E.Describe(second.MissedLines())}");

        foreach (var id in new[] { q1, q2 })
            Assert.Equal(Wire.Done, Files.Str(second.WaitSettled(id), Wire.State));
    }

    [Fact]
    public void The_installer_drain_waits_for_the_line_playing_and_the_queue()
    {
        using var d = new E2EDaemonHarness();
        var playing = E2E.NewLineId("drain-play");
        var waiting = E2E.NewLineId("drain-wait");
        d.SpeakQueued(CutText, Wire.DirectSpeak, "S1", playing);
        d.WaitStatus(playing, s => Files.Str(s, Wire.State) == Wire.PlayingState, "to start playing", E2E.StartTimeout);
        d.SpeakQueued(QueuedText, Wire.DirectSpeak, "S2", waiting);

        var (exit, output) = InstallerDrain(d, "--drain-max", "120");

        Assert.True(exit == 0, $"drain exited {exit}: {output}");
        Assert.Contains(playing, output);
        Assert.Equal(Wire.Done, Files.Str(d.Status(playing), Wire.State));
        Assert.Equal(Wire.Done, Files.Str(d.Status(waiting), Wire.State));
        Assert.Contains("drained", output);
    }

    [Fact]
    public void The_installer_drain_gives_up_at_its_cap()
    {
        using var d = new E2EDaemonHarness();
        var playing = E2E.NewLineId("drain-cap");
        d.SpeakQueued(CutText, Wire.DirectSpeak, "S1", playing);
        d.WaitStatus(playing, s => Files.Str(s, Wire.State) == Wire.PlayingState, "to start playing", E2E.StartTimeout);

        var sw = Stopwatch.StartNew();
        var (exit, output) = InstallerDrain(d, "--drain-max", "2");

        Assert.True(exit == 0, $"drain exited {exit}: {output}");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"drain ran {sw.Elapsed.TotalSeconds:0.0} s past its 2 s cap");
        Assert.Contains("gave up", output);
        Assert.Equal(Wire.PlayingState, Files.Str(d.Status(playing), Wire.State));
    }

    /// <summary>Runs setup/install_csharp.sh --drain-only against this test daemon's socket (never the live one):
    /// it only reads the daemon's status and changes nothing.</summary>
    static (int Exit, string Output) InstallerDrain(E2EDaemonHarness d, params string[] args)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AutoSpeech.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var psi = new ProcessStartInfo("/bin/bash") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(Path.Combine(dir!.FullName, "setup", "install_csharp.sh"));
        psi.ArgumentList.Add("--drain-only");
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["AUTO_SPEECH_SOCKET"] = d.SocketPath;
        using var p = Process.Start(psi)!;
        var stderr = p.StandardError.ReadToEndAsync();
        var stdout = p.StandardOutput.ReadToEnd();
        Assert.True(p.WaitForExit(TimeSpan.FromSeconds(180)), "the drain did not finish");
        return (p.ExitCode, stdout + stderr.Result);
    }
}

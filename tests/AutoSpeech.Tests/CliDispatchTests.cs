using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

[Collection("env")]
public sealed class CliDispatchTests : IDisposable
{
    const string Hash64 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    readonly CliTestEnv _env = new();

    public void Dispose() => _env.Dispose();

    sealed record Result(int Code, string Out, string Err);

    static Result Run(params string[] args) => RunWith("", true, args);

    static Result RunWith(string stdin, bool tty, params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = CliDispatch.Run(args, new StringReader(stdin), o, e, tty);
        return new Result(code, o.ToString(), e.ToString());
    }

    static string S(JsonObject req, string key) => req[key]!.GetValue<string>();

    static int I(JsonObject req, string key) => req[key]!.GetValue<int>();

    // ---- speak ----

    [Fact]
    public void Speak_Words_SendsJoinedTextAtExplicitPriority()
    {
        var r = Run("speak", "hello", "world");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        var req = Assert.Single(_env.Sent("speak"));
        Assert.Equal("hello world", S(req, "text"));
        Assert.Equal(2, I(req, "priority"));
    }

    [Fact]
    public void Speak_PipedStdin_SendsStdinText()
    {
        var r = RunWith("from the pipe", false, "speak");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.Equal("from the pipe", S(Assert.Single(_env.Sent("speak")), "text").Trim());
    }

    [Fact]
    public void Speak_NothingOnTty_ExitsInvalidInputAndSendsNothing()
    {
        var r = Run("speak");

        Assert.Equal(CliDispatch.ExitInvalidInput, r.Code);
        Assert.Empty(_env.Requests);
    }

    [Fact]
    public void Speak_EmptyPipedStdin_ExitsInvalidInput()
    {
        var r = RunWith("   \n", false, "speak");

        Assert.Equal(CliDispatch.ExitInvalidInput, r.Code);
        Assert.Empty(_env.Sent("speak"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Speak_PriorityFlag_SendsThatPriority(int priority)
    {
        var r = Run("speak", "--priority", priority.ToString(), "hi");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.Equal(priority, I(Assert.Single(_env.Sent("speak")), "priority"));
    }

    [Fact]
    public void Speak_ShortPriorityFlag_SendsThatPriority()
    {
        var r = Run("speak", "-p", "4", "hi");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.Equal(4, I(Assert.Single(_env.Sent("speak")), "priority"));
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("5")]
    public void Speak_PriorityOutsideZeroToFour_IsRefusedAndSendsNothing(string priority)
    {
        var r = Run("speak", "--priority", priority, "hi");

        Assert.NotEqual(CliDispatch.ExitOk, r.Code);
        Assert.Contains("0-4", r.Err);
        Assert.Empty(_env.Sent("speak"));
    }

    [Fact]
    public void Speak_WavWithNoWords_SendsTheFullPathAtAlarmPriority()
    {
        var dir = Directory.CreateTempSubdirectory("aswav-").FullName;
        try
        {
            var wav = Path.Combine(dir, "siren.wav");
            Wav.WriteMono(wav, new short[2400]);
            var r = Run("speak", "--priority", "0", "--wav", wav, "--line-id", "alarm-1");

            Assert.Equal(CliDispatch.ExitOk, r.Code);
            var req = Assert.Single(_env.Sent("speak"));
            Assert.Equal(Path.GetFullPath(wav), S(req, "wav"));
            Assert.Equal(0, I(req, "priority"));
            Assert.Equal("alarm-1", S(req, "line_id"));
            Assert.Equal("", S(req, "text"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Speak_WavThatDoesNotExist_ExitsInvalidInputAndSendsNothing()
    {
        var r = Run("speak", "--wav", "/nonexistent/siren.wav");

        Assert.Equal(CliDispatch.ExitInvalidInput, r.Code);
        Assert.Contains("--wav", r.Err);
        Assert.Empty(_env.Sent("speak"));
    }

    [Theory]
    [InlineData("xyz")]
    [InlineData("0123456789abcdef")]
    [InlineData("zz23456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    public void Speak_BadSourceHash_ExitsInvalidInput(string hash)
    {
        var r = Run("speak", "--source-hash", hash, "hi");

        Assert.Equal(CliDispatch.ExitInvalidInput, r.Code);
        Assert.Empty(_env.Requests);
    }

    [Fact]
    public void Speak_SourceHashWithNoText_SendsPlayCache()
    {
        var r = Run("speak", "--source-hash", Hash64);

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        var req = Assert.Single(_env.Sent("play_cache"));
        Assert.Equal(Hash64, S(req, "source_hash"));
        Assert.Empty(_env.Sent("speak"));
    }

    [Fact]
    public void Speak_UppercaseSourceHash_IsLowercased()
    {
        var r = Run("speak", "--source-hash", Hash64.ToUpperInvariant());

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.Equal(Hash64, S(Assert.Single(_env.Sent("play_cache")), "source_hash"));
    }

    [Fact]
    public void Speak_SourceHashWithText_SendsSpeakCarryingHash()
    {
        var r = Run("speak", "--source-hash", Hash64, "words");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.Equal(Hash64, S(Assert.Single(_env.Sent("speak")), "source_hash"));
    }

    [Fact]
    public void Speak_SessionIdFlag_IsSent()
    {
        Run("speak", "--session-id", "sess-flag", "hi");

        Assert.Equal("sess-flag", S(Assert.Single(_env.Sent("speak")), "session_id"));
    }

    [Fact]
    public void Speak_NoSessionFlag_FallsBackToEnvSession()
    {
        CliTestEnv.SetVar("CLAUDE_CODE_SESSION_ID", "sess-env");

        Run("speak", "hi");

        Assert.Equal("sess-env", S(Assert.Single(_env.Sent("speak")), "session_id"));
    }

    [Fact]
    public void Speak_NoSessionAnywhere_OmitsSessionId()
    {
        Run("speak", "hi");

        Assert.False(Assert.Single(_env.Sent("speak")).ContainsKey("session_id"));
    }

    [Fact]
    public void Speak_LineIdFlag_IsSent()
    {
        Run("speak", "--line-id", "line-42", "hi");

        Assert.Equal("line-42", S(Assert.Single(_env.Sent("speak")), "line_id"));
    }

    [Fact]
    public void Speak_VoiceAndSpeed_AreAccepted()
    {
        var r = Run("speak", "--voice", "Samantha", "--speed", "1.25", "hi");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.Equal("hi", S(Assert.Single(_env.Sent("speak")), "text"));
    }

    [Fact]
    public void Speak_Muted_ExitsOkAndSendsNothing()
    {
        _env.Mute();

        var r = Run("speak", "hi");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.Empty(_env.Requests);
    }

    [Fact]
    public void Speak_DaemonDown_ExitsIpcFail()
    {
        _env.ReplyWith(null);

        var r = Run("speak", "hi");

        Assert.Equal(CliDispatch.ExitIpcFail, r.Code);
    }

    [Fact]
    public void Speak_DaemonError_ExitsFailure()
    {
        _env.ReplyWith("""{"status":"error","message":"nope"}""");

        var r = Run("speak", "hi");

        Assert.Equal(CliDispatch.ExitFailure, r.Code);
    }

    // ---- seek ----

    [Fact]
    public void Seek_Plus5_SendsRelativeSeek()
    {
        var r = Run("seek", "+5");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        var req = Assert.Single(_env.Sent("seek"));
        Assert.Equal("relative", S(req, "mode"));
        Assert.Equal(5.0, req["seconds"]!.GetValue<double>());
    }

    [Fact]
    public void Seek_Minus3_SendsNegativeRelativeSeek()
    {
        Run("seek", "-3");

        var req = Assert.Single(_env.Sent("seek"));
        Assert.Equal("relative", S(req, "mode"));
        Assert.Equal(-3.0, req["seconds"]!.GetValue<double>());
    }

    [Fact]
    public void Seek_12Point5_SendsAbsoluteSeek()
    {
        Run("seek", "12.5");

        var req = Assert.Single(_env.Sent("seek"));
        Assert.Equal("absolute", S(req, "mode"));
        Assert.Equal(12.5, req["seconds"]!.GetValue<double>());
    }

    [Fact]
    public void Seek_End_SendsEndSeek()
    {
        var r = Run("seek", "end");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.Equal("end", S(Assert.Single(_env.Sent("seek")), "mode"));
    }

    [Fact]
    public void Seek_MinusZero_IsRelativeZero()
    {
        var r = Run("seek", "-0");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        var req = Assert.Single(_env.Sent("seek"));
        Assert.Equal("relative", S(req, "mode"));
        Assert.Equal(0.0, req["seconds"]!.GetValue<double>());
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("+inf")]
    [InlineData("nan")]
    public void Seek_BadTarget_ExitsBadArgAndSendsNothing(string target)
    {
        var r = Run("seek", target);

        Assert.Equal(CliDispatch.ExitBadArg, r.Code);
        Assert.Empty(_env.Requests);
    }

    [Fact]
    public void Seek_NoTarget_ExitsBadArg()
    {
        var r = Run("seek");

        Assert.Equal(CliDispatch.ExitBadArg, r.Code);
        Assert.Empty(_env.Requests);
    }

    // ---- pause / resume / restart / stop ----

    [Fact]
    public void Pause_SendsPauseAndPrintsPaused()
    {
        var r = Run("pause");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.Single(_env.Sent("pause"));
        Assert.Contains("paused", r.Out);
    }

    [Fact]
    public void Resume_WasStopped_SaysSpeechWasStopped()
    {
        _env.ReplyWith("""{"status":"ok","was_stopped":true,"set_aside":2}""");

        var r = Run("resume");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.Single(_env.Sent("resume"));
        Assert.Contains("speech was stopped", r.Out);
        Assert.Contains("2 lines", r.Out);
    }

    [Fact]
    public void Resume_NotStopped_SaysResumed()
    {
        _env.ReplyWith("""{"status":"ok","was_stopped":false}""");

        var r = Run("resume");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.Contains("resumed", r.Out);
        Assert.DoesNotContain("speech was stopped", r.Out);
    }

    [Fact]
    public void Restart_SendsRestartAndPrintsRestarted()
    {
        var r = Run("restart");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.Single(_env.Sent("restart"));
        Assert.Contains("restarted", r.Out);
    }

    [Fact]
    public void Stop_ReplyOk_SendsInterruptAndPrintsStopped()
    {
        var r = Run("stop");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.Single(_env.Sent("interrupt"));
        Assert.Contains("stopped", r.Out);
    }

    [Fact]
    public void Stop_DaemonDown_ExitsNoSession()
    {
        _env.ReplyWith(null);

        var r = Run("stop");

        Assert.Equal(CliDispatch.ExitNoSession, r.Code);
    }

    // ---- replay ----

    [Fact]
    public void Replay_OrdinalZero_ExitsInvalidInput()
    {
        var r = Run("replay", "--ordinal", "0");

        Assert.Equal(CliDispatch.ExitInvalidInput, r.Code);
        Assert.Empty(_env.Requests);
    }

    [Fact]
    public void Replay_Ordinal3_SendsReplay3()
    {
        var r = Run("replay", "--ordinal", "3");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.Equal(3, I(Assert.Single(_env.Sent("replay")), "ordinal"));
    }

    // ---- autoplay ----

    [Fact]
    public void AutoplayOn_WritesEnrollmentMarker()
    {
        var r = Run("autoplay", "on", "--session-id", "s1");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.True(File.Exists(Path.Combine(_env.Home, ".claude", "auto-speech-autoplay-enabled", "s1")));
    }

    [Fact]
    public void AutoplayOn_ClearsGlobalMute()
    {
        _env.Mute();

        Run("autoplay", "on", "--session-id", "s1");

        Assert.False(File.Exists(Path.Combine(_env.Home, ".claude", "auto-speech.disabled")));
    }

    [Fact]
    public void AutoplayOff_RemovesEnrollmentMarker()
    {
        _env.EnrollAutoplay("s1");

        var r = Run("autoplay", "off", "--session-id", "s1");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.False(File.Exists(Path.Combine(_env.Home, ".claude", "auto-speech-autoplay-enabled", "s1")));
    }

    [Fact]
    public void AutoplayStatus_NamesTheSession()
    {
        _env.EnrollAutoplay("s1");

        var r = Run("autoplay", "status", "--session-id", "s1");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.Contains("s1", r.Out);
    }

    [Fact]
    public void AutoplayModeRaw_WritesRawToml()
    {
        var r = Run("autoplay", "mode", "raw");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        var toml = File.ReadAllText(Path.Combine(_env.Home, ".config", "auto-speech", "autoplay.toml"));
        Assert.Contains("mode = \"raw\"", toml);
        Assert.Equal(("raw", "small"), ConfigCommands.AutoplayMode());
    }

    [Fact]
    public void AutoplayModeVerbatim_WritesVerbatimToml()
    {
        Run("autoplay", "mode", "verbatim");

        Assert.Equal(("verbatim", "small"), ConfigCommands.AutoplayMode());
    }

    [Fact]
    public void AutoplayModeSmall_WritesSummarySmall()
    {
        Run("autoplay", "mode", "small");

        var toml = File.ReadAllText(Path.Combine(_env.Home, ".config", "auto-speech", "autoplay.toml"));
        Assert.Contains("mode = \"summary\"", toml);
        Assert.Contains("summary_size = \"small\"", toml);
    }

    [Fact]
    public void AutoplayModeBogus_ExitsInvalidInputAndWritesNothing()
    {
        var r = Run("autoplay", "mode", "bogus");

        Assert.Equal(CliDispatch.ExitInvalidInput, r.Code);
        Assert.False(File.Exists(Path.Combine(_env.Home, ".config", "auto-speech", "autoplay.toml")));
    }

    [Fact]
    public void AutoplayMode_NoValue_PrintsDefaults()
    {
        var r = Run("autoplay", "mode");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.Contains("summary", r.Out);
    }

    [Fact]
    public void AutoplayScopeSolo_WritesSoloMarkerAndEnrolls()
    {
        var r = Run("autoplay", "scope", "solo", "--session-id", "s1");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.Equal("s1", File.ReadAllText(Path.Combine(_env.Home, ".claude", "auto-speech-autoplay-solo")).Trim());
        Assert.True(ConfigCommands.IsEnrolled("s1"));
    }

    [Fact]
    public void AutoplayScopeAll_RemovesSoloMarker()
    {
        _env.SetSolo("s1");

        var r = Run("autoplay", "scope", "all");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.False(File.Exists(Path.Combine(_env.Home, ".claude", "auto-speech-autoplay-solo")));
    }

    [Fact]
    public void Autoplay_NoAction_ExitsInvalidInput()
    {
        Assert.Equal(CliDispatch.ExitInvalidInput, Run("autoplay").Code);
    }

    // ---- narrate ----

    [Fact]
    public void NarrateOn_WritesSessionMarker()
    {
        var r = Run("narrate", "on", "--session-id", "s1");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.True(File.Exists(Path.Combine(_env.Home, ".claude", "auto-speech-narrate-sessions", "s1")));
    }

    [Fact]
    public void NarrateOff_RemovesSessionMarker()
    {
        _env.EnrollNarrate("s1");

        var r = Run("narrate", "off", "--session-id", "s1");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.False(File.Exists(Path.Combine(_env.Home, ".claude", "auto-speech-narrate-sessions", "s1")));
    }

    [Fact]
    public void NarrateStatus_ReportsEnrollment()
    {
        _env.EnrollNarrate("s1");

        var r = Run("narrate", "status", "--session-id", "s1");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.Contains("s1", r.Out);
        Assert.Contains("narrate: on", r.Out);
    }

    // ---- missed / queue ----

    [Fact]
    public void MissedAdd_SendsEveryField()
    {
        _env.ReplyWith("""{"status":"ok","id":"i1"}""");

        var r = Run("missed", "add", "--text", "you missed this", "--source", "desk", "--id", "i1",
            "--line-id", "l1", "--origin-file", "f.txt", "--session-id", "s1");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        var req = Assert.Single(_env.Sent("missed_add"));
        Assert.Equal("you missed this", S(req, "text"));
        Assert.Equal("desk", S(req, "source"));
        Assert.Equal("i1", S(req, "id"));
        Assert.Equal("l1", S(req, "line_id"));
        Assert.Equal("f.txt", S(req, "origin_file"));
        Assert.Equal("s1", S(req, "session_id"));
    }

    [Fact]
    public void MissedAdd_NoText_ExitsInvalidInput()
    {
        var r = Run("missed", "add");

        Assert.Equal(CliDispatch.ExitInvalidInput, r.Code);
        Assert.Empty(_env.Requests);
    }

    [Fact]
    public void QueueJson_PrintsItemsAsJson()
    {
        _env.ReplyWith("""{"status":"ok","items":[{"id":"a","text":"first"},{"id":"b","text":"second"}],"playing":null}""");

        var r = Run("queue", "--json");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.Single(_env.Sent("queue"));
        var items = JsonNode.Parse(r.Out)!.AsArray();
        Assert.Equal(2, items.Count);
        Assert.Equal("a", items[0]!["id"]!.GetValue<string>());
    }

    // ---- top level ----

    [Fact]
    public void Version_ExitsOkAndPrints()
    {
        var r = Run("--version");

        Assert.Equal(CliDispatch.ExitOk, r.Code);
        Assert.False(string.IsNullOrWhiteSpace(r.Out + r.Err));
    }

    [Fact]
    public void NoArgs_ExitsInvalidInput()
    {
        Assert.Equal(CliDispatch.ExitInvalidInput, Run().Code);
    }

    [Fact]
    public void UnknownVerb_ExitsInvalidInput()
    {
        var r = Run("frobnicate");

        Assert.Equal(CliDispatch.ExitInvalidInput, r.Code);
        Assert.Empty(_env.Requests);
    }
}

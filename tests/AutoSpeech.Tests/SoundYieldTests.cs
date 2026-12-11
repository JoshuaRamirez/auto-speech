using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

[Collection(FeaturesTestEnv.Collection)]
public sealed class SoundYieldTests
{
    /// <summary>FeaturesTestEnv plus the two sound-yield overrides, cleared so a value in the
    /// developer's shell never points a test at the live config or meeting flag.</summary>
    sealed class YieldEnv : IDisposable
    {
        readonly string? savedConfig = Environment.GetEnvironmentVariable(SoundYield.ConfigEnv);
        readonly string? savedMeeting = Environment.GetEnvironmentVariable(SoundYield.MeetingFileEnv);
        public FeaturesTestEnv Env { get; } = new();

        public YieldEnv()
        {
            Environment.SetEnvironmentVariable(SoundYield.ConfigEnv, null);
            Environment.SetEnvironmentVariable(SoundYield.MeetingFileEnv, null);
        }

        public string ConfigFile => Path.Combine(Env.Config, SoundYield.ConfigFileName);

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(SoundYield.ConfigEnv, savedConfig);
            Environment.SetEnvironmentVariable(SoundYield.MeetingFileEnv, savedMeeting);
            Env.Dispose();
        }
    }

    static (int Code, string Out, string Err) RunCli(params string[] args)
    {
        var oldOut = Console.Out;
        var oldErr = Console.Error;
        var o = new StringWriter();
        var e = new StringWriter();
        Console.SetOut(o);
        Console.SetError(e);
        try
        {
            var code = SoundYield.Cli(args);
            return (code, o.ToString(), e.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
        }
    }

    static JsonObject Args(string action, params string[] apps)
    {
        var o = new JsonObject { ["action"] = action };
        if (apps.Length > 0) o["apps"] = new JsonArray([.. apps.Select(a => (JsonNode?)JsonValue.Create(a))]);
        return o;
    }

    static readonly Dictionary<int, (int Ppid, string Command)> NoTable = [];

    // ---------------------------------------------------------------- command output parsing

    [Fact]
    public void ParseProcessTable_ReadsPidPpidAndCommand()
    {
        var ps = "    1     0 /sbin/launchd\n  501     1 /Applications/Music.app/Contents/MacOS/Music -psn_0\n bad line\n  777   501\n";
        var table = SoundYield.ParseProcessTable(ps);
        Assert.Equal(3, table.Count);
        Assert.Equal((0, "/sbin/launchd"), table[1]);
        Assert.Equal((1, "/Applications/Music.app/Contents/MacOS/Music -psn_0"), table[501]);
        Assert.Equal((501, ""), table[777]);
    }

    [Fact]
    public void NameOf_TakesTheExecutableBaseName()
    {
        var table = SoundYield.ParseProcessTable("  501 1 /Applications/Music.app/Contents/MacOS/Music -psn_0\n  600 1 afplay /tmp/x.wav\n  700 1\n");
        Assert.Equal("Music", SoundYield.NameOf(table, 501));
        Assert.Equal("afplay", SoundYield.NameOf(table, 600));
        Assert.Equal("", SoundYield.NameOf(table, 700));
        Assert.Equal("", SoundYield.NameOf(table, 999));
    }

    [Fact]
    public void IsOwn_SeesSelfMpvMarkerAndChildren()
    {
        var table = SoundYield.ParseProcessTable(
            "  10 1 /usr/bin/auto-speech daemon\n  11 10 /opt/homebrew/bin/mpv --x\n  20 1 /bin/zsh\n  21 20 afplay a.wav\n  30 100 child-of-me\n");
        Assert.True(SoundYield.IsOwn(100, table, 100, null));
        Assert.True(SoundYield.IsOwn(55, table, 100, 55));
        Assert.True(SoundYield.IsOwn(11, table, 100, null));
        Assert.True(SoundYield.IsOwn(30, table, 100, null));
        Assert.False(SoundYield.IsOwn(21, table, 100, null));
        Assert.False(SoundYield.IsOwn(999, table, 100, null));
    }

    [Fact]
    public void FourCC_IsBigEndianAscii() => Assert.Equal(0x676C6F62u, SoundYield.FourCC("glob"));

    // ---------------------------------------------------------------- matching and the gate

    [Fact]
    public void Matches_BundleIdPrefixLastComponentAndName()
    {
        var chromeHelper = new SoundYield.AudioProcess(1, "com.google.Chrome.helper");
        Assert.True(SoundYield.Matches(["com.google.Chrome"], chromeHelper));
        Assert.True(SoundYield.Matches(["MUSIC"], new SoundYield.AudioProcess(2, "com.apple.Music")));
        Assert.True(SoundYield.Matches(["afplay"], new SoundYield.AudioProcess(3, "", "afplay")));
        Assert.False(SoundYield.Matches(["com.google"], new SoundYield.AudioProcess(4, "com.googlex.app")));
        Assert.False(SoundYield.Matches([], chromeHelper));
        Assert.False(SoundYield.Matches(["Chrome"], new SoundYield.AudioProcess(5, "com.google.Chrome.helper")));
    }

    [Fact]
    public void Classify_PlayerHoldsUnknownDoesNotInPlayersMode()
    {
        var s = new SoundYield.Settings();
        var a = SoundYield.Classify(s,
            [new(10, "com.spotify.client", "Spotify"), new(11, "com.example.game", "Game")], NoTable, 1, null, null);
        Assert.True(a.Hold);
        Assert.Equal(SoundYield.ReasonSound, a.Reason);
        Assert.Equal("Spotify (com.spotify.client) (pid 10)", SoundYield.Label(Assert.Single(a.Blockers)));
        Assert.Equal(11, Assert.Single(a.Others).Pid);
    }

    [Fact]
    public void Classify_AnyModeHoldsForUnknown_ExceptionsDoNot()
    {
        var s = new SoundYield.Settings { HoldFor = SoundYield.HoldForAny, Exceptions = ["Game"] };
        var a = SoundYield.Classify(s,
            [new(11, "com.example.game"), new(12, "com.example.other")], NoTable, 1, null, null);
        Assert.Equal(11, Assert.Single(a.Excepted).Pid);
        Assert.Equal(12, Assert.Single(a.Blockers).Pid);
    }

    [Fact]
    public void DaemonYieldCheck_AssessesOnceAndNeverForksPs()
    {
        using var env = new YieldEnv();
        var assessed = SoundYield.Assessments;
        var forks = SoundYield.PsForks;
        var (holders, inMeeting) = Daemon.YieldCheck();
        Assert.Equal(assessed + 1, SoundYield.Assessments);
        Assert.Equal(forks, SoundYield.PsForks);
        Assert.NotNull(holders);
        if (inMeeting) Assert.NotEmpty(holders);
        var t = SoundYield.Telemetry();
        Assert.Equal(SoundYield.Assessments, (long)t["assessments"]!);
        Assert.Equal(SoundYield.PsForks, (long)t["ps_forks"]!);
        Assert.True((double)t["assess_last_ms"]! >= 0);
    }

    [Fact]
    public void Holders_ReadsOneAssessmentWithoutAssessingAgain()
    {
        var s = new SoundYield.Settings { Players = ["com.spotify.client"] };
        var a = SoundYield.Classify(s, [new(9, "com.spotify.client", "Spotify")], NoTable, 1, null, null);
        var assessed = SoundYield.Assessments;
        Assert.Equal(["Spotify (com.spotify.client) (pid 9)"], SoundYield.Holders(a));
        Assert.False(a.InMeeting);
        Assert.Equal(assessed, SoundYield.Assessments);
        var meeting = SoundYield.Classify(s, [new(5, "us.zoom.xos", "zoom", true, true)], NoTable, 1, null, null);
        Assert.True(meeting.InMeeting);
        Assert.Equal(["zoom (us.zoom.xos) (pid 5)"], SoundYield.Holders(meeting));
    }

    [Fact]
    public void ProcessTableFor_ReadsParentsNativelyWithoutPs()
    {
        if (!OperatingSystem.IsMacOS()) return;
        using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sleep", "5") { UseShellExecute = false })!;
        try
        {
            var forks = SoundYield.PsForks;
            var lookups = SoundYield.ProcessLookups;
            var table = SoundYield.ProcessTableFor([child.Id]);
            Assert.Equal(forks, SoundYield.PsForks);
            Assert.True(SoundYield.ProcessLookups > lookups);
            Assert.Equal(Environment.ProcessId, table[child.Id].Ppid);
            Assert.Equal("/bin/sleep", table[child.Id].Command);
            Assert.Equal("sleep", SoundYield.NameOf(table, child.Id));
            // Its ancestors are read too, so IsOwn can walk up: the child's parent is this process.
            Assert.True(table.ContainsKey(Environment.ProcessId));
            Assert.True(SoundYield.IsOwn(child.Id, table, Environment.ProcessId, null));
            // A pid that does not exist gives no row and no error.
            Assert.Empty(SoundYield.ProcessTableFor([int.MaxValue - 7]));
        }
        finally
        {
            child.Kill();
        }
    }

    [Fact]
    public void Classify_ExceptionsWinOverChromesAlwaysHold()
    {
        // On the exception list: Chrome's sound does not hold.
        var excepted = new SoundYield.Settings { Exceptions = ["com.google.Chrome"], Players = [] };
        var a = SoundYield.Classify(excepted, [new(7, "com.google.Chrome.helper")], NoTable, 1, null, null);
        Assert.False(a.Hold);
        Assert.Single(a.Excepted);
        Assert.Empty(a.Blockers);

        // Not on it: Chrome still always holds, even off the players list.
        var notExcepted = new SoundYield.Settings { Exceptions = [], Players = [] };
        var b = SoundYield.Classify(notExcepted, [new(7, "com.google.Chrome.helper")], NoTable, 1, null, null);
        Assert.True(b.Hold);
        Assert.Equal(SoundYield.ReasonSound, b.Reason);
        Assert.Single(b.Blockers);
    }

    [Fact]
    public void Classify_ChromeUsingTheMicIsNeverAMeeting()
    {
        // His words, 10 Dec 2026: "no: Chrome using the mic does not count as a meeting".
        Assert.DoesNotContain(SoundYield.DefaultMeetingApps, a => a.StartsWith("com.google.Chrome", StringComparison.Ordinal));

        // With the microphone and sound, and on his exception list: no meeting, no hold, speech plays.
        var excepted = new SoundYield.Settings { Exceptions = ["com.google.Chrome"] };
        var a = SoundYield.Classify(excepted,
            [new(7, "com.google.Chrome.helper", "Google Chrome Helper", RunningOutput: true, RunningInput: true)], NoTable, 1, null, null);
        Assert.False(a.InMeeting);
        Assert.False(a.Hold);
        Assert.Single(a.Excepted);

        // The microphone alone (dictation, a voice chat): only the mic, nothing holds.
        var micOnly = SoundYield.Classify(new SoundYield.Settings(),
            [new(7, "com.google.Chrome.helper", "Google Chrome Helper", RunningOutput: false, RunningInput: true)], NoTable, 1, null, null);
        Assert.False(micOnly.Hold);
        Assert.Single(micOnly.Mic);

        // Zoom's own app with the microphone is still a meeting.
        Assert.True(SoundYield.Classify(new SoundYield.Settings(), [new(5, "us.zoom.xos", "zoom", true, true)], NoTable, 1, null, null).InMeeting);
    }

    [Fact]
    public void Chrome_in_a_saved_meeting_apps_list_is_left_out()
    {
        // A file saved by an earlier build wrote the whole default list, Chrome included.
        var section = new Dictionary<string, object>
        {
            ["meeting_apps"] = new List<string> { "us.zoom.xos", "com.google.Chrome", "com.google.Chrome.helper" },
        };
        var s = SoundYield.FromSection(section);
        Assert.Equal(["us.zoom.xos"], s.MeetingApps);
        Assert.Contains(s.Problems, p => p.Contains("Chrome is left out", StringComparison.Ordinal));
        var a = SoundYield.Classify(s,
            [new(7, "com.google.Chrome.helper", "Google Chrome Helper", RunningOutput: false, RunningInput: true)], NoTable, 1, null, null);
        Assert.False(a.InMeeting);
    }

    [Fact]
    public void MeetingSites_from_the_earlier_build_is_reported_as_gone()
    {
        var s = SoundYield.FromSection(new Dictionary<string, object> { ["meeting_sites"] = new List<string> { "meet.google.com" } });
        Assert.Contains(s.Problems, p => p.Contains("meeting_sites is gone", StringComparison.Ordinal));
        Assert.DoesNotContain("meeting_sites", SoundYield.ToToml(s));
    }

    [Fact]
    public void Classify_MeetingAppWithMicIsMeeting_OtherMicIsNot()
    {
        var s = new SoundYield.Settings();
        var a = SoundYield.Classify(s,
            [new(5, "us.zoom.xos", "zoom", true, true), new(6, "com.crowntalk", "CrownTalk", false, true)], NoTable, 1, null, null);
        Assert.True(a.InMeeting);
        Assert.Single(a.Meeting);
        Assert.Equal(6, Assert.Single(a.Mic).Pid);

        var off = SoundYield.Classify(s with { MeetingHold = false }, [new(5, "us.zoom.xos", "zoom", true, true)], NoTable, 1, null, null);
        Assert.Equal(SoundYield.ReasonSound, off.Reason);
    }

    [Fact]
    public void Classify_OwnPlaybackNeverHolds_NameFilledFromTable()
    {
        var table = SoundYield.ParseProcessTable("  40 1 /opt/homebrew/bin/mpv --no-video\n");
        var a = SoundYield.Classify(new SoundYield.Settings(), [new(40)], table, 1, 40, null);
        Assert.False(a.Hold);
        Assert.Equal("mpv", Assert.Single(a.Own).Name);
    }

    [Fact]
    public void Classify_ManualMeetingHoldsEvenWhenDisabled()
    {
        var manual = new SoundYield.MeetingState(2000, 1000);
        var a = SoundYield.Classify(new SoundYield.Settings { Enabled = false }, [], NoTable, 1, null, manual);
        Assert.Equal(SoundYield.ModeDisabled, a.Mode);
        Assert.True(a.InMeeting);
        Assert.Equal(["meeting mode (manual)"], SoundYield.MeetingNames(a));
        Assert.False(SoundYield.Classify(new SoundYield.Settings { Enabled = false }, [new(9, "com.apple.Music")], NoTable, 1, null, null).Hold);
    }

    [Fact]
    public void Fallback_DeviceBusyHoldsUnlessOwnMpv()
    {
        var s = new SoundYield.Settings();
        Assert.False(SoundYield.Fallback(s, false, null, "r").Hold);
        Assert.False(SoundYield.Fallback(s, true, 42, "r").Hold);
        var busy = SoundYield.Fallback(s, true, null, "r");
        Assert.True(busy.Hold);
        Assert.Contains("cannot apply in device fallback", busy.Note);
        Assert.Contains("detection: default output device only", SoundYield.FormatAssessment(busy, 0));
    }

    // ---------------------------------------------------------------- max-hold guard

    [Fact]
    public void HoldExpired_NeverPastTheConfiguredMaximum()
    {
        var s = new SoundYield.Settings { MaxWaitSeconds = 30 };
        Assert.False(SoundYield.HoldExpired(s, 29.9));
        Assert.True(SoundYield.HoldExpired(s, 30));
        Assert.True(SoundYield.HoldExpired(s with { MaxWaitSeconds = 0 }, 0));
        Assert.Equal(10, SoundYield.HoldBudget(s, 20));
        Assert.Equal(0, SoundYield.HoldBudget(s, 99));
    }

    [Fact]
    public void HoldExpired_ReadsMaxWaitFromTheSettingsFile()
    {
        using var y = new YieldEnv();
        File.WriteAllText(y.ConfigFile, "[sound_yield]\nmax_wait_seconds = 5\n");
        Assert.Equal(5, SoundYield.MaxWaitSeconds());
        Assert.False(SoundYield.HoldExpired(4));
        Assert.True(SoundYield.HoldExpired(5));
    }

    // ---------------------------------------------------------------- settings file

    [Fact]
    public void Load_MissingFileIsDefaults()
    {
        using var y = new YieldEnv();
        var s = SoundYield.Load();
        Assert.True(s.Enabled);
        Assert.Null(s.ConfigPath);
        Assert.Equal(SoundYield.DefaultPlayers, s.Players);
        Assert.Empty(s.Exceptions);
        Assert.Equal(180, s.MaxWaitSeconds);
    }

    [Fact]
    public void Load_ReadsTheLiveFileShape()
    {
        using var y = new YieldEnv();
        File.WriteAllText(y.ConfigFile,
            "[sound_yield]\nenabled = true\nhold_for = \"players\"\nplayers = [\"com.apple.Music\", \"mpv\"]\n"
            + "exceptions = [\"com.google.Chrome.helper\", \"com.google.Chrome\"]\nmax_wait_seconds = 180\npoll_seconds = 0.5\n");
        var s = SoundYield.Load();
        Assert.Equal(["com.apple.Music", "mpv"], s.Players);
        Assert.Equal(["com.google.Chrome.helper", "com.google.Chrome"], s.Exceptions);
        Assert.Equal(0.5, s.PollSeconds);
        Assert.Equal(y.ConfigFile, s.ConfigPath);
        Assert.Empty(s.Problems);
    }

    [Fact]
    public void FromSection_BadValuesFallBackAndAreReported()
    {
        var section = Toml.Parse(
            "[sound_yield]\nenabled = \"yes\"\nhold_for = \"loud\"\nmax_wait_seconds = -1\npoll_seconds = 0\n"
            + "players = true\nexceptions = [\"a\", \"A\", \"\"]\nafter_max_wait = \"drop\"\nbogus = 1\n")["sound_yield"];
        var s = SoundYield.FromSection(section, "/x");
        Assert.True(s.Enabled);
        Assert.Equal(SoundYield.HoldForPlayers, s.HoldFor);
        Assert.Equal(180, s.MaxWaitSeconds);
        Assert.Equal(0.5, s.PollSeconds);
        Assert.Equal(SoundYield.DefaultPlayers, s.Players);
        Assert.Equal(["a"], s.Exceptions);
        Assert.Contains("[sound_yield] enabled should be true or false, got 'yes'", s.Problems);
        Assert.Contains("[sound_yield] max_wait_seconds should be a number >= 0, got -1", s.Problems);
        Assert.Contains("[sound_yield] players should be a list of app names, got True", s.Problems);
        Assert.Contains("[sound_yield] exceptions entry ignored: ''", s.Problems);
        Assert.Contains("[sound_yield] unknown key 'bogus' (ignored)", s.Problems);
        Assert.Contains(s.Problems, p => p.StartsWith("[sound_yield] after_max_wait is gone", StringComparison.Ordinal));
    }

    [Fact]
    public void ToToml_RoundTripsAndMatchesPythonLayout()
    {
        var s = new SoundYield.Settings { Exceptions = ["x\"y"], MaxWaitSeconds = 90, PollSeconds = 0.25 };
        var text = SoundYield.ToToml(s);
        Assert.StartsWith("[sound_yield]\nenabled = true\nhold_for = \"players\"\nplayers = [\"com.apple.Music\", ", text);
        Assert.Contains("max_wait_seconds = 90\npoll_seconds = 0.25\nmeeting_hold = true\n", text);
        var back = SoundYield.FromSection(Toml.Parse(text)["sound_yield"]);
        Assert.Equal(s.Exceptions, back.Exceptions);
        Assert.Equal(s.Players, back.Players);
        Assert.Equal(s.MeetingApps, back.MeetingApps);
        Assert.Empty(back.Problems);
    }

    [Fact]
    public void OnOff_PersistsToTheConfigFile()
    {
        using var y = new YieldEnv();
        var (ok, text) = SoundYield.RunAction("off", []);
        Assert.True(ok);
        Assert.StartsWith("sound yield: OFF", text);
        Assert.Contains("enabled = false", File.ReadAllText(y.ConfigFile));
        Assert.False(SoundYield.Load().Enabled);
        Assert.Empty(SoundYield.WhoHolds());
        SoundYield.RunAction("ON", []);
        Assert.True(SoundYield.Load().Enabled);
    }

    // ---------------------------------------------------------------- exceptions list

    [Fact]
    public void Exceptions_AddRemoveClear()
    {
        using var y = new YieldEnv();
        var (ok, text) = SoundYield.RunAction("add", ["com.apple.Music", " Music ", "Spotify"]);
        Assert.True(ok);
        Assert.StartsWith("added: com.apple.Music, Spotify\n", text);
        Assert.Equal(["com.apple.Music", "Spotify"], SoundYield.Load().Exceptions);
        Assert.StartsWith("added: nothing new (already on the list)", SoundYield.RunAction("add", ["spotify"]).Text);

        Assert.StartsWith("removed: Spotify\n", SoundYield.RunAction("remove", ["SPOTIFY"]).Text);
        Assert.StartsWith("removed: nothing (not on the list)", SoundYield.RunAction("remove", ["Music"]).Text);
        Assert.StartsWith("exceptions cleared\n", SoundYield.RunAction("clear", []).Text);
        Assert.Empty(SoundYield.Load().Exceptions);

        Assert.Equal((false, "yield add: name at least one app (bundle id like com.apple.Music, or name like Music)"),
            SoundYield.RunAction("add", ["  "]));
    }

    // ---------------------------------------------------------------- players list

    [Fact]
    public void Players_AddRemoveReset()
    {
        using var y = new YieldEnv();
        var (_, added) = SoundYield.RunAction("player-add", ["com.example.radio", "Music"]);
        Assert.StartsWith("players added: com.example.radio\n", added);
        Assert.Contains("com.example.radio", SoundYield.Load().Players);

        var (_, removed) = SoundYield.RunAction("player-remove", ["Chrome", "radio"]);
        Assert.StartsWith("players removed: com.google.Chrome, com.example.radio\n", removed);
        Assert.DoesNotContain("com.google.Chrome", SoundYield.Load().Players);

        Assert.StartsWith("players reset to the defaults\n", SoundYield.RunAction("player-reset", []).Text);
        Assert.Equal(SoundYield.DefaultPlayers, SoundYield.Load().Players);
    }

    [Fact]
    public void HoldFor_SetsTheRule()
    {
        using var y = new YieldEnv();
        Assert.Contains("holds for: any app that plays sound", SoundYield.RunAction("hold-for", ["ANY"]).Text);
        Assert.Equal(SoundYield.HoldForAny, SoundYield.Load().HoldFor);
        Assert.Equal((false, "yield hold-for: say players or any"), SoundYield.RunAction("hold-for", ["loud"]));
    }

    // ---------------------------------------------------------------- meeting mode

    [Fact]
    public void ParseMeetingMinutes_DurationsAndLimits()
    {
        Assert.Equal(45, SoundYield.ParseMeetingMinutes(["45m"], out _));
        Assert.Equal(120, SoundYield.ParseMeetingMinutes(["2h"], out _));
        Assert.Equal(90, SoundYield.ParseMeetingMinutes(["for", "1h30m"], out _));
        Assert.Equal(90, SoundYield.ParseMeetingMinutes(["90"], out _));
        Assert.Equal(45, SoundYield.ParseMeetingMinutes(["45", "minutes"], out _));
        Assert.Null(SoundYield.ParseMeetingMinutes(["9h"], out var tooLong));
        Assert.Equal("the longest meeting mode is 8 h (say yield meeting on again later)", tooLong);
        Assert.Null(SoundYield.ParseMeetingMinutes(["0"], out var tooShort));
        Assert.Equal("a meeting lasts at least one minute", tooShort);
        Assert.Null(SoundYield.ParseMeetingMinutes(["soon"], out var bad));
        Assert.Equal("not a duration: 'soon' (say 45m, 2h or 1h30m)", bad);
    }

    [Fact]
    public void MeetingFlag_OnForOffAndExpiry()
    {
        using var y = new YieldEnv();
        var path = Path.Combine(y.Env.State, "meeting.json");
        Assert.Equal((true, "meeting mode: off"), SoundYield.RunMeetingAction([], path, 1000));
        var (ok, text) = SoundYield.RunMeetingAction(["on"], path, 1000);
        Assert.True(ok);
        Assert.Contains("(manual, 60 min left)", text);
        Assert.Equal(1000 + 3600, SoundYield.ReadMeeting(path, 1000)!.Until);
        Assert.Null(SoundYield.ReadMeeting(path, 1000 + 3600));

        Assert.Contains("(manual, 45 min left)", SoundYield.RunMeetingAction(["for", "45m"], path, 1000).Text);
        Assert.Equal("yield meeting for 45m", SoundYield.ReadMeeting(path, 1000)!.Note);
        Assert.Equal((true, "meeting mode: off (was on)"), SoundYield.RunMeetingAction(["off"], path, 1000));
        Assert.Equal((true, "meeting mode: off (it was not on)"), SoundYield.RunMeetingAction(["off"], path, 1000));
        Assert.Equal((false, "yield meeting: say status | on | off | for <duration>, not 'later'"),
            SoundYield.RunMeetingAction(["later"], path, 1000));
        Assert.Equal((false, "yield meeting status takes no other word"), SoundYield.RunMeetingAction(["status", "x"], path, 1000));
    }

    [Fact]
    public void WhoHolds_ManualMeetingHoldsWhenSoundYieldIsOff()
    {
        using var y = new YieldEnv();
        SoundYield.RunAction("off", []);
        Assert.Empty(SoundYield.WhoHolds());
        SoundYield.RunAction("meeting", ["on"]);
        Assert.Equal(["meeting mode (manual)"], SoundYield.WhoHolds());
        Assert.True(SoundYield.InMeeting());
    }

    // ---------------------------------------------------------------- MCP tool

    [Fact]
    public void Tool_EachAction()
    {
        using var y = new YieldEnv();
        var (status, statusErr) = SoundYield.Tool(Args("status"));
        Assert.False(statusErr);
        Assert.StartsWith("sound yield: ON", status);
        Assert.EndsWith("meeting mode: off", status);

        Assert.False(SoundYield.Tool(Args("off")).IsError);
        Assert.Equal("sound yield is OFF; speech would play now", SoundYield.Tool(Args("check")).Text);
        Assert.StartsWith("sound yield: ON", SoundYield.Tool(Args("on")).Text);
        Assert.StartsWith("added: Music", SoundYield.Tool(Args("add", "Music")).Text);
        Assert.StartsWith("removed: Music", SoundYield.Tool(Args("remove", "Music")).Text);
        Assert.StartsWith("exceptions cleared", SoundYield.Tool(Args("clear")).Text);
        Assert.Contains("holds for: players only", SoundYield.Tool(Args("hold-for", "players")).Text);
        Assert.StartsWith("players added: Radio", SoundYield.Tool(Args("player-add", "Radio")).Text);
        Assert.StartsWith("players removed: Radio", SoundYield.Tool(Args("player-remove", "Radio")).Text);
        Assert.StartsWith("players reset", SoundYield.Tool(Args("player-reset")).Text);
        Assert.StartsWith("meeting mode: on until", SoundYield.Tool(Args("meeting", "for", "30m")).Text);
        Assert.Equal("meeting mode: off (was on)", SoundYield.Tool(Args("meeting", "off")).Text);
    }

    [Fact]
    public void Tool_RejectsBadArguments()
    {
        using var y = new YieldEnv();
        var (text, err) = SoundYield.Tool(new JsonObject { ["action"] = "loud" });
        Assert.True(err);
        Assert.StartsWith("invalid action: 'loud' (expected status, on, off, add,", text);
        Assert.StartsWith("invalid action: None", SoundYield.Tool(new JsonObject()).Text);
        Assert.Equal(("apps must be a list of strings", true),
            SoundYield.Tool(new JsonObject { ["action"] = "add", ["apps"] = new JsonArray(1) }));
        Assert.True(SoundYield.Tool(Args("add")).IsError);
        Assert.StartsWith("added: Music", SoundYield.Tool(new JsonObject { ["action"] = "add", ["apps"] = "Music" }).Text);
    }

    // ---------------------------------------------------------------- CLI

    [Fact]
    public void Cli_ExitCodes()
    {
        using var y = new YieldEnv();
        var status = RunCli();
        Assert.Equal(0, status.Code);
        Assert.StartsWith("sound yield: ON", status.Out);

        Assert.Equal(0, RunCli("off").Code);
        Assert.Equal(0, RunCli("check").Code);
        Assert.Equal(0, RunCli("player-add", "Radio").Code);
        Assert.Equal(0, RunCli("--help").Code);

        var unknown = RunCli("loud");
        Assert.Equal(2, unknown.Code);
        Assert.StartsWith("yield: unknown action 'loud'", unknown.Err);
        Assert.Equal("", unknown.Out);

        Assert.Equal(2, RunCli("add").Code);
        Assert.Equal(2, RunCli("status", "extra").Code);
        Assert.Equal(2, RunCli("hold-for", "players", "any").Code);
        Assert.Equal(2, RunCli("meeting", "for", "9h").Code);
    }

    // ---------------------------------------------------------------- formatting helpers

    [Fact]
    public void G_And_Repr_MatchPython()
    {
        Assert.Equal("180", SoundYield.G(180));
        Assert.Equal("0.5", SoundYield.G(0.5));
        Assert.Equal("1e+06", SoundYield.G(1e6));
        Assert.Equal("'a'", SoundYield.Repr("a"));
        Assert.Equal("\"it's\"", SoundYield.Repr("it's"));
        Assert.Equal("True", SoundYield.Repr(true));
        Assert.Equal("['a', 'b']", SoundYield.Repr(new List<string> { "a", "b" }));
    }

    [Fact]
    public void FormatAssessment_ListsEveryKind()
    {
        var s = new SoundYield.Settings { Exceptions = ["Game"] };
        var a = SoundYield.Classify(s,
        [
            new(1, "com.spotify.client", "Spotify"),
            new(2, "com.example.game", "Game"),
            new(3, "com.example.other", "Other"),
        ], NoTable, 99, null, null);
        var text = SoundYield.FormatAssessment(a, 0);
        Assert.Contains("playing: Spotify (com.spotify.client) (pid 1) — holds speech", text);
        Assert.Contains("playing: Game (com.example.game) (pid 2) — on the exception list, does not hold", text);
        Assert.Contains("playing: Other (com.example.other) (pid 3) — not a meeting app nor a player, does not hold", text);
        Assert.Contains("speech would HOLD (up to 180 s, then set aside as missed)", text);
        Assert.EndsWith("detection: Core Audio process list", text);
        Assert.Equal("nothing else is playing sound; speech would play now\ndetection: Core Audio process list",
            SoundYield.FormatAssessment(SoundYield.Classify(s, [], NoTable, 99, null, null), 0));
    }
}

using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

[Collection(FeaturesTestEnv.Collection)]
public sealed class SpeakerTests
{
    const string RelaySession = "831cf767-c4e0-4ff5-9bab-fc6c89669714";
    const string ClerkSession = "aaaaaaaa-1111-2222-3333-444444444444";
    const string NoNoteSession = "ffffffff-9999-8888-7777-666666666666";

    static string AgentsDir(FeaturesTestEnv env) => Path.Combine(env.Root, "agents");

    /// <summary>speaker.toml pointing at the test's agents folder, with optional manual names.</summary>
    static void WriteConfig(FeaturesTestEnv env, bool enabled = true, double gap = 900, params (string Sid, string Name)[] names)
    {
        Environment.SetEnvironmentVariable("AUTO_SPEECH_SPEAKER_CONFIG", null);
        Directory.CreateDirectory(AgentsDir(env));
        var settings = new SpeakerAttribution.Settings(enabled, gap, AgentsDir(env),
            names.Select(n => new KeyValuePair<string, string>(n.Sid, n.Name)).ToList(), null, []);
        File.WriteAllText(Path.Combine(env.Config, "speaker.toml"), SpeakerAttribution.ToToml(settings));
    }

    static void WriteNote(FeaturesTestEnv env, string stem, string frontMatter)
    {
        Directory.CreateDirectory(AgentsDir(env));
        File.WriteAllText(Path.Combine(AgentsDir(env), stem + ".md"), "---\n" + frontMatter + "\n---\nbody\n");
    }

    static (int Code, string Out, string Err) RunCli(params string[] args)
    {
        var oldOut = Console.Out;
        var oldErr = Console.Error;
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();
        Console.SetOut(outWriter);
        Console.SetError(errWriter);
        try
        {
            var code = SpeakerAttribution.Cli(args);
            return (code, outWriter.ToString(), errWriter.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
        }
    }

    [Fact]
    public void NameOf_ConfigNameWinsOverNote()
    {
        using var env = new FeaturesTestEnv();
        WriteConfig(env, names: (RelaySession, "Relay"));
        WriteNote(env, "Master Desk", $"session: {RelaySession}\nstate: working");
        Assert.Equal("Relay", SpeakerAttribution.NameOf(RelaySession));
    }

    [Fact]
    public void NameOf_UsesNoteNameThenFileName()
    {
        using var env = new FeaturesTestEnv();
        WriteConfig(env);
        WriteNote(env, "clerk-note", $"name: \"Clerk - Desk\"\nsession: {ClerkSession}");
        WriteNote(env, "Master Desk", $"session: {RelaySession}");
        Assert.Equal("Clerk - Desk", SpeakerAttribution.NameOf(ClerkSession));
        Assert.Equal("Master Desk", SpeakerAttribution.NameOf(RelaySession));
        Assert.Equal("Master Desk", Speaker.NameOf(RelaySession));
    }

    [Fact]
    public void NameOf_NeverReadsPersonalNotes()
    {
        using var env = new FeaturesTestEnv();
        WriteConfig(env);
        WriteNote(env, "Personal - diary", $"session: {ClerkSession}");
        WriteNote(env, "other", $"session: {RelaySession}\nsection: \"[[Personal]]\"");
        WriteNote(env, "herdr", $"session: {NoNoteSession}\nherdr_session: personal");
        Assert.Null(SpeakerAttribution.NameOf(ClerkSession));
        Assert.Null(SpeakerAttribution.NameOf(RelaySession));
        Assert.Null(SpeakerAttribution.NameOf(NoNoteSession));
    }

    [Fact]
    public void NameOf_LiveNoteWinsOverClosedOne()
    {
        using var env = new FeaturesTestEnv();
        WriteConfig(env);
        WriteNote(env, "A Old Desk", $"session: {ClerkSession}\nstate: closed");
        WriteNote(env, "B New Desk", $"session: {ClerkSession}\nstate: working");
        Assert.Equal("B New Desk", SpeakerAttribution.NameOf(ClerkSession));
    }

    [Fact]
    public void NameOf_UnknownShortOrBlankSessionIsNull()
    {
        using var env = new FeaturesTestEnv();
        WriteConfig(env);
        WriteNote(env, "Short", "session: abc");
        Assert.Null(SpeakerAttribution.NameOf("abc"));
        Assert.Null(SpeakerAttribution.NameOf(NoNoteSession));
        Assert.Null(SpeakerAttribution.NameOf(null));
        Assert.Null(SpeakerAttribution.NameOf("  "));
    }

    [Fact]
    public void Prefix_FirstLineNamesTheSpeaker()
    {
        using var env = new FeaturesTestEnv();
        WriteConfig(env, names: (RelaySession, "Relay"));
        Assert.Equal("Relay here,", Speaker.Prefix(RelaySession, 1000));
    }

    [Fact]
    public void Prefix_SameSpeakerWithinGapIsNull()
    {
        using var env = new FeaturesTestEnv();
        WriteConfig(env, gap: 900, names: (RelaySession, "Relay"));
        Assert.NotNull(SpeakerAttribution.Prefix(RelaySession, 1000));
        Assert.Null(SpeakerAttribution.Prefix(RelaySession, 1500));
        Assert.Null(SpeakerAttribution.Prefix(RelaySession, 2300));
    }

    [Fact]
    public void Prefix_SameSpeakerAfterQuietGapNamesAgain()
    {
        using var env = new FeaturesTestEnv();
        WriteConfig(env, gap: 900, names: (RelaySession, "Relay"));
        Assert.NotNull(SpeakerAttribution.Prefix(RelaySession, 1000));
        Assert.Null(SpeakerAttribution.Prefix(RelaySession, 1900));
        Assert.Equal("Relay here,", SpeakerAttribution.Prefix(RelaySession, 2801));
    }

    [Fact]
    public void Prefix_SpeakerChangeNamesTheNewOne()
    {
        using var env = new FeaturesTestEnv();
        WriteConfig(env, names: [(RelaySession, "Relay"), (ClerkSession, "Clerk")]);
        Assert.Equal("Relay here,", SpeakerAttribution.Prefix(RelaySession, 1000));
        Assert.Equal("Clerk here,", SpeakerAttribution.Prefix(ClerkSession, 1001));
        Assert.Equal("Relay here,", SpeakerAttribution.Prefix(RelaySession, 1002));
    }

    [Fact]
    public void Prefix_UnknownSessionSaysAnotherDesk()
    {
        using var env = new FeaturesTestEnv();
        WriteConfig(env);
        Assert.Equal("Another desk here,", SpeakerAttribution.Prefix(NoNoteSession, 1000));
    }

    [Fact]
    public void Prefix_NoSessionIsNullAndMovesNothing()
    {
        using var env = new FeaturesTestEnv();
        WriteConfig(env, names: (RelaySession, "Relay"));
        Assert.NotNull(SpeakerAttribution.Prefix(RelaySession, 1000));
        Assert.Null(SpeakerAttribution.Prefix(null, 1001));
        Assert.Null(SpeakerAttribution.Prefix("", 1002));
        Assert.Null(SpeakerAttribution.Prefix(RelaySession, 1003));
    }

    [Fact]
    public void Prefix_OffIsNullButStillRecordsTheSpeaker()
    {
        using var env = new FeaturesTestEnv();
        WriteConfig(env, enabled: false, names: (RelaySession, "Relay"));
        Assert.Null(SpeakerAttribution.Prefix(RelaySession, 1000));
        Assert.Equal(0, RunCli("on").Code);
        Assert.Null(SpeakerAttribution.Prefix(RelaySession, 1010));
        var state = Files.ReadJson(Paths.SpeakerStateFile);
        Assert.Equal(RelaySession, Files.Str(state, "last_session_id"));
        Assert.Equal(1010, Files.Num(state, "last_spoken_at"));
    }

    [Fact]
    public void IsSelfAnnounced_KnownNameOnlyAtStart()
    {
        using var env = new FeaturesTestEnv();
        WriteConfig(env, names: (RelaySession, "Relay"));
        Assert.True(SpeakerAttribution.IsSelfAnnounced("Relay here, the build is green.", RelaySession));
        Assert.False(SpeakerAttribution.IsSelfAnnounced("I am here, finally.", RelaySession));
        Assert.False(SpeakerAttribution.IsSelfAnnounced("The build is here, Relay.", RelaySession));
    }

    [Fact]
    public void Cli_NameWhoForget()
    {
        using var env = new FeaturesTestEnv();
        WriteConfig(env);
        var named = RunCli("name", ClerkSession, "Clerk", "Desk");
        Assert.Equal(0, named.Code);
        Assert.Contains("will be named 'Clerk Desk'", named.Out);
        Assert.Equal("Clerk Desk", SpeakerAttribution.NameOf(ClerkSession));

        var who = RunCli("who", ClerkSession);
        Assert.Equal(0, who.Code);
        Assert.Contains("speaks as 'Clerk Desk'", who.Out);

        var forgot = RunCli("forget", ClerkSession);
        Assert.Equal(0, forgot.Code);
        Assert.Contains($"forgot the name for {ClerkSession}", forgot.Out);
        Assert.Null(SpeakerAttribution.NameOf(ClerkSession));

        var again = RunCli("forget", ClerkSession);
        Assert.Contains("nothing to forget", again.Out);

        var unknown = RunCli("who", ClerkSession);
        Assert.Contains("would be announced as 'Another desk'", unknown.Out);
    }

    [Fact]
    public void Cli_GapOnOffWriteTheConfigKeys()
    {
        using var env = new FeaturesTestEnv();
        WriteConfig(env, names: (RelaySession, "Relay"));
        Assert.Equal(0, RunCli("gap", "120").Code);
        Assert.Equal(0, RunCli("off").Code);
        var doc = Toml.Load(Path.Combine(env.Config, "speaker.toml"));
        Assert.Equal(120, doc.GetNumber("speaker", "quiet_gap_seconds"));
        Assert.False(doc.GetBool("speaker", "enabled"));
        Assert.Equal(AgentsDir(env), doc.GetString("speaker", "agents_dir"));
        Assert.Equal("Relay", doc.GetString("speaker.names", RelaySession));
        var status = RunCli("status");
        Assert.Contains("speaker names: off", status.Out);
        Assert.Contains("quiet gap: 2 min", status.Out);
    }

    [Fact]
    public void Cli_BadInputExitsTwo()
    {
        using var env = new FeaturesTestEnv();
        WriteConfig(env);
        Assert.Equal(2, RunCli("bogus").Code);
        Assert.Equal(2, RunCli("gap").Code);
        Assert.Equal(2, RunCli("gap", "soon").Code);
        Assert.Equal(2, RunCli("gap", "-5").Code);
        Assert.Equal(2, RunCli("name", ClerkSession).Code);
        Assert.Equal(2, RunCli("forget").Code);
        Assert.Equal(0, RunCli().Code);
    }

    [Fact]
    public void Tool_ActionsAndValidation()
    {
        using var env = new FeaturesTestEnv();
        WriteConfig(env);
        var status = SpeakerAttribution.Tool([]);
        Assert.False(status.IsError);
        Assert.Contains("speaker names: on", status.Text);

        var named = SpeakerAttribution.Tool(new JsonObject { ["action"] = "name", ["session_id"] = ClerkSession, ["name"] = "Clerk" });
        Assert.False(named.IsError);
        var who = SpeakerAttribution.Tool(new JsonObject { ["action"] = "who", ["session_id"] = ClerkSession });
        Assert.Contains("speaks as 'Clerk'", who.Text);

        var gap = SpeakerAttribution.Tool(new JsonObject { ["action"] = "gap", ["seconds"] = 60 });
        Assert.False(gap.IsError);
        Assert.Contains("quiet gap: 1 min", gap.Text);

        Assert.True(SpeakerAttribution.Tool(new JsonObject { ["action"] = "dance" }).IsError);
        Assert.True(SpeakerAttribution.Tool(new JsonObject { ["action"] = "gap", ["seconds"] = "60" }).IsError);
        Assert.True(SpeakerAttribution.Tool(new JsonObject { ["action"] = "gap" }).IsError);
        Assert.True(SpeakerAttribution.Tool(new JsonObject { ["action"] = "name", ["name"] = 5 }).IsError);
    }

    [Fact]
    public void LoadSettings_ReadsTheLiveShapeAndReportsProblems()
    {
        using var env = new FeaturesTestEnv();
        Environment.SetEnvironmentVariable("AUTO_SPEECH_SPEAKER_CONFIG", null);
        File.WriteAllText(Path.Combine(env.Config, "speaker.toml"),
            "# comment\n[speaker]\nenabled = \"yes\"\nquiet_gap_seconds = 300\nagents_dir = \"~/Agents\"\n\n[speaker.names]\n\"abc12345\" = \"Relay\"\n");
        var settings = SpeakerAttribution.LoadSettings();
        Assert.True(settings.Enabled);
        Assert.Equal(300, settings.QuietGapSeconds);
        Assert.Equal(Path.Combine(env.Home, "Agents"), SpeakerAttribution.AgentsDir(settings));
        Assert.Single(settings.Names);
        Assert.Contains(settings.Problems, p => p.Contains("enabled"));
    }
}

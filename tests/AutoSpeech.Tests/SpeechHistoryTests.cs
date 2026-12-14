using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

[Collection(FeaturesTestEnv.Collection)]
public sealed class SpeechHistoryTests
{
    /// <summary>Points the history at the test env: no stray AUTO_SPEECH_HISTORY_* override, and a
    /// speaker.toml with no notes folder of its own, so sender names come only from the line.</summary>
    static void Isolate(FeaturesTestEnv env)
    {
        Environment.SetEnvironmentVariable("AUTO_SPEECH_HISTORY_CONFIG", null);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_HISTORY_DIR", null);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_SPEAKER_CONFIG", null);
        File.WriteAllText(Path.Combine(env.Config, "speaker.toml"),
            "[speaker]\nagents_dir = " + Toml.Quote(Path.Combine(env.Root, "agents")) + "\n");
    }

    static void WriteSettings(FeaturesTestEnv env, bool enabled = true, double maxGb = 20, int keep = 200)
    {
        var settings = new SpeechHistory.Settings(enabled, maxGb, keep, false, 1.5, true, null, []);
        File.WriteAllText(Path.Combine(env.Config, "history.toml"), SpeechHistory.ToToml(settings));
    }

    /// <summary>A short silent clip: <paramref name="samples"/> at 48 kHz, 44 + 2 × samples bytes.</summary>
    static string MakeWav(FeaturesTestEnv env, string name, int samples = 2400)
    {
        var path = Path.Combine(env.Root, "src", name + ".wav");
        Wav.WriteMono(path, new short[samples]);
        return path;
    }

    static JsonObject Meta(string text, double spokenAt) => new()
    {
        ["text"] = text,
        ["session_id"] = "831cf767-c4e0-4ff5-9bab-fc6c89669714",
        ["sender"] = "Relay",
        ["priority"] = 2,
        ["spoken_at"] = spokenAt,
    };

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
            var code = SpeechHistory.Cli(args);
            return (code, outWriter.ToString(), errWriter.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
        }
    }

    static int StoredLines(FeaturesTestEnv env) =>
        Directory.Exists(Path.Combine(env.State, "history"))
            ? Directory.GetFiles(Path.Combine(env.State, "history"), "*.json").Length
            : 0;

    [Fact]
    public void Archive_OffReturnsNullAndWritesNothing()
    {
        using var env = new FeaturesTestEnv();
        Isolate(env);
        WriteSettings(env, enabled: false);
        Assert.Null(SpeechHistory.Archive(MakeWav(env, "a"), Meta("hello", 1_800_000_000)));
        Assert.Equal(0, StoredLines(env));
    }

    [Fact]
    public void Archive_WritesWavAndSidecar()
    {
        using var env = new FeaturesTestEnv();
        Isolate(env);
        var src = MakeWav(env, "a", samples: Wav.SampleRate);
        var meta = Meta("Relay [[slnc 200]] says, the build is green.", 1_800_000_000.25);
        meta["origin_file"] = "/tmp/pending/2026-10-20-150900.674-desk.txt";
        meta["line_id"] = "req-1";
        var archived = SpeechHistory.Archive(src, meta);

        Assert.NotNull(archived);
        Assert.True(File.Exists(archived));
        Assert.Equal(Path.Combine(env.State, "history"), Path.GetDirectoryName(archived));
        Assert.Equal(new FileInfo(src).Length, new FileInfo(archived).Length);
        var sidecar = Files.ReadJson(Path.ChangeExtension(archived, ".json"));
        Assert.Equal("Relay says, the build is green.", Files.Str(sidecar, "text"));
        Assert.Equal("Relay", Files.Str(sidecar!["sender"], "name"));
        Assert.Equal("explicit", Files.Str(sidecar, "priority_name"));
        Assert.Equal(1.0, Files.Num(sidecar, "duration_seconds"));
        Assert.Equal(1_800_000_000.25, Files.Num(sidecar, "spoken_at_epoch"));
        Assert.Equal("2026-10-20-150900.674-desk.txt", Files.Str(sidecar, "origin_file"));
        Assert.Equal("req-1", Files.Str(sidecar, "line_id"));
        Assert.Equal(Path.GetFileName(archived), Files.Str(sidecar, "wav"));
        Assert.Equal("estimate", Files.Str(sidecar["word_timings"], "source"));
        var words = sidecar["word_timings"]!["words"]!.AsArray();
        Assert.Equal(6, words.Count);
        Assert.Equal(1.0, Files.Num(words[^1], "end"));
        Assert.StartsWith("20270115-", Path.GetFileName(archived));
    }

    [Fact]
    public void Archive_KeepsSynthesizerTimingsAndNamesTheSenderFromTheSession()
    {
        using var env = new FeaturesTestEnv();
        Isolate(env);
        var meta = new JsonObject
        {
            ["text"] = "hi",
            ["session_id"] = "abcdefgh-session",
            ["spoken_at"] = 1_800_000_000.0,
            ["word_timings"] = new JsonArray(new JsonObject { ["w"] = "hi", ["start"] = 0.0, ["end"] = 0.1 }),
        };
        var archived = SpeechHistory.Archive(MakeWav(env, "a"), meta);
        var sidecar = Files.ReadJson(Path.ChangeExtension(archived!, ".json"));
        Assert.Equal("synthesizer", Files.Str(sidecar!["word_timings"], "source"));
        Assert.Null(Files.Str(sidecar["sender"], "name"));
        Assert.Equal("abcdefgh-session", Files.Str(sidecar["sender"], "session_id"));
    }

    [Fact]
    public void Archive_MissingWavReturnsNull()
    {
        using var env = new FeaturesTestEnv();
        Isolate(env);
        Assert.Null(SpeechHistory.Archive(Path.Combine(env.Root, "nope.wav"), Meta("x", 1_800_000_000)));
    }

    [Fact]
    public void Archive_EvictsOldestByMaxGbAndKeepsTheNewest()
    {
        using var env = new FeaturesTestEnv();
        Isolate(env);
        WriteSettings(env, maxGb: 0.000_008); // 8000 bytes: one line (4844-byte WAV + ~1 kB sidecar) fits, two never do
        var first = SpeechHistory.Archive(MakeWav(env, "a"), Meta("one", 1_800_000_000));
        var second = SpeechHistory.Archive(MakeWav(env, "b"), Meta("two", 1_800_000_010));
        Assert.False(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.Equal(1, StoredLines(env));

        WriteSettings(env, maxGb: 0.000_000_001); // smaller than any line: the newest still stays
        SpeechHistory.Evict();
        Assert.True(File.Exists(second));
        Assert.Equal(1, StoredLines(env));
    }

    [Fact]
    public void MaxGb_PrunesTheOldestAndSaysHowMany()
    {
        using var env = new FeaturesTestEnv();
        Isolate(env);
        for (var i = 0; i < 4; i++) SpeechHistory.Archive(MakeWav(env, "w" + i), Meta("line " + i, 1_800_000_000 + i));
        Assert.Equal(4, StoredLines(env));
        var result = RunCli("max-gb", "0.000008");
        Assert.Equal(0, result.Code);
        Assert.Contains("pruned the 3 oldest lines", result.Out);
        Assert.Equal(1, StoredLines(env));
        Assert.Contains("line 3", RunCli("list").Out);
        Assert.Equal(0.000008, Toml.Load(Path.Combine(env.Config, "history.toml")).GetNumber("history", "max_gb"));
    }

    [Fact]
    public void Keep_LimitsTheListButDeletesNothing()
    {
        using var env = new FeaturesTestEnv();
        Isolate(env);
        for (var i = 0; i < 3; i++) SpeechHistory.Archive(MakeWav(env, "w" + i), Meta("line " + i, 1_800_000_000 + i));
        Assert.Equal(0, RunCli("keep", "2").Code);
        SpeechHistory.Evict();
        Assert.Equal(3, StoredLines(env));

        var list = RunCli("list").Out;
        Assert.Contains("the last 2 of 3 lines, newest first", list);
        Assert.True(list.IndexOf("line 2", StringComparison.Ordinal) < list.IndexOf("line 1", StringComparison.Ordinal));
        Assert.DoesNotContain("line 0", list);
        Assert.Contains("Relay (timings estimated)", list);

        Assert.Contains("the last 3 of 3 lines", RunCli("list", "--limit", "5").Out);
    }

    [Fact]
    public void Evict_RemovesOldLeftoversButNotFreshOnes()
    {
        using var env = new FeaturesTestEnv();
        Isolate(env);
        var dir = Path.Combine(env.State, "history");
        Directory.CreateDirectory(dir);
        var orphan = Path.Combine(dir, "20200101-000000-000-deadbeef.wav");
        var tmp = Path.Combine(dir, ".20200101-000000-000-deadbeef.json.tmp");
        var fresh = Path.Combine(dir, "20200101-000001-000-cafebabe.wav");
        foreach (var p in new[] { orphan, tmp, fresh }) File.WriteAllText(p, "x");
        File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddMinutes(-5));
        File.SetLastWriteTimeUtc(tmp, DateTime.UtcNow.AddMinutes(-5));
        SpeechHistory.Evict();
        Assert.False(File.Exists(orphan));
        Assert.False(File.Exists(tmp));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void List_EmptyHistorySaysSo()
    {
        using var env = new FeaturesTestEnv();
        Isolate(env);
        var result = RunCli();
        Assert.Equal(0, result.Code);
        Assert.Contains("speech history: nothing played yet", result.Out);
    }

    [Fact]
    public void Cli_SwitchesKeepTheOtherKeysAndBadInputExitsTwo()
    {
        using var env = new FeaturesTestEnv();
        Isolate(env);
        WriteSettings(env, keep: 50);
        Assert.Equal(0, RunCli("off").Code);
        Assert.Equal(0, RunCli("player-on").Code);
        var doc = Toml.Load(Path.Combine(env.Config, "history.toml"));
        Assert.False(doc.GetBool("history", "enabled"));
        Assert.True(doc.GetBool("history", "player"));
        Assert.Equal(50, doc.GetNumber("history", "keep"));
        Assert.Equal(1.5, doc.GetNumber("history", "rate"));
        Assert.True(doc.GetBool("history", "show_list"));
        var status = RunCli("status");
        Assert.Contains("speech history: off", status.Out);
        Assert.Contains("speech control: on", status.Out);

        Assert.Equal(2, RunCli("bogus").Code);
        Assert.Equal(2, RunCli("max-gb").Code);
        Assert.Equal(2, RunCli("max-gb", "0").Code);
        Assert.Equal(2, RunCli("keep").Code);
        Assert.Equal(2, RunCli("keep", "0").Code);
        Assert.Equal(2, RunCli("list", "--limit", "0").Code);
        Assert.Equal(2, RunCli("list", "--wat").Code);
    }

    [Fact]
    public void Tool_ActionsAndValidation()
    {
        using var env = new FeaturesTestEnv();
        Isolate(env);
        SpeechHistory.Archive(MakeWav(env, "a"), Meta("one", 1_800_000_000));
        SpeechHistory.Archive(MakeWav(env, "b"), Meta("two", 1_800_000_001));

        var json = SpeechHistory.Tool(new JsonObject { ["action"] = "list", ["count"] = 1, ["as_json"] = true });
        Assert.False(json.IsError);
        var parsed = JsonNode.Parse(json.Text)!;
        Assert.Equal(2, Files.Num(parsed, "total"));
        var lines = parsed["lines"]!.AsArray();
        Assert.Single(lines);
        Assert.Equal("two", Files.Str(lines[0], "text"));
        Assert.True(File.Exists(Files.Str(lines[0], "wav_path")));

        var keep = SpeechHistory.Tool(new JsonObject { ["action"] = "keep", ["count"] = 7 });
        Assert.False(keep.IsError);
        Assert.Contains("newest 7 lines", keep.Text);
        Assert.False(SpeechHistory.Tool(new JsonObject { ["action"] = "max-gb", ["gb"] = 10 }).IsError);
        Assert.False(SpeechHistory.Tool([]).IsError);

        Assert.True(SpeechHistory.Tool(new JsonObject { ["action"] = "erase" }).IsError);
        Assert.True(SpeechHistory.Tool(new JsonObject { ["action"] = "keep", ["count"] = 2.5 }).IsError);
        Assert.True(SpeechHistory.Tool(new JsonObject { ["action"] = "keep", ["count"] = 0 }).IsError);
        Assert.True(SpeechHistory.Tool(new JsonObject { ["action"] = "max-gb", ["gb"] = "big" }).IsError);
        Assert.True(SpeechHistory.Tool(new JsonObject { ["action"] = "max-gb", ["gb"] = -1 }).IsError);
        Assert.True(SpeechHistory.Tool(new JsonObject { ["action"] = "list", ["as_json"] = "yes" }).IsError);
    }

    [Fact]
    public void LoadSettings_BadValuesFallBackWithProblems()
    {
        using var env = new FeaturesTestEnv();
        Isolate(env);
        File.WriteAllText(Path.Combine(env.Config, "history.toml"),
            "[history]\nenabled = true\nmax_gb = -3\nkeep = 2.5\nrate = 9\n");
        var settings = SpeechHistory.LoadSettings();
        Assert.Equal(SpeechHistory.DefaultMaxGb, settings.MaxGb);
        Assert.Equal(SpeechHistory.DefaultKeep, settings.Keep);
        Assert.Equal(SpeechHistory.DefaultRate, settings.Rate);
        Assert.Equal(3, settings.Problems.Count);
    }

    [Fact]
    public void EstimateWordTimings_SpreadsWordsAndHonoursSilences()
    {
        var plain = SpeechHistory.EstimateWordTimings("One two, three. Four", 2.0);
        Assert.Equal(4, plain.Count);
        Assert.Equal(0.0, Files.Num(plain[0], "start"));
        Assert.Equal(2.0, Files.Num(plain[^1], "end"));
        for (var i = 1; i < plain.Count; i++)
            Assert.True(Files.Num(plain[i], "start") >= Files.Num(plain[i - 1], "end"));

        var silent = SpeechHistory.EstimateWordTimings("One [[slnc 500]] two", 1.5);
        Assert.Equal(2, silent.Count);
        Assert.True(Files.Num(silent[1], "start") - Files.Num(silent[0], "end") >= 0.5);

        Assert.Empty(SpeechHistory.EstimateWordTimings("", 1.0));
        Assert.Empty(SpeechHistory.EstimateWordTimings("words", 0));
    }

    [Fact]
    public void StripSayMarkupAndCleanOriginFile()
    {
        Assert.Equal("Hello there.", SpeechHistory.StripSayMarkup("[[rate 180]] Hello  [[slnc 300]] there."));
        Assert.Equal("plain", SpeechHistory.StripSayMarkup("plain"));
        Assert.Equal("x.txt", SpeechHistory.CleanOriginFile("/a/b/x.txt"));
        Assert.Equal("", SpeechHistory.CleanOriginFile(".."));
        Assert.Equal("", SpeechHistory.CleanOriginFile("bad\u0001name"));
        Assert.Equal("", SpeechHistory.CleanOriginFile(null));
    }

    [Fact]
    public void StemFor_IsUtcAndSortsInTimeOrder()
    {
        var a = SpeechHistory.StemFor(1_800_000_000.5, "aaaaaaaa");
        var b = SpeechHistory.StemFor(1_800_000_001.25, "00000000");
        Assert.Equal("20270115-080000-500-aaaaaaaa", a);
        Assert.Equal("20270115-080001-250-00000000", b);
        Assert.True(string.CompareOrdinal(a, b) < 0);
    }
}

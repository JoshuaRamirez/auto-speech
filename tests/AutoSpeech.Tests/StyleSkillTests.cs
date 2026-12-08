using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

/// <summary>style_skill / style_file: a named skill (here a stand-in, not his) shapes the end-of-turn rewrite,
/// its checker is run, and with nothing set the turn is said exactly as before.</summary>
[Collection("env")]
public sealed class StyleSkillTests : IDisposable
{
    readonly CliTestEnv _env = new();
    readonly StringWriter _err = new();
    readonly Func<string, bool> _savedStart = Hooks.StartStyled;
    readonly Func<string, string?, string?> _savedModel = StyleSkill.Model;
    readonly List<string> _jobs = [];
    readonly List<string> _prompts = [];

    public StyleSkillTests()
    {
        Hooks.StartStyled = job =>
        {
            _jobs.Add(job);
            return true;
        };
    }

    public void Dispose()
    {
        Hooks.StartStyled = _savedStart;
        StyleSkill.Model = _savedModel;
        _env.Dispose();
    }

    const string Reply = "The build passed and the tests are green.";

    static string StopPayload(string sid) =>
        new JsonObject { ["hook_event_name"] = "Stop", ["session_id"] = sid, ["last_assistant_message"] = Reply }.ToJsonString();

    /// <summary>A stand-in skill in ~/.claude/skills: its instructions carry a marker, and its checker
    /// (scripts/check_style.sh) passes only text holding the word STYLED.</summary>
    string MakeStandInSkill(string name = "stand-in-voice", string root = "")
    {
        var dir = Path.Combine(root.Length > 0 ? root : Path.Combine(_env.Home, ".claude", "skills"), name);
        Directory.CreateDirectory(Path.Combine(dir, "scripts"));
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), $"---\nname: {name}\ndescription: test voice\n---\n\n# Stand-in voice\n\nSay everything calmly. MARKER-INSTRUCTIONS\n");
        File.WriteAllText(Path.Combine(dir, "scripts", "check_style.sh"),
            "#!/bin/sh\nif grep -q STYLED \"$1\"; then echo ok; exit 0; fi\necho \"missing STYLED (args: $2 $3)\"; exit 1\n");
        return dir;
    }

    void Configure(string body)
    {
        var dir = Path.Combine(_env.Home, ".config", "auto-speech");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "autoplay.toml"), "[autoplay]\nmode = \"summary\"\nsummary_size = \"small\"\n" + body);
    }

    [Fact]
    public void NoStyleSet_StopSaysThePlainWordsAndStartsNoWorker()
    {
        Configure("");
        _env.EnrollAutoplay("s1");

        Hooks.Stop(StopPayload("s1"), _err);

        Assert.Empty(_jobs);
        var request = Assert.Single(_env.Requests);
        Assert.Equal(Reply, request["text"]?.GetValue<string>());
        Assert.Null(StyleSkill.Configured());
    }

    [Fact]
    public void StyleSkill_StopHandsTheTurnToTheWorker_WhichSaysTheStyledWordsOnTheSameLine()
    {
        MakeStandInSkill();
        Configure("style_skill = \"stand-in-voice\"\nstyle_check_args = \"--mode short-spoken\"\n");
        _env.EnrollAutoplay("s1");
        StyleSkill.Model = (prompt, _) =>
        {
            _prompts.Add(prompt);
            return "STYLED: the build passed.";
        };

        Hooks.Stop(StopPayload("s1"), _err);

        Assert.Empty(_env.Requests);
        var job = Assert.Single(_jobs);
        Hooks.StopStyled(job, _err);

        Assert.False(File.Exists(job));
        var request = Assert.Single(_env.Requests);
        Assert.Equal("STYLED: the build passed.", request["text"]?.GetValue<string>());
        Assert.Equal(Hooks.StopLineId("s1", Reply), request["line_id"]?.GetValue<string>());
        var prompt = Assert.Single(_prompts);
        Assert.Contains("MARKER-INSTRUCTIONS", prompt);
        Assert.Contains(Reply, prompt);
        Assert.DoesNotContain("description: test voice", prompt);
        Assert.Contains("checker=passed", _err.ToString());
    }

    [Fact]
    public void CheckerRejectsTheFirstRewrite_TheModelIsAskedAgainWithTheCheckersWords()
    {
        MakeStandInSkill();
        Configure("style_skill = \"stand-in-voice\"\nstyle_check_args = \"--mode short-spoken\"\n");
        StyleSkill.Model = (prompt, _) =>
        {
            _prompts.Add(prompt);
            return _prompts.Count == 1 ? "plain words" : "STYLED words";
        };
        var style = StyleSkill.Configured()!;

        var (text, passed, _) = StyleSkill.Rewrite(style, "SOURCE:\nhello\nEND SOURCE");

        Assert.Equal("STYLED words", text);
        Assert.True(passed);
        Assert.Equal(2, _prompts.Count);
        Assert.Contains("missing STYLED (args: --mode short-spoken)", _prompts[1]);
    }

    [Fact]
    public void RewriteFails_TheWorkerSaysThePlainWords()
    {
        MakeStandInSkill();
        Configure("style_skill = \"stand-in-voice\"\n");
        _env.EnrollAutoplay("s1");
        StyleSkill.Model = (_, _) => null;

        Hooks.Stop(StopPayload("s1"), _err);
        Hooks.StopStyled(Assert.Single(_jobs), _err);

        Assert.Equal(Reply, Assert.Single(_env.Requests)["text"]?.GetValue<string>());
    }

    [Fact]
    public void UnknownSkill_IsSaidOnStderrAndTheTurnIsSaidPlainAtOnce()
    {
        Configure("style_skill = \"no-such-skill-zz\"\n");
        _env.EnrollAutoplay("s1");

        Hooks.Stop(StopPayload("s1"), _err);

        Assert.Empty(_jobs);
        Assert.Equal(Reply, Assert.Single(_env.Requests)["text"]?.GetValue<string>());
        Assert.Contains("no-such-skill-zz", _err.ToString());
    }

    [Fact]
    public void RawMode_NeverRewrites()
    {
        MakeStandInSkill();
        Configure("style_skill = \"stand-in-voice\"\n");
        CliTestEnv.SetVar("AUTO_SPEECH_AUTOPLAY_MODE", "raw");
        _env.EnrollAutoplay("s1");

        Hooks.Stop(StopPayload("s1"), _err);

        Assert.Empty(_jobs);
        Assert.Single(_env.Requests);
    }

    [Fact]
    public void StyleFileAlone_IsAppliedWithNoChecker()
    {
        var file = Path.Combine(_env.Home, "my-style.txt");
        File.WriteAllText(file, "Speak like a lighthouse keeper.");
        Configure($"style_file = \"{file}\"\n");

        var style = StyleSkill.Configured()!;

        Assert.Null(style.Checker);
        Assert.Contains("lighthouse keeper", StyleSkill.StyledPrompt(style, "SOURCE"));
    }

    [Fact]
    public void PluginSkill_IsFoundByPluginColonName()
    {
        var skills = Path.Combine(_env.Home, ".claude", "plugins", "cache", "market", "voices", "1.0.0", "skills");
        MakeStandInSkill("calm", skills);

        Assert.Equal(Path.Combine(skills, "calm", "SKILL.md"), StyleSkill.ResolveSkill("voices:calm"));
        Assert.Equal(Path.Combine(skills, "calm", "SKILL.md"), StyleSkill.ResolveSkill("calm"));
        Assert.Null(StyleSkill.ResolveSkill("other:calm"));
        Assert.Null(StyleSkill.ResolveSkill("../calm"));
    }

    [Fact]
    public void FrontmatterChecker_WinsOverTheScriptsFolder()
    {
        var dir = MakeStandInSkill();
        File.WriteAllText(Path.Combine(dir, "lint.sh"), "#!/bin/sh\nexit 0\n");
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), "---\nname: x\nchecker: lint.sh\n---\nbody\n");

        Assert.Equal(Path.Combine(dir, "lint.sh"), StyleSkill.FindChecker(dir, "lint.sh"));
        Assert.Null(StyleSkill.FindChecker(dir, "../../etc/passwd"));
        Assert.Equal(Path.Combine(dir, "scripts", "check_style.sh"), StyleSkill.FindChecker(dir, null));
    }

    [Fact]
    public void SettingTheAutoplayMode_KeepsTheStyleSkill()
    {
        Configure("style_skill = \"stand-in-voice\"\n");

        ConfigCommands.AutoplayModeCommand("large", new StringWriter(), new StringWriter());

        var text = File.ReadAllText(Path.Combine(_env.Home, ".config", "auto-speech", "autoplay.toml"));
        Assert.Contains("style_skill = \"stand-in-voice\"", text);
        Assert.Contains("summary_size = \"large\"", text);
    }
}

using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

[Collection("env")]
public sealed class HookTests : IDisposable
{
    readonly CliTestEnv _env = new();
    readonly StringWriter _err = new();

    public void Dispose() => _env.Dispose();

    static string StopPayload(string? sessionId, string message = "The build passed and the tests are green.")
    {
        var p = new JsonObject { ["hook_event_name"] = "Stop", ["last_assistant_message"] = message };
        if (sessionId is not null) p["session_id"] = sessionId;
        return p.ToJsonString();
    }

    // ---- Stop gating ----

    [Fact]
    public void Stop_SuppressEnv_SendsNothing()
    {
        _env.EnrollAutoplay("s1");
        CliTestEnv.SetVar("AUTO_SPEECH_SUPPRESS_HOOKS", "1");

        var code = Hooks.Stop(StopPayload("s1"), _err);

        Assert.Equal(0, code);
        Assert.Empty(_env.Requests);
    }

    [Fact]
    public void Stop_Muted_SendsNothing()
    {
        _env.EnrollAutoplay("s1");
        _env.Mute();

        var code = Hooks.Stop(StopPayload("s1"), _err);

        Assert.Equal(0, code);
        Assert.Empty(_env.Requests);
    }

    [Fact]
    public void Stop_NotEnrolled_SendsNothing()
    {
        var code = Hooks.Stop(StopPayload("s1"), _err);

        Assert.Equal(0, code);
        Assert.Empty(_env.Requests);
    }

    [Fact]
    public void Stop_EmptySessionId_SendsNothing()
    {
        _env.EnrollAutoplay("s1");

        var code = Hooks.Stop(StopPayload(""), _err);

        Assert.Equal(0, code);
        Assert.Empty(_env.Requests);
    }

    [Fact]
    public void Stop_NoSessionId_SendsNothing()
    {
        _env.EnrollAutoplay("s1");

        var code = Hooks.Stop(StopPayload(null), _err);

        Assert.Equal(0, code);
        Assert.Empty(_env.Requests);
    }

    [Fact]
    public void Stop_SoloMarkerNamesAnotherSession_SendsNothing()
    {
        _env.EnrollAutoplay("s1");
        _env.SetSolo("other");

        var code = Hooks.Stop(StopPayload("s1"), _err);

        Assert.Equal(0, code);
        Assert.Empty(_env.Requests);
    }

    [Fact]
    public void Stop_SoloMarkerNamesThisSession_Speaks()
    {
        _env.EnrollAutoplay("s1");
        _env.SetSolo("s1");

        Hooks.Stop(StopPayload("s1"), _err);

        Assert.Single(_env.Sent("speak"));
    }

    [Fact]
    public void Stop_Enrolled_SendsOneAutoplaySpeak()
    {
        _env.EnrollAutoplay("s1");

        var code = Hooks.Stop(StopPayload("s1"), _err);

        Assert.Equal(0, code);
        var req = Assert.Single(_env.Requests);
        Assert.Equal("speak", req["action"]!.GetValue<string>());
        Assert.Equal(3, req["priority"]!.GetValue<int>());
        Assert.Equal("s1", req["session_id"]!.GetValue<string>());
        Assert.StartsWith("stop-", req["line_id"]!.GetValue<string>());
        Assert.Equal("autoplay", req["source"]!.GetValue<string>());
    }

    [Fact]
    public void Stop_Enrolled_NeverSendsInterrupt()
    {
        _env.EnrollAutoplay("s1");

        Hooks.Stop(StopPayload("s1"), _err);
        Hooks.Stop(StopPayload("s1", "A second turn ended."), _err);

        Assert.Empty(_env.Sent("interrupt"));
    }

    [Fact]
    public void Stop_DaemonDown_StillExitsZero()
    {
        _env.EnrollAutoplay("s1");
        _env.ReplyWith(null);

        Assert.Equal(0, Hooks.Stop(StopPayload("s1"), _err));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2,3]")]
    [InlineData("{\"session_id\":")]
    public void Stop_MalformedPayload_ExitsZeroAndSendsNothing(string payload)
    {
        _env.EnrollAutoplay("s1");

        Assert.Equal(0, Hooks.Stop(payload, _err));
        Assert.Empty(_env.Requests);
    }

    // ---- what Stop says ----

    [Fact]
    public void SpeechText_LastAssistantMessage_IsUsed()
    {
        var payload = new JsonObject { ["last_assistant_message"] = "All done here." };

        Assert.Equal("All done here.", Hooks.SpeechText(payload));
    }

    [Fact]
    public void SpeechText_NoMessageAnywhere_IsNull()
    {
        Assert.Null(Hooks.SpeechText(new JsonObject { ["session_id"] = "s1" }));
    }

    [Fact]
    public void SpeechText_SpeechNotInteresting_IsNull()
    {
        var payload = new JsonObject
        {
            ["speech"] = new JsonObject { ["interesting"] = false },
            ["last_assistant_message"] = "This would otherwise be said.",
        };

        Assert.Null(Hooks.SpeechText(payload));
    }

    [Fact]
    public void SpeechText_SpeechSpoken_IsSaidAsIs()
    {
        var payload = new JsonObject
        {
            ["speech"] = new JsonObject { ["spoken"] = "x" },
            ["last_assistant_message"] = "Not this.",
        };

        Assert.Equal("x", Hooks.SpeechText(payload));
    }

    [Fact]
    public void Stop_SpeechNotInteresting_IsSilent()
    {
        _env.EnrollAutoplay("s1");
        var payload = new JsonObject
        {
            ["session_id"] = "s1",
            ["speech"] = new JsonObject { ["interesting"] = false },
            ["last_assistant_message"] = "Quiet please.",
        }.ToJsonString();

        Assert.Equal(0, Hooks.Stop(payload, _err));
        Assert.Empty(_env.Requests);
    }

    [Fact]
    public void Stop_SpeechSpoken_SpeaksThatText()
    {
        _env.EnrollAutoplay("s1");
        var payload = new JsonObject
        {
            ["session_id"] = "s1",
            ["speech"] = new JsonObject { ["spoken"] = "x" },
        }.ToJsonString();

        Hooks.Stop(payload, _err);

        Assert.Equal("x", Assert.Single(_env.Sent("speak"))["text"]!.GetValue<string>());
    }

    [Fact]
    public void Stop_LastAssistantMessage_IsCleanedBeforeSpeaking()
    {
        _env.EnrollAutoplay("s1");

        Hooks.Stop(StopPayload("s1", "## Done\nRun `make` now."), _err);

        var text = Assert.Single(_env.Sent("speak"))["text"]!.GetValue<string>();
        Assert.Contains("Run make now.", text);
        Assert.DoesNotContain("#", text);
        Assert.DoesNotContain("`", text);
    }

    // ---- summary-mode caps ----

    static string Words(int sentences) =>
        string.Join(' ', Enumerable.Range(1, sentences).Select(i => $"Sentence number {i} has six words."));

    static int WordCount(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    void WriteAutoplayToml(string mode, string size)
    {
        var file = Path.Combine(_env.Home, ".config", "auto-speech", "autoplay.toml");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, $"[autoplay]\nmode = \"{mode}\"\nsummary_size = \"{size}\"\n");
    }

    [Fact]
    public void CapWords_KeepsWholeSentencesUpToCap()
    {
        Assert.Equal("One two three. Four five six.", Hooks.CapWords("One two three. Four five six. Seven eight.", 6));
    }

    [Fact]
    public void CapWords_FirstSentenceOverCap_IsCutAtCap()
    {
        Assert.Equal("a b c", Hooks.CapWords("a b c d e f", 3));
    }

    [Fact]
    public void CapWords_UnderCap_IsUnchanged()
    {
        Assert.Equal("Short one.", Hooks.CapWords("Short one.", 120));
    }

    [Theory]
    [InlineData("small", 120)]
    [InlineData("medium", 250)]
    [InlineData("large", 500)]
    public void SpeechText_SummaryMode_CapsAtSizeWords(string size, int cap)
    {
        WriteAutoplayToml("summary", size);
        var payload = new JsonObject { ["last_assistant_message"] = Words(200) }; // 1200 words

        var said = Hooks.SpeechText(payload)!;

        Assert.InRange(WordCount(said), cap - 5, cap);
    }

    [Fact]
    public void SpeechText_DefaultMode_IsSummarySmall()
    {
        var payload = new JsonObject { ["last_assistant_message"] = Words(100) };

        Assert.InRange(WordCount(Hooks.SpeechText(payload)!), 115, 120);
    }

    [Fact]
    public void SpeechText_RawMode_IsNotCapped()
    {
        WriteAutoplayToml("raw", "small");
        var payload = new JsonObject { ["last_assistant_message"] = Words(100) };

        Assert.Equal(600, WordCount(Hooks.SpeechText(payload)!));
    }

    [Fact]
    public void SpeechText_VerbatimMode_IsNotCapped()
    {
        WriteAutoplayToml("verbatim", "small");
        var payload = new JsonObject { ["last_assistant_message"] = Words(100) };

        Assert.Equal(600, WordCount(Hooks.SpeechText(payload)!));
    }

    [Fact]
    public void SpeechText_TranscriptJsonl_TakesLastAssistantTextIgnoringToolUse()
    {
        var transcript = Path.Combine(_env.Root, "transcript.jsonl");
        File.WriteAllLines(transcript,
        [
            """{"type":"user","message":{"role":"user","content":"do it"}}""",
            """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"Old answer."}]}}""",
            """{"type":"user","message":{"role":"user","content":"again"}}""",
            """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"Newest answer."},{"type":"tool_use","id":"t1","name":"Bash","input":{"command":"rm -rf nothing"}}]}}""",
        ]);
        var payload = new JsonObject { ["transcript_path"] = transcript };

        var text = Hooks.SpeechText(payload);

        Assert.NotNull(text);
        Assert.Contains("Newest answer.", text);
        Assert.DoesNotContain("Old answer.", text);
        Assert.DoesNotContain("rm -rf", text);
        Assert.DoesNotContain("Bash", text);
    }

    [Fact]
    public void Stop_TranscriptFixture_SpeaksLastAssistantText()
    {
        _env.EnrollAutoplay("s1");
        var transcript = Path.Combine(_env.Root, "t.jsonl");
        File.WriteAllLines(transcript,
        [
            """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"The fix is merged."},{"type":"tool_use","id":"t1","name":"Read","input":{"file_path":"/x"}}]}}""",
        ]);
        var payload = new JsonObject { ["session_id"] = "s1", ["transcript_path"] = transcript }.ToJsonString();

        Hooks.Stop(payload, _err);

        Assert.Contains("The fix is merged.", Assert.Single(_env.Sent("speak"))["text"]!.GetValue<string>());
    }

    // ---- CleanForSpeech ----

    [Fact]
    public void CleanForSpeech_CodeFence_IsDropped()
    {
        var md = "Before.\n```csharp\nvar secret = 42;\n```\nAfter.";

        var spoken = Hooks.CleanForSpeech(md);

        Assert.Contains("Before.", spoken);
        Assert.Contains("After.", spoken);
        Assert.DoesNotContain("secret", spoken);
        Assert.DoesNotContain("```", spoken);
    }

    [Fact]
    public void CleanForSpeech_InlineCode_IsUnwrapped()
    {
        var spoken = Hooks.CleanForSpeech("Run `make test` now.");

        Assert.Contains("make test", spoken);
        Assert.DoesNotContain("`", spoken);
    }

    [Fact]
    public void CleanForSpeech_Link_KeepsTextDropsUrl()
    {
        var spoken = Hooks.CleanForSpeech("See [the docs](https://example.com/page) for more.");

        Assert.Contains("the docs", spoken);
        Assert.DoesNotContain("https://", spoken);
        Assert.DoesNotContain("](", spoken);
    }

    [Fact]
    public void CleanForSpeech_Heading_HashesStripped()
    {
        var spoken = Hooks.CleanForSpeech("## Summary\nIt works.");

        Assert.Contains("Summary", spoken);
        Assert.DoesNotContain("#", spoken);
    }

    [Fact]
    public void CleanForSpeech_Bullets_MarkersStripped()
    {
        var spoken = Hooks.CleanForSpeech("- first item\n* second item\n+ third item");

        Assert.Contains("first item", spoken);
        Assert.Contains("second item", spoken);
        Assert.Contains("third item", spoken);
        Assert.DoesNotContain("- first", spoken);
        Assert.DoesNotContain("* second", spoken);
        Assert.DoesNotContain("+ third", spoken);
    }

    [Fact]
    public void CleanForSpeech_Table_IsDropped()
    {
        var md = "Results:\n| name | value |\n|------|-------|\n| alpha | 1 |\nDone.";

        var spoken = Hooks.CleanForSpeech(md);

        Assert.Contains("Results:", spoken);
        Assert.Contains("Done.", spoken);
        Assert.DoesNotContain("|", spoken);
        Assert.DoesNotContain("alpha", spoken);
    }

    [Fact]
    public void CleanForSpeech_SilenceCommand_IsKept()
    {
        var spoken = Hooks.CleanForSpeech("First part. [[slnc 800]] Second part.");

        Assert.Contains("[[slnc 800]]", spoken);
    }

    [Fact]
    public void CleanForSpeech_Html_IsStripped()
    {
        var spoken = Hooks.CleanForSpeech("Text with <b>bold</b> words.");

        Assert.Contains("bold", spoken);
        Assert.DoesNotContain("<b>", spoken);
    }

    // ---- narrator ----

    static string NarratorPayload(string sessionId, string eventName) =>
        new JsonObject
        {
            ["session_id"] = sessionId,
            ["hook_event_name"] = eventName,
            ["tool_name"] = "Bash",
        }.ToJsonString();

    [Fact]
    public void Narrator_NotEnabled_WritesNoFile()
    {
        var code = Hooks.Narrator(NarratorPayload("s1", "PreToolUse"), "/work", _err);

        Assert.Equal(0, code);
        Assert.False(File.Exists(Hooks.NarratorEventsFile));
    }

    [Fact]
    public void Narrator_EventsFile_IsUnderRuntimeDir()
    {
        Assert.Equal(Path.Combine(_env.RunDir, "auto-speech-narrator-events.jsonl"), Hooks.NarratorEventsFile);
    }

    [Fact]
    public void Narrator_Enabled_AppendsOneJsonLine()
    {
        _env.EnrollNarrate("s1");

        var code = Hooks.Narrator(NarratorPayload("s1", "PreToolUse"), "/work/dir", _err);

        Assert.Equal(0, code);
        var line = Assert.Single(File.ReadAllLines(Hooks.NarratorEventsFile));
        var rec = JsonNode.Parse(line)!.AsObject();
        Assert.Equal("PreToolUse", rec["event"]!.GetValue<string>());
        Assert.True(rec["ts"]!.GetValue<double>() > 1_600_000_000);
        Assert.Equal("/work/dir", rec["cwd"]!.GetValue<string>());
        Assert.Equal("Bash", rec["payload"]!["tool_name"]!.GetValue<string>());
    }

    [Fact]
    public void Narrator_UserPromptSubmit_AppendsOnlyAndSendsNothing()
    {
        _env.EnrollNarrate("s1");

        Hooks.Narrator(NarratorPayload("s1", "UserPromptSubmit"), "/w", _err);

        Assert.Single(File.ReadAllLines(Hooks.NarratorEventsFile));
        Assert.Empty(_env.Requests);
    }

    [Fact]
    public void Narrator_NonJsonPayload_StoredAsRaw()
    {
        _env.EnrollNarrate("s1");
        CliTestEnv.SetVar("CLAUDE_CODE_SESSION_ID", "s1");

        var code = Hooks.Narrator("plain words, not json", "/w", _err);

        Assert.Equal(0, code);
        var rec = JsonNode.Parse(Assert.Single(File.ReadAllLines(Hooks.NarratorEventsFile)))!.AsObject();
        Assert.Equal("unknown", rec["event"]!.GetValue<string>());
        Assert.Equal("plain words, not json", rec["payload"]!["raw"]!.GetValue<string>());
    }

    [Fact]
    public void Narrator_SuppressEnv_WritesNothing()
    {
        _env.EnrollNarrate("s1");
        CliTestEnv.SetVar("AUTO_SPEECH_SUPPRESS_HOOKS", "1");

        Hooks.Narrator(NarratorPayload("s1", "PreToolUse"), "/w", _err);

        Assert.False(File.Exists(Hooks.NarratorEventsFile));
    }

    [Fact]
    public void Narrator_Muted_WritesNothing()
    {
        _env.EnrollNarrate("s1");
        _env.Mute();

        Hooks.Narrator(NarratorPayload("s1", "PreToolUse"), "/w", _err);

        Assert.False(File.Exists(Hooks.NarratorEventsFile));
    }

    [Fact]
    public void Narrator_NeverSendsInterrupt()
    {
        _env.EnrollNarrate("s1");

        Hooks.Narrator(NarratorPayload("s1", "UserPromptSubmit"), "/w", _err);
        Hooks.Narrator(NarratorPayload("s1", "PreToolUse"), "/w", _err);

        Assert.Empty(_env.Sent("interrupt"));
    }

    // ---- bootstrap / Run ----

    [Fact]
    public void Bootstrap_ReturnsZero()
    {
        Assert.Equal(0, Hooks.Bootstrap(false, _err));
    }

    [Fact]
    public void Run_UnknownHookAction_ReturnsInvalidInput()
    {
        var code = Hooks.Run(["bogus"], new StringReader(""), new StringWriter(), _err);

        Assert.Equal(2, code);
    }

    [Fact]
    public void Run_NoHookAction_ReturnsInvalidInput()
    {
        var code = Hooks.Run([], new StringReader(""), new StringWriter(), _err);

        Assert.Equal(2, code);
    }

    [Fact]
    public void Run_Stop_ReadsPayloadFromStdin()
    {
        _env.EnrollAutoplay("s1");

        var code = Hooks.Run(["stop"], new StringReader(StopPayload("s1")), new StringWriter(), _err);

        Assert.Equal(0, code);
        Assert.Single(_env.Sent("speak"));
    }

    [Fact]
    public void Run_StopMalformedStdin_ReturnsZero()
    {
        _env.EnrollAutoplay("s1");

        var code = Hooks.Run(["stop"], new StringReader("{{{"), new StringWriter(), _err);

        Assert.Equal(0, code);
        Assert.Empty(_env.Requests);
    }
}

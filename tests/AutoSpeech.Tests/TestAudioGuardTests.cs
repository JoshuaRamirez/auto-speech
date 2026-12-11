using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

/// <summary>A test daemon cannot reach the real speaker by mistake ("kill all the testing audio", 11 Dec 2026): a
/// daemon started with its own AUTO_SPEECH_TMP_ROOT or AUTO_SPEECH_HOME plays to the null sink unless
/// AUTO_SPEECH_LIVE_AUDIO=1 asks for the speaker explicitly. Nothing here speaks a line.</summary>
public sealed class TestAudioGuardTests
{
    [Theory]
    [InlineData("null", false, null, true)]
    [InlineData(null, true, null, true)]
    [InlineData("", true, "0", true)]
    [InlineData(null, true, "1", false)]
    [InlineData(null, false, null, false)]
    [InlineData("null", true, "1", true)]
    public void A_test_instance_gets_the_null_sink_unless_live_audio_is_asked_for(string? sink, bool testInstance, string? liveAudio, bool expectNull) =>
        Assert.Equal(expectNull, AudioOut.SinkIsNull(sink, testInstance, liveAudio));

    [Fact]
    [Trait("Category", "E2E")]
    public void A_test_daemon_started_without_the_null_sink_still_reports_the_null_sink()
    {
        // AUTO_SPEECH_LIVE_AUDIO=1 is the one explicit way to the speaker; with it set this check does not apply.
        if (Environment.GetEnvironmentVariable(Wire.LiveAudioEnv) == "1") return;
        using var d = new E2EDaemonHarness(nullSink: false);
        var audio = d.Must(new JsonObject { [Wire.Action] = Wire.Status })["audio"] as JsonObject;
        Assert.Equal("null", Files.Str(audio, "sink"));
    }
}

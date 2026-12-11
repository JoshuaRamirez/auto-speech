using System.Runtime.CompilerServices;

namespace AutoSpeech.Tests;

/// <summary>No test makes a sound: before any test runs, AUTO_SPEECH_SINK=null is set for this process, so
/// the in-process <see cref="AudioOut"/> and every daemon a test starts (which inherits it) play to the null
/// sink at real speed. AUTO_SPEECH_LIVE_AUDIO=1 leaves the real speaker on for the live-audio tests.</summary>
internal static class QuietAudio
{
    [ModuleInitializer]
    internal static void Init()
    {
        if (Environment.GetEnvironmentVariable(Wire.LiveAudioEnv) == "1") return;
        Environment.SetEnvironmentVariable(Wire.SinkEnv, Wire.NullSink);
    }
}

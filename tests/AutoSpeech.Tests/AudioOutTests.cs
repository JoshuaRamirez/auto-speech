using Xunit.Abstractions;

namespace AutoSpeech.Tests;

/// <summary>Playback of short, quiet 440 Hz tones: to the null sink at real speed by default (<see cref="QuietAudio"/>),
/// through the default output device only with AUTO_SPEECH_LIVE_AUDIO=1.</summary>
[Collection("audio")]
public class AudioOutTests(ITestOutputHelper output)
{
    static short[] Tone(double seconds)
    {
        int n = (int)(seconds * Wav.SampleRate);
        var pcm = new short[n];
        for (int i = 0; i < n; i++)
            pcm[i] = (short)(1500 * Math.Sin(2 * Math.PI * 440 * i / Wav.SampleRate));
        return pcm;
    }

    [Fact]
    public void Play_fires_onFinished_once_with_heard_ms()
    {
        int calls = 0;
        long heard = -1;
        using var done = new ManualResetEventSlim();
        AudioOut.Play(Tone(0.6), ms =>
        {
            Interlocked.Increment(ref calls);
            heard = ms;
            done.Set();
        });

        Assert.True(done.Wait(TimeSpan.FromSeconds(3)), "onFinished did not fire within 3 s");
        Thread.Sleep(300);
        Assert.Equal(1, calls);
        Assert.InRange(heard, 500, 900);
        Assert.False(AudioOut.ClipActive);
        Assert.True(AudioOut.CallbackCount > 0);
    }

    [Fact]
    public void StopClip_returns_heard_and_skips_onFinished()
    {
        int calls = 0;
        AudioOut.Play(Tone(2), _ => Interlocked.Increment(ref calls));
        Thread.Sleep(500);
        long heard = AudioOut.StopClip();

        Assert.InRange(heard, 150, 700);
        Assert.False(AudioOut.ClipActive);
        Assert.Equal(0, AudioOut.StopClip());
        Thread.Sleep(400);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void Pause_holds_position_and_resume_continues()
    {
        int calls = 0;
        AudioOut.Play(Tone(2), _ => Interlocked.Increment(ref calls));
        Thread.Sleep(500);
        AudioOut.Pause();
        Assert.True(AudioOut.Paused);
        Thread.Sleep(400); // let the buffers already queued play out
        long held = AudioOut.PositionMs;
        Thread.Sleep(500);
        Assert.Equal(held, AudioOut.PositionMs);
        Assert.True(held > 0);

        AudioOut.Resume();
        Assert.False(AudioOut.Paused);
        Thread.Sleep(400);
        Assert.True(AudioOut.PositionMs > held, $"position did not advance after resume ({AudioOut.PositionMs} <= {held})");

        AudioOut.StopClip();
        Assert.Equal(0, calls);
        var t = AudioOut.Telemetry();
        output.WriteLine(t.ToJsonString());
        Console.WriteLine("AUDIOOUT-TELEMETRY " + t.ToJsonString());
        Assert.True((bool)t["open"]!);
        Assert.Equal(48000, (int)t["sample_rate"]!);
        Assert.Equal(0L, (long)t["underruns"]!);
    }
}

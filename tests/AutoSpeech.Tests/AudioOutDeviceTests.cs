namespace AutoSpeech.Tests;

/// <summary>AudioOut follows the output device: a change of default output, or the device dying, closes the
/// open queue (and reopens it at once with a clip loaded). These tests play only digital silence, so nothing
/// is heard.</summary>
[Collection("audio")]
public class AudioOutDeviceTests
{
    [Theory]
    [InlineData(AudioOut.EventDefaultChanged, true, true, true, AudioOut.DeviceActionReopen)]
    [InlineData(AudioOut.EventDefaultChanged, true, true, false, AudioOut.DeviceActionClose)]
    [InlineData(AudioOut.EventDefaultChanged, true, false, true, AudioOut.DeviceActionNone)]
    [InlineData(AudioOut.EventAliveChanged, false, true, true, AudioOut.DeviceActionReopen)]
    [InlineData(AudioOut.EventAliveChanged, false, true, false, AudioOut.DeviceActionClose)]
    [InlineData(AudioOut.EventAliveChanged, true, true, true, AudioOut.DeviceActionNone)]
    [InlineData(AudioOut.EventAliveChanged, false, false, false, AudioOut.DeviceActionNone)]
    [InlineData("something-else", false, true, true, AudioOut.DeviceActionNone)]
    public void DeviceAction_decides_close_or_reopen(string evt, bool alive, bool open, bool clip, string expected) =>
        Assert.Equal(expected, AudioOut.DeviceAction(evt, alive, open, clip));

    [Fact]
    public void Listeners_are_registered_once_the_output_opens()
    {
        AudioOut.EnsureDeviceListeners();
        var t = AudioOut.Telemetry();
        Assert.True((bool)t["device_listener"]!);
        Assert.NotEqual(0u, (uint)t["alive_listener_device"]!);
    }

    [Fact]
    public void Default_change_mid_clip_reopens_and_the_clip_still_finishes_once()
    {
        var silence = new short[Wav.SampleRate * 3 / 2]; // 1.5 s of digital silence
        int calls = 0;
        long heard = -1;
        using var done = new ManualResetEventSlim();
        var reopensBefore = (long)AudioOut.Telemetry()["reopens"]!;
        AudioOut.Play(silence, ms =>
        {
            Interlocked.Increment(ref calls);
            heard = ms;
            done.Set();
        });
        Thread.Sleep(400);
        Assert.Equal(AudioOut.DeviceActionReopen, AudioOut.HandleDeviceEvent(AudioOut.EventDefaultChanged, 0));
        var t = AudioOut.Telemetry();
        Assert.Equal(reopensBefore + 1, (long)t["reopens"]!);
        Assert.Equal(AudioOut.EventDefaultChanged, (string?)t["last_device_event"]);
        Assert.True((bool)t["open"]!);

        Assert.True(done.Wait(TimeSpan.FromSeconds(5)), "the clip did not finish after the reopen");
        Thread.Sleep(200);
        Assert.Equal(1, calls);
        Assert.InRange(heard, 1400, 1600);
    }

    [Fact]
    public void Default_change_while_idle_closes_and_while_closed_does_nothing()
    {
        // Open on silence, let it go idle, then a default change closes the stale queue.
        using var done = new ManualResetEventSlim();
        AudioOut.Play(new short[Wav.SampleRate / 10], _ => done.Set());
        Assert.True(done.Wait(TimeSpan.FromSeconds(3)));
        Assert.True((bool)AudioOut.Telemetry()["open"]!);
        var events = (long)AudioOut.Telemetry()["device_events"]!;

        Assert.Equal(AudioOut.DeviceActionClose, AudioOut.HandleDeviceEvent(AudioOut.EventDefaultChanged, 0));
        Assert.False((bool)AudioOut.Telemetry()["open"]!);

        Assert.Equal(AudioOut.DeviceActionNone, AudioOut.HandleDeviceEvent(AudioOut.EventDefaultChanged, 0));
        Assert.Equal(events + 2, (long)AudioOut.Telemetry()["device_events"]!);
    }
}

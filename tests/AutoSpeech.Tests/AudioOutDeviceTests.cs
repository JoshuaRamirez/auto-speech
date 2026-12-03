namespace AutoSpeech.Tests;

/// <summary>AudioOut follows the output device: a change of default output, or the device dying, closes the
/// open queue (and reopens it at once with a clip loaded). These tests play only digital silence, so nothing
/// is heard.</summary>
[Collection("audio")]
public class AudioOutDeviceTests
{
    /// <summary>A device id no Mac hands out: stands for "some other device" in these tests.</summary>
    const uint OtherDevice = 0xFFFFFF00;

    [Theory]
    [InlineData(1500, 1500, false)] // played out
    [InlineData(1450, 1500, false)] // rounding slack
    [InlineData(600, 1500, true)]   // output lost mid-line: set aside, not recorded as heard in full
    [InlineData(0, 1500, true)]
    public void A_finish_short_of_the_clip_counts_as_cut_short(long heard, long duration, bool expected) =>
        Assert.Equal(expected, Daemon.EndedShort(heard, duration));

    [Fact]
    public void A_clip_left_with_no_queue_by_a_close_is_reopened_and_finishes_once()
    {
        // What a Play that lands while a device event's queue stop runs leaves behind: the clip loaded onto
        // the closing queue, then the queue gone. The event must reopen it, or the line never finishes.
        var silence = new short[Wav.SampleRate]; // 1 s of digital silence
        int calls = 0;
        using var done = new ManualResetEventSlim();
        AudioOut.Play(silence, _ =>
        {
            Interlocked.Increment(ref calls);
            done.Set();
        });
        Thread.Sleep(200);
        Assert.True(AudioOut.CloseQueue());
        Assert.False((bool)AudioOut.Telemetry()["open"]!);
        Assert.True(AudioOut.ClipActive);

        // Even a stale event (another device dying) heals the stranded clip.
        Assert.Equal(AudioOut.DeviceActionReopen, AudioOut.HandleDeviceEvent(AudioOut.EventAliveChanged, OtherDevice));
        Assert.True((bool)AudioOut.Telemetry()["open"]!);
        Assert.True(done.Wait(TimeSpan.FromSeconds(5)), "the stranded clip never finished");
        Thread.Sleep(200);
        Assert.Equal(1, calls);
    }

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
        AudioOut.queueDevice = OtherDevice; // the queue sits on a device that is no longer the default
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

        // A "change" to the default the queue already plays on is stale and closes nothing.
        Assert.Equal(AudioOut.DeviceActionNone, AudioOut.HandleDeviceEvent(AudioOut.EventDefaultChanged, 0));
        Assert.True((bool)AudioOut.Telemetry()["open"]!);
        // Another device dying is stale too.
        Assert.Equal(AudioOut.DeviceActionNone, AudioOut.HandleDeviceEvent(AudioOut.EventAliveChanged, OtherDevice));
        Assert.True((bool)AudioOut.Telemetry()["open"]!);
        events += 2;

        AudioOut.queueDevice = OtherDevice;
        Assert.Equal(AudioOut.DeviceActionClose, AudioOut.HandleDeviceEvent(AudioOut.EventDefaultChanged, 0));
        Assert.False((bool)AudioOut.Telemetry()["open"]!);

        Assert.Equal(AudioOut.DeviceActionNone, AudioOut.HandleDeviceEvent(AudioOut.EventDefaultChanged, 0));
        Assert.Equal(events + 2, (long)AudioOut.Telemetry()["device_events"]!);
    }
}

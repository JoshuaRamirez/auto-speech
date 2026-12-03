using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

/// <summary>Doctor reads the real daemon's status reply: the built binary runs in a private runtime folder,
/// is paused first so nothing reaches the speakers, gets two lines queued, and Doctor's checks must see the
/// queue and the pause rather than "idle".</summary>
[Collection("audio")]
public sealed class DoctorDaemonContractTests : IClassFixture<DaemonHarness>
{
    readonly DaemonHarness d;

    public DoctorDaemonContractTests(DaemonHarness harness) => d = harness;

    [Fact]
    public void Doctor_reads_queued_and_paused_from_the_real_status_reply()
    {
        d.Send("stop");
        Assert.Equal("ok", (string?)d.Send("pause")["status"]);
        try
        {
            d.Speak("Doctor contract line one.", priority: 3, lineId: "t-doc-1-" + Guid.NewGuid().ToString("N")[..6]);
            d.Speak("Doctor contract line two.", priority: 3, lineId: "t-doc-2-" + Guid.NewGuid().ToString("N")[..6]);

            var status = d.Status();
            Assert.Equal(2, (int)status["queue_depth"]!);
            Assert.True((bool)status["paused"]!);
            Assert.NotNull(status["uptime_s"]);

            var queue = Doctor.QueueCheck(status);
            Assert.Equal("depth=2/32", queue.Detail);
            Assert.NotEqual("idle", queue.Detail);

            var daemon = Doctor.DaemonCheck(status, d.Pid, true);
            Assert.Equal(Doctor.Warn, daemon.Status);
            Assert.Contains("state=paused", daemon.Detail);
            Assert.Contains("up ", daemon.Detail);
        }
        finally
        {
            d.Send("stop");
            d.Send("resume");
        }
    }
}

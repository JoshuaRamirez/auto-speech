using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

[Collection(FeaturesTestEnv.Collection)]
public sealed class DoctorTests
{
    // A pid above macOS's limit (99998): never a live process.
    const int DeadPid = 999_999;

    const string ProfilerSample = """
        Audio:

            Devices:

                iPhone Microphone:

                  Input Channels: 1
                  Manufacturer: Apple Inc.
                  Current SampleRate: 48000
                  Transport: Unknown
                  Input Source: Default

                HDB 630:

                  Default Input Device: Yes
                  Input Channels: 1
                  Manufacturer: Apple Inc.
                  Current SampleRate: 16000
                  Transport: Bluetooth
                  Input Source: Default

                MacBook Pro Speakers:

                  Default Output Device: Yes
                  Default System Output Device: Yes
                  Manufacturer: Apple Inc.
                  Output Channels: 2
                  Current SampleRate: 44100
                  Transport: Built-in
                  Output Source: MacBook Pro Speakers

        """;

    static Doctor.Check Find(JsonObject report, string name)
    {
        var c = report["checks"]!.AsArray().OfType<JsonObject>().Single(o => (string?)o["name"] == name);
        return new Doctor.Check((string)c["name"]!, (string)c["status"]!, (string)c["detail"]!);
    }

    static (int Code, string Out) CaptureCli(params string[] args)
    {
        var old = Console.Out;
        var sw = new StringWriter();
        Console.SetOut(sw);
        try
        {
            var code = Doctor.Cli(args);
            return (code, sw.ToString());
        }
        finally
        {
            Console.SetOut(old);
        }
    }

    [Fact]
    public void ProfilerOutputYieldsTheDefaultOutputDeviceNotTheDefaultInput()
    {
        Assert.Equal("MacBook Pro Speakers", Doctor.ParseProfilerDefaultOutput(ProfilerSample));
    }

    [Fact]
    public void ProfilerOutputWithoutDefaultOutputYieldsNull()
    {
        Assert.Null(Doctor.ParseProfilerDefaultOutput("Audio:\n\n    Devices:\n\n        Mic:\n\n          Default Input Device: Yes\n"));
        Assert.Null(Doctor.ParseProfilerDefaultOutput(""));
        Assert.Null(Doctor.ParseProfilerDefaultOutput(null));
    }

    [Fact]
    public void SwitchAudioSourceOutputIsTheFirstLine()
    {
        Assert.Equal("HDB 630", Doctor.ParseSwitchAudioSource("HDB 630\n"));
        Assert.Null(Doctor.ParseSwitchAudioSource("  \n"));
    }

    [Fact]
    public void AudioDevicePrefersSwitchAudioSourceThenProfilerThenWarns()
    {
        Assert.Equal("default output: HDB 630", Doctor.AudioDeviceCheck("HDB 630\n", ProfilerSample).Detail);
        Assert.Equal("default output: MacBook Pro Speakers", Doctor.AudioDeviceCheck(null, ProfilerSample).Detail);
        var none = Doctor.AudioDeviceCheck(null, null);
        Assert.Equal(Doctor.Warn, none.Status);
    }

    [Fact]
    public void DaemonDownReportsNotRunningWithoutStartingIt()
    {
        using var env = new FeaturesTestEnv();
        var report = Doctor.Report();
        Assert.Equal(Doctor.Warn, Find(report, "daemon").Status);
        Assert.Contains("not running", Find(report, "daemon").Detail);
        Assert.Equal(Doctor.Ok, Find(report, "socket").Status);
        Assert.Contains("unknown", Find(report, "queue").Detail);
        Assert.False(File.Exists(Path.Combine(env.Runtime, "d.sock")));
        Assert.False(File.Exists(Paths.PidFile));
    }

    [Fact]
    public void DaemonStatusReplyGivesUptimeAndQueue()
    {
        // Replies arrive as socket text, so build them the way Client.Send does: parsed.
        var reply = JsonNode.Parse("""
            {"status":"ok","uptime_seconds":3725.0,"daemon_state":"idle","queued":3,"line_in_flight":null}
            """)!.AsObject();
        var daemon = Doctor.DaemonCheck(reply, 4242, true);
        Assert.Equal(Doctor.Ok, daemon.Status);
        Assert.Contains("pid=4242", daemon.Detail);
        Assert.Contains("up 1h 2m", daemon.Detail);
        Assert.Equal("depth=3/32", Doctor.QueueCheck(reply).Detail);

        reply["queued"] = JsonNode.Parse("40");
        Assert.Equal(Doctor.Warn, Doctor.QueueCheck(reply).Status);
        reply["queued"] = JsonNode.Parse("0");
        Assert.Equal("idle", Doctor.QueueCheck(reply).Detail);
    }

    [Fact]
    public void CSharpDaemonStatusFieldsAreRead()
    {
        // The shape Daemon.Status() emits: uptime_s, paused, playing, queue_depth, holding.
        var reply = JsonNode.Parse("""
            {"status":"ok","action":"status","uptime_s":3725.0,"paused":false,
             "playing":{"line_id":"l1","text":"hi","priority":2},"queue_depth":2,
             "holding":{"for":["Google Chrome (com.google.Chrome) (pid 7)"],"since":1.0}}
            """)!.AsObject();
        var daemon = Doctor.DaemonCheck(reply, 4242, true);
        Assert.Equal(Doctor.Ok, daemon.Status);
        Assert.Contains("up 1h 2m", daemon.Detail);
        Assert.Contains("state=playing", daemon.Detail);
        var queue = Doctor.QueueCheck(reply);
        Assert.Equal(Doctor.Ok, queue.Status);
        Assert.StartsWith("depth=2/32, a line is playing", queue.Detail);
        Assert.Contains("held for Google Chrome", queue.Detail);
        Assert.NotEqual("idle", queue.Detail);

        // Playing alone (nothing queued) is not idle either.
        reply["queue_depth"] = 0;
        reply["holding"] = null;
        Assert.Equal("depth=0/32, a line is playing", Doctor.QueueCheck(reply).Detail);

        // Paused warns and says so.
        reply["paused"] = true;
        reply["playing"] = null;
        var paused = Doctor.DaemonCheck(reply, 4242, true);
        Assert.Equal(Doctor.Warn, paused.Status);
        Assert.Contains("state=paused", paused.Detail);
        Assert.Equal("idle", Doctor.QueueCheck(reply).Detail);
    }

    [Fact]
    public void StalePidFileIsWarned()
    {
        using var env = new FeaturesTestEnv();
        File.WriteAllText(Paths.PidFile, DeadPid.ToString());
        var report = Doctor.Report();
        var pid = Find(report, "pid-file");
        Assert.Equal(Doctor.Warn, pid.Status);
        Assert.Contains("stale", pid.Detail);
        Assert.True(File.Exists(Paths.PidFile)); // doctor changes nothing
    }

    [Fact]
    public void PidFileChecksCoverEveryCase()
    {
        Assert.Equal(Doctor.Ok, Doctor.PidFileCheck(false, null, false).Status);
        Assert.Equal(Doctor.Warn, Doctor.PidFileCheck(true, null, false).Status);
        Assert.Equal(Doctor.Ok, Doctor.PidFileCheck(true, 12, true).Status);
        Assert.Equal(Doctor.Warn, Doctor.PidFileCheck(true, 12, false).Status);
        Assert.Equal(123, Doctor.ParsePid(" 123\n"));
        Assert.Null(Doctor.ParsePid("abc"));
        Assert.Null(Doctor.ParsePid("-4"));
        Assert.True(Doctor.ProcessAlive(Environment.ProcessId));
        Assert.False(Doctor.ProcessAlive(DeadPid));
    }

    [Fact]
    public void LivePidFileIsOk()
    {
        using var env = new FeaturesTestEnv();
        File.WriteAllText(Paths.PidFile, Environment.ProcessId.ToString());
        var report = Doctor.Report();
        Assert.Equal(Doctor.Ok, Find(report, "pid-file").Status);
        // Alive process, silent socket: the daemon check says so.
        Assert.Contains("does not answer", Find(report, "daemon").Detail);
    }

    [Fact]
    public void SocketFileWithNoListenerIsStale()
    {
        using var env = new FeaturesTestEnv();
        // Bound but never listening: the file exists and connects are refused. (.NET unlinks the
        // file when a bound socket is disposed, so it must stay open while doctor looks.)
        using var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        s.Bind(new UnixDomainSocketEndPoint(Paths.Socket));
        Assert.True(File.Exists(Paths.Socket));
        var sock = Find(Doctor.Report(), "socket");
        Assert.Equal(Doctor.Warn, sock.Status);
        Assert.Contains("stale", sock.Detail);
        Assert.True(File.Exists(Paths.Socket));
    }

    [Fact]
    public void LeftoverTempFromDeadWriterIsStaleAndLocksAreOnlyCounted()
    {
        using var env = new FeaturesTestEnv();
        Directory.CreateDirectory(Paths.StateDir);
        File.WriteAllText(Path.Combine(Paths.StateDir, $"lines.json.tmp-{DeadPid}-ab12cd"), "{}");
        File.WriteAllText(Path.Combine(Paths.StateDir, $"meeting.json.tmp-{Environment.ProcessId}-ab12cd"), "{}");
        File.WriteAllText(Path.Combine(Paths.StateDir, "missed.json.lock"), "");
        var check = Find(Doctor.Report(), "leftovers");
        Assert.Equal(Doctor.Warn, check.Status);
        Assert.Contains("1 stale temp file:", check.Detail);
        Assert.Contains($"lines.json.tmp-{DeadPid}-ab12cd", check.Detail);
        Assert.Contains("1 lock file without its file", check.Detail);

        Assert.Equal(DeadPid, Doctor.TempWriterPid($"x.json.tmp-{DeadPid}-ab12cd"));
        Assert.Null(Doctor.TempWriterPid("x.json"));
        Assert.Equal(Doctor.Ok, Doctor.LeftoversCheck(["/s/missed.json", "/s/missed.json.lock"], _ => false).Status);
    }

    [Fact]
    public void MissedAndHistoryAreCounted()
    {
        using var env = new FeaturesTestEnv();
        var now = Files.Now();
        var lines = new JsonArray
        {
            new JsonObject { ["id"] = "a", ["status"] = "missed", ["queued_at"] = now },
            new JsonObject { ["id"] = "b", ["status"] = "missed", ["queued_at"] = now },
            new JsonObject { ["id"] = "c", ["status"] = "held", ["queued_at"] = now },
        };
        Files.WriteJson(Paths.MissedFile, new JsonObject { ["lines"] = lines });
        Directory.CreateDirectory(Paths.HistoryDir);
        File.WriteAllBytes(Path.Combine(Paths.HistoryDir, "1.wav"), new byte[2048]);
        File.WriteAllBytes(Path.Combine(Paths.HistoryDir, "1.json"), new byte[100]);

        var report = Doctor.Report();
        Assert.Equal("2 missed, 1 held", Find(report, "missed").Detail);
        Assert.Equal("2 files, 2.1 KiB", Find(report, "history").Detail);
    }

    [Fact]
    public void EmptyStateReadsAsNone()
    {
        using var env = new FeaturesTestEnv();
        var report = Doctor.Report();
        Assert.Equal("none", Find(report, "missed").Detail);
        Assert.Equal("0 files, 0 B", Find(report, "history").Detail);
        Assert.Equal(Doctor.Ok, Find(report, "mute").Status);
    }

    [Fact]
    public void MuteFileIsWarned()
    {
        using var env = new FeaturesTestEnv();
        Directory.CreateDirectory(Paths.ClaudeDir);
        File.WriteAllText(Paths.MuteFile, "");
        var mute = Find(Doctor.Report(), "mute");
        Assert.Equal(Doctor.Warn, mute.Status);
        Assert.Contains("muted", mute.Detail);
    }

    [Fact]
    public void ReportHasHealthyAndNamedChecks()
    {
        using var env = new FeaturesTestEnv();
        var report = Doctor.Report();
        Assert.NotNull(report["healthy"]);
        var names = report["checks"]!.AsArray().OfType<JsonObject>().Select(o => (string)o["name"]!).ToList();
        Assert.Equal(
            ["say", "audio-device", "daemon", "queue", "pid-file", "socket", "leftovers", "mute", "missed", "history"],
            names);
        foreach (var c in report["checks"]!.AsArray().OfType<JsonObject>())
        {
            Assert.Contains((string)c["status"]!, new[] { Doctor.Ok, Doctor.Warn, Doctor.Fail });
            Assert.False(string.IsNullOrEmpty((string?)c["detail"]));
        }
        Assert.DoesNotContain("audio-check", names); // never on by default
    }

    [Fact]
    public void AFailMakesTheReportUnhealthy()
    {
        List<Doctor.Check> checks = [new("a", Doctor.Ok, "x"), new("b", Doctor.Warn, "y")];
        Assert.True(Doctor.Healthy(checks));
        Assert.StartsWith("auto-speech doctor — HEALTHY", Doctor.ToText(checks));
        checks.Add(new Doctor.Check("c", Doctor.Fail, "z"));
        Assert.False(Doctor.Healthy(checks));
        Assert.False((bool)Doctor.ToJson(checks)["healthy"]!);
        var text = Doctor.ToText(checks);
        Assert.StartsWith("auto-speech doctor — UNHEALTHY", text);
        Assert.Contains("  [FAIL] c: z", text);
        Assert.Equal(Doctor.Fail, Doctor.SayCheck(false, "/nowhere/say").Status);
    }

    [Fact]
    public void WavCheckJudgesHeaderAndLength()
    {
        var head = Encoding.ASCII.GetBytes("RIFF\0\0\0\0WAVE");
        Assert.Equal(Doctor.Ok, Doctor.WavCheck(head, 5000).Status);
        Assert.Equal(Doctor.Fail, Doctor.WavCheck(head, 44).Status);
        Assert.Equal(Doctor.Fail, Doctor.WavCheck(Encoding.ASCII.GetBytes("NOPE\0\0\0\0NOPE"), 5000).Status);
        Assert.Equal(Doctor.Fail, Doctor.WavCheck(null, 0).Status);
    }

    [Fact]
    public void CliExitCodesFollowHealth()
    {
        using var env = new FeaturesTestEnv();
        var (code, text) = CaptureCli();
        var healthy = (bool)Doctor.Report()["healthy"]!;
        Assert.Equal(healthy ? 0 : 1, code);
        Assert.StartsWith("auto-speech doctor — ", text);

        var old = Console.Error;
        Console.SetError(new StringWriter());
        try
        {
            Assert.Equal(2, Doctor.Cli(["--bogus"]));
        }
        finally
        {
            Console.SetError(old);
        }
    }

    [Fact]
    public void CliJsonPrintsTheReport()
    {
        using var env = new FeaturesTestEnv();
        var (code, text) = CaptureCli("--json");
        var parsed = JsonNode.Parse(text)!.AsObject();
        Assert.Equal((bool)parsed["healthy"]! ? 0 : 1, code);
        Assert.Equal(10, parsed["checks"]!.AsArray().Count);
    }

    [Fact]
    public void ToolReturnsTextOrJsonAndFlagsUnhealthy()
    {
        using var env = new FeaturesTestEnv();
        var (json, jsonError) = Doctor.Tool(new JsonObject { ["as_json"] = true });
        var parsed = JsonNode.Parse(json)!.AsObject();
        Assert.Equal(!(bool)parsed["healthy"]!, jsonError);

        var (alias, _) = Doctor.Tool(new JsonObject { ["json_format"] = true });
        Assert.NotNull(JsonNode.Parse(alias)!["checks"]);

        var (text, _) = Doctor.Tool([]);
        Assert.StartsWith("auto-speech doctor — ", text);
        Assert.Contains("] daemon: ", text);
    }
}

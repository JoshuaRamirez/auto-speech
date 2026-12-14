using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace AutoSpeech;

/// <summary>One-shot health probe. Reads the machine and the daemon, changes nothing, never starts the
/// daemon. Each check is a small function returning a <see cref="Check"/>; the parsing and judging
/// functions take plain values (command output, file facts) so tests feed them directly.
/// The system is unhealthy only when a check fails; warnings are degradations.</summary>
public static class Doctor
{
    public const string Ok = "ok";
    public const string Warn = "warn";
    public const string Fail = "fail";

    /// <summary>The queue depth at which the daemon starts dropping the oldest narration.</summary>
    public const int MaxQueueDepth = 32;

    public sealed record Check(string Name, string Status, string Detail);

    static readonly string[] SwitchAudioSourcePaths =
        ["/opt/homebrew/bin/SwitchAudioSource", "/usr/local/bin/SwitchAudioSource"];

    // ---- entry points -------------------------------------------------------------------------------

    public static JsonObject Report() => Report(audioCheck: false);

    public static JsonObject Report(bool audioCheck) => ToJson(RunChecks(audioCheck));

    public static int Cli(string[] args)
    {
        var asJson = false;
        var audioCheck = false;
        foreach (var a in args)
        {
            switch (a)
            {
                case "--json":
                    asJson = true;
                    break;
                case "--audio-check":
                    audioCheck = true;
                    break;
                case "-h" or "--help":
                    Console.WriteLine("usage: auto-speech doctor [--json] [--audio-check]");
                    return 0;
                default:
                    Console.Error.WriteLine($"doctor: unknown argument {a}");
                    return 2;
            }
        }
        var checks = RunChecks(audioCheck);
        Console.WriteLine(asJson ? Files.ToJson(ToJson(checks), indented: true) : ToText(checks));
        return Healthy(checks) ? 0 : 1;
    }

    public static (string Text, bool IsError) Tool(JsonObject args)
    {
        var asJson = Files.Bool(args, "as_json") == true || Files.Bool(args, "json_format") == true;
        var audioCheck = Files.Bool(args, "audio_check") == true;
        List<Check> checks;
        try
        {
            checks = RunChecks(audioCheck);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return ($"doctor check crashed: {e.Message}", true);
        }
        var text = asJson ? Files.ToJson(ToJson(checks), indented: true) : ToText(checks);
        return (text, !Healthy(checks));
    }

    // ---- running ------------------------------------------------------------------------------------

    public static List<Check> RunChecks(bool audioCheck)
    {
        var reply = Client.Send(new JsonObject { ["action"] = "status" }, 1500);
        var pid = ParsePid(ReadText(Paths.PidFile));
        var pidAlive = pid is int p && ProcessAlive(p);
        var checks = new List<Check>
        {
            SayCheck(File.Exists(Synth.SayPath), Synth.SayPath),
            AudioDeviceCheck(ReadSwitchAudioSource(), ReadSystemProfiler()),
            DaemonCheck(reply, pid, pidAlive),
            QueueCheck(reply),
            PidFileCheck(File.Exists(Paths.PidFile), pid, pidAlive),
            SocketCheck(SocketExists(Paths.Socket), reply is not null),
            LeftoversCheck(ListFiles(Paths.StateDir, recursive: true), ProcessAlive),
            MuteCheck(Paths.Muted, Paths.MuteFile),
            MissedCheck(Missed.Load()),
            HistoryCheck(ListFiles(Paths.HistoryDir, recursive: true)),
        };
        if (audioCheck) checks.Add(AudioSelfCheck());
        return checks;
    }

    public static bool Healthy(IEnumerable<Check> checks) => checks.All(c => c.Status != Fail);

    public static JsonObject ToJson(List<Check> checks)
    {
        var arr = new JsonArray();
        foreach (var c in checks)
            arr.Add((JsonNode)new JsonObject { ["name"] = c.Name, ["status"] = c.Status, ["detail"] = c.Detail });
        return new JsonObject { ["healthy"] = Healthy(checks), ["checks"] = arr };
    }

    public static string ToText(List<Check> checks)
    {
        var sb = new StringBuilder();
        sb.Append("auto-speech doctor — ").Append(Healthy(checks) ? "HEALTHY" : "UNHEALTHY");
        foreach (var c in checks)
        {
            var tag = c.Status switch { Ok => "OK  ", Warn => "WARN", _ => "FAIL" };
            sb.Append('\n').Append($"  [{tag}] {c.Name}: {c.Detail}");
        }
        return sb.ToString();
    }

    // ---- checks (pure) ------------------------------------------------------------------------------

    public static Check SayCheck(bool exists, string path) =>
        exists
            ? new Check("say", Ok, $"found at {path}")
            : new Check("say", Fail, $"missing at {path}: no speech can be rendered");

    /// <summary>The default output device, from <c>SwitchAudioSource -c -t output</c> when present,
    /// else from <c>system_profiler SPAudioDataType</c>.</summary>
    public static Check AudioDeviceCheck(string? switchAudioOutput, string? profilerOutput)
    {
        var name = ParseSwitchAudioSource(switchAudioOutput) ?? ParseProfilerDefaultOutput(profilerOutput);
        return name is null
            ? new Check("audio-device", Warn, "no default output device found")
            : new Check("audio-device", Ok, $"default output: {name}");
    }

    public static string? ParseSwitchAudioSource(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var first = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        return string.IsNullOrEmpty(first) ? null : first;
    }

    /// <summary>The device block in <c>system_profiler SPAudioDataType</c> output that carries
    /// "Default Output Device: Yes". A device header is a line ending in ':' with no value after it.</summary>
    public static string? ParseProfilerDefaultOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        string? device = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.EndsWith(':') && !line.Contains(": ", StringComparison.Ordinal))
            {
                device = line[..^1].Trim();
                continue;
            }
            if (line.StartsWith("Default Output Device:", StringComparison.Ordinal)
                && line.EndsWith("Yes", StringComparison.Ordinal))
                return device;
        }
        return null;
    }

    public static Check DaemonCheck(JsonObject? statusReply, int? pid, bool pidAlive)
    {
        if (statusReply is null)
        {
            return pidAlive
                ? new Check("daemon", Warn, $"process {pid} is alive but the socket does not answer")
                : new Check("daemon", Warn, "not running (doctor never starts it; the next speak will)");
        }
        // The fields Daemon.Status() emits (uptime_s, paused, playing, holding); the older Python names
        // (uptime_seconds, stopped, daemon_state) are still read so a Python daemon is described too.
        var uptime = Files.Num(statusReply, "uptime_s") ?? Files.Num(statusReply, "uptime_seconds");
        var stopped = Files.Bool(statusReply, "paused") == true || Files.Bool(statusReply, "stopped") == true;
        var state = Files.Str(statusReply, "daemon_state") ?? DaemonState(statusReply, stopped);
        var parts = new List<string> { "running" };
        if (pid is int p) parts.Add($"pid={p}");
        if (uptime is double u) parts.Add($"up {FormatDuration(u)}");
        if (!string.IsNullOrEmpty(state)) parts.Add($"state={state}");
        if (stopped) parts.Add("paused: nothing plays until play or resume");
        return new Check("daemon", stopped ? Warn : Ok, string.Join(", ", parts));
    }

    /// <summary>The daemon's state from the C# status fields: paused, playing, holding or idle.</summary>
    static string DaemonState(JsonObject statusReply, bool stopped)
    {
        if (stopped) return "paused";
        if (IsPresent(statusReply["playing"])) return "playing";
        if (IsPresent(statusReply["holding"])) return "holding";
        return "idle";
    }

    static bool IsPresent(JsonNode? node) =>
        node is not null && node.GetValueKind() is not (System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.False);

    public static Check QueueCheck(JsonObject? statusReply)
    {
        if (statusReply is null) return new Check("queue", Ok, "unknown (daemon not answering)");
        var queued = (int)(Files.Num(statusReply, "queue_depth") ?? Files.Num(statusReply, "queued") ?? 0);
        var inFlight = IsPresent(statusReply["playing"]) || IsPresent(statusReply["line_in_flight"]);
        var held = statusReply["holding"] is JsonObject h ? h : null;
        var detail = $"depth={queued}/{MaxQueueDepth}" + (inFlight ? ", a line is playing" : "");
        if (held is not null && held["for"] is JsonArray holders && holders.Count > 0)
            detail += ", held for " + string.Join(", ", holders.Select(x => x?.ToString() ?? "?"));
        return queued >= MaxQueueDepth
            ? new Check("queue", Warn, $"saturated ({detail}): dropping oldest")
            : new Check("queue", Ok, queued == 0 && !inFlight ? "idle" : detail);
    }

    public static int? ParsePid(string? text) =>
        int.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) && pid > 0
            ? pid
            : null;

    public static Check PidFileCheck(bool fileExists, int? pid, bool pidAlive)
    {
        if (!fileExists) return new Check("pid-file", Ok, "none");
        if (pid is null) return new Check("pid-file", Warn, $"{Paths.PidFile} does not hold a pid");
        return pidAlive
            ? new Check("pid-file", Ok, $"pid {pid} is alive")
            : new Check("pid-file", Warn, $"stale: pid {pid} is gone (reclaimed on next start)");
    }

    public static Check SocketCheck(bool socketExists, bool answers)
    {
        if (answers) return new Check("socket", Ok, "answering");
        return socketExists
            ? new Check("socket", Warn, $"stale: {Paths.Socket} exists but nothing listens")
            : new Check("socket", Ok, "absent (daemon down)");
    }

    /// <summary>Leftovers under the state folder. Atomic-write temp files (name.tmp-PID-xxxxxx) whose
    /// writer is gone are stale (WARN). Lock files are OS locks released when their holder dies, so a
    /// lock file can never hold a dead lock; ones whose locked file is gone are only counted (OK).</summary>
    public static Check LeftoversCheck(IEnumerable<string> files, Func<int, bool> processAlive)
    {
        var all = files.ToList();
        var set = new HashSet<string>(all, StringComparer.Ordinal);
        var stale = new List<string>();
        var orphanLocks = 0;
        foreach (var f in all)
        {
            var name = Path.GetFileName(f);
            if (name.EndsWith(".lock", StringComparison.Ordinal))
            {
                if (!set.Contains(f[..^".lock".Length])) orphanLocks++;
                continue;
            }
            var pid = TempWriterPid(name);
            if (pid is int p && !processAlive(p)) stale.Add(name);
        }
        var locks = orphanLocks == 0 ? "" : $"; {orphanLocks} lock file{(orphanLocks == 1 ? "" : "s")} without its file (harmless)";
        return stale.Count == 0
            ? new Check("leftovers", Ok, "no stale temp files" + locks)
            : new Check("leftovers", Warn, $"{stale.Count} stale temp file{(stale.Count == 1 ? "" : "s")}: "
                + string.Join(", ", stale.Take(5)) + (stale.Count > 5 ? $" (+{stale.Count - 5} more)" : "") + locks);
    }

    /// <summary>The writer pid in an atomic-write temp name (<c>x.json.tmp-1234-ab12cd</c>), or null.</summary>
    public static int? TempWriterPid(string fileName)
    {
        var at = fileName.LastIndexOf(".tmp-", StringComparison.Ordinal);
        if (at < 0) return null;
        var rest = fileName[(at + 5)..];
        var dash = rest.IndexOf('-');
        return ParsePid(dash < 0 ? rest : rest[..dash]);
    }

    public static Check MuteCheck(bool muted, string muteFile) =>
        muted
            ? new Check("mute", Warn, $"globally muted ({muteFile} present)")
            : new Check("mute", Ok, "not muted");

    public static Check MissedCheck(List<JsonObject> lines)
    {
        var held = lines.Count(l => Files.Str(l, "status") == Missed.Held);
        var missed = lines.Count - held;
        return new Check("missed", Ok, lines.Count == 0 ? "none" : $"{missed} missed, {held} held");
    }

    public static Check HistoryCheck(IEnumerable<string> files)
    {
        var count = 0;
        long bytes = 0;
        foreach (var f in files)
        {
            count++;
            try
            {
                bytes += new FileInfo(f).Length;
            }
            catch (IOException)
            {
            }
        }
        return new Check("history", Ok, $"{count} file{(count == 1 ? "" : "s")}, {FormatBytes(bytes)}");
    }

    /// <summary>Judge a rendered WAV from its first bytes and its length: RIFF/WAVE and more than a header.</summary>
    public static Check WavCheck(byte[]? head, long length)
    {
        if (head is null || length <= 0) return new Check("audio-check", Fail, "say rendered nothing");
        var ok = head.Length >= 12
            && Encoding.ASCII.GetString(head, 0, 4) == "RIFF"
            && Encoding.ASCII.GetString(head, 8, 4) == "WAVE"
            && length > 44;
        return ok
            ? new Check("audio-check", Ok, $"say rendered a {FormatBytes(length)} WAV")
            : new Check("audio-check", Fail, $"say output is not a WAV with audio ({length} bytes)");
    }

    public static string FormatDuration(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays}d {t.Hours}h";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h {t.Minutes}m";
        if (t.TotalMinutes >= 1) return $"{(int)t.TotalMinutes}m {t.Seconds}s";
        return $"{(int)t.TotalSeconds}s";
    }

    public static string FormatBytes(long bytes) =>
        bytes >= 1024 * 1024
            ? (bytes / (1024.0 * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " MiB"
            : bytes >= 1024
                ? (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KiB"
                : $"{bytes} B";

    // ---- probes (read the machine) ------------------------------------------------------------------

    static Check AudioSelfCheck()
    {
        if (!File.Exists(Synth.SayPath)) return new Check("audio-check", Fail, $"no say at {Synth.SayPath}");
        var tmp = Path.Combine(Path.GetTempPath(), $"auto-speech-doctor-{Environment.ProcessId}-{Guid.NewGuid():N}.wav");
        try
        {
            Client.Run(Synth.SayPath, "-o", tmp, $"--data-format=LEI16@{Wav.SampleRate}", "auto-speech doctor check");
            if (!File.Exists(tmp)) return WavCheck(null, 0);
            var length = new FileInfo(tmp).Length;
            var head = new byte[12];
            using (var fs = File.OpenRead(tmp))
            {
                var n = fs.Read(head, 0, head.Length);
                if (n < head.Length) head = head[..n];
            }
            return WavCheck(head, length);
        }
        catch (IOException e)
        {
            return new Check("audio-check", Fail, $"could not read the rendered file: {e.Message}");
        }
        finally
        {
            try
            {
                File.Delete(tmp);
            }
            catch (IOException)
            {
            }
        }
    }

    static string? ReadSwitchAudioSource()
    {
        var exe = SwitchAudioSourcePaths.FirstOrDefault(File.Exists);
        return exe is null ? null : Client.Run(exe, "-c", "-t", "output");
    }

    static string? ReadSystemProfiler() =>
        File.Exists("/usr/sbin/system_profiler") ? Client.Run("/usr/sbin/system_profiler", "SPAudioDataType") : null;

    static string? ReadText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    static bool SocketExists(string path) => File.Exists(path);

    public static bool ProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    static List<string> ListFiles(string dir, bool recursive)
    {
        try
        {
            return Directory.Exists(dir)
                ? Directory.EnumerateFiles(dir, "*", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly).ToList()
                : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}

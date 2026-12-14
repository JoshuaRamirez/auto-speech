using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

/// <summary>The daemon's history export goes through SpeechHistory, the one writer: say markup stripped from
/// the text, eviction in decimal GB (10^9 bytes, as speech_history.py), and the history lock held.</summary>
[Collection("env")]
public sealed class HistoryExportTests : IDisposable
{
    static readonly string[] Vars = ["AUTO_SPEECH_TMP_ROOT", "AUTO_SPEECH_HOME", "AUTO_SPEECH_HISTORY_DIR", "AUTO_SPEECH_HISTORY_CONFIG"];
    readonly string _root = Path.Combine(Path.GetTempPath(), "as-hexp-" + Guid.NewGuid().ToString("N")[..8]);
    readonly Dictionary<string, string?> _old = [];

    string HistoryDir => Path.Combine(_root, "history");
    string ConfigFile => Path.Combine(_root, "history.toml");

    public HistoryExportTests()
    {
        Directory.CreateDirectory(_root);
        foreach (var v in Vars) _old[v] = Environment.GetEnvironmentVariable(v);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_TMP_ROOT", _root);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_HOME", Path.Combine(_root, "home"));
        Environment.SetEnvironmentVariable("AUTO_SPEECH_HISTORY_DIR", HistoryDir);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_HISTORY_CONFIG", ConfigFile);
    }

    public void Dispose()
    {
        foreach (var (k, v) in _old) Environment.SetEnvironmentVariable(k, v);
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    static Line MarkedLine() => new()
    {
        LineId = "hist-markup",
        Text = "[[rate 180]] Hello [[slnc 300]] there.",
        Spoken = "Desk here, [[rate 180]] Hello [[slnc 300]] there.",
        Priority = 2,
        SessionId = "sess-h",
    };

    [Fact]
    public void Export_strips_say_markup_and_keeps_heard_and_cut_short()
    {
        var wav = History.Export(MarkedLine(), new short[4800], 120, cutShort: true, History.Load());
        Assert.NotNull(wav);
        Assert.StartsWith(HistoryDir, wav);
        var wavBytes = File.ReadAllBytes(wav!);
        Assert.Equal(48000u, BinaryPrimitives.ReadUInt32LittleEndian(wavBytes.AsSpan(24, 4)));
        var sidecar = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.ChangeExtension(wav!, ".json")))!;
        Assert.Equal("Desk here, Hello there.", (string?)sidecar["text"]);
        Assert.DoesNotContain("[[", (string?)sidecar["text"]);
        Assert.Equal(120, (long)sidecar["heard_ms"]!);
        Assert.True((bool)sidecar["cut_short"]!);
        Assert.Equal("hist-markup", (string?)sidecar["line_id"]);
        Assert.Equal("explicit", (string?)sidecar["priority_name"]);
        foreach (var w in sidecar["word_timings"]!["words"]!.AsArray())
            Assert.DoesNotContain("[[", (string?)w!["w"]);
        // No dot-tmp leftovers once the sidecar is in.
        Assert.Empty(Directory.EnumerateFiles(HistoryDir, ".*.tmp"));
    }

    [Fact]
    public void Export_prunes_in_decimal_gb_not_gib()
    {
        // max_gb 0.0011 is 1,100,000 bytes in GB but 1,181,116 in GiB. An old line of 1,140,000 bytes plus the
        // new one sits between the two: only the decimal reading evicts it.
        File.WriteAllText(ConfigFile, "[history]\nmax_gb = 0.0011\n");
        Directory.CreateDirectory(HistoryDir);
        var old = Path.Combine(HistoryDir, "20000101-000000-000-aaaaaaaa");
        File.WriteAllBytes(old + ".wav", new byte[1_139_000]);
        File.WriteAllBytes(old + ".json", new byte[1_000]);

        var wav = History.Export(MarkedLine(), new short[2400], 50, cutShort: false, History.Load());
        Assert.NotNull(wav);
        Assert.False(File.Exists(old + ".wav"), "the old line should be evicted at 10^9 bytes per GB");
        Assert.False(File.Exists(old + ".json"));
        Assert.True(File.Exists(wav));
    }

    [Fact]
    public async Task Export_waits_for_the_history_lock()
    {
        Directory.CreateDirectory(HistoryDir);
        using var held = new ManualResetEventSlim();
        var holder = Task.Run(() => Files.WithLock(HistoryDir + Path.DirectorySeparatorChar, () =>
        {
            held.Set();
            Thread.Sleep(600);
        }));
        Assert.True(held.Wait(5000));
        var sw = Stopwatch.StartNew();
        var wav = History.Export(MarkedLine(), new short[2400], 50, cutShort: false, History.Load());
        sw.Stop();
        await holder;
        Assert.NotNull(wav);
        Assert.True(sw.ElapsedMilliseconds >= 400, $"export did not wait for the lock ({sw.ElapsedMilliseconds} ms)");
    }

    [Fact]
    public void Export_writes_nothing_when_history_is_off()
    {
        File.WriteAllText(ConfigFile, "[history]\nenabled = false\n");
        Assert.Null(History.Export(MarkedLine(), new short[2400], 50, cutShort: false, History.Load()));
        Assert.False(Directory.Exists(HistoryDir) && Directory.EnumerateFiles(HistoryDir, "*.wav").Any());
    }
}

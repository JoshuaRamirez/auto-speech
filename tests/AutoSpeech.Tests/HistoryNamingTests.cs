namespace AutoSpeech.Tests;

/// <summary>History files are named by UTC time, as the Python wrote them, so a name sort is spoken order
/// across the cutover (local-time names sorted before the older UTC-named Python files).</summary>
[Collection("env")]
public sealed class HistoryNamingTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "as-hist-" + Guid.NewGuid().ToString("N")[..8]);
    readonly string? _oldTmp = Environment.GetEnvironmentVariable("AUTO_SPEECH_TMP_ROOT");
    readonly string? _oldHome = Environment.GetEnvironmentVariable("AUTO_SPEECH_HOME");
    readonly string? _oldHistDir = Environment.GetEnvironmentVariable("AUTO_SPEECH_HISTORY_DIR");
    readonly string? _oldHistConfig = Environment.GetEnvironmentVariable("AUTO_SPEECH_HISTORY_CONFIG");

    public HistoryNamingTests()
    {
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_TMP_ROOT", _root);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_HOME", Path.Combine(_root, "home"));
        // Export honours these: pin them inside the scratch root so the real history is never written or pruned.
        Environment.SetEnvironmentVariable("AUTO_SPEECH_HISTORY_DIR", Path.Combine(_root, "history"));
        Environment.SetEnvironmentVariable("AUTO_SPEECH_HISTORY_CONFIG", Path.Combine(_root, "history.toml"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("AUTO_SPEECH_TMP_ROOT", _oldTmp);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_HOME", _oldHome);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_HISTORY_DIR", _oldHistDir);
        Environment.SetEnvironmentVariable("AUTO_SPEECH_HISTORY_CONFIG", _oldHistConfig);
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void Exported_file_name_carries_utc_time_and_sorts_after_an_earlier_utc_name()
    {
        var before = DateTime.UtcNow.AddSeconds(-1);
        var line = new Line { LineId = "hist-utc", Text = "History naming test." };
        var wav = History.Export(line, new short[2400], 100, cutShort: false, History.Load())!;
        var after = DateTime.UtcNow.AddSeconds(1);

        var stamp = DateTime.ParseExact(Path.GetFileName(wav)[..19], "yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(stamp, before, after);

        var earlier = before.AddMinutes(-1).ToString("yyyyMMdd-HHmmss-fff") + "-00000000.json";
        Assert.True(string.CompareOrdinal(Path.GetFileName(wav), earlier) > 0);
    }
}

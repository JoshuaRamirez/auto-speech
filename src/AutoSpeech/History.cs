using System.Globalization;
using System.Text.Json.Nodes;

namespace AutoSpeech;

/// <summary>The speech history: every line played is kept as a WAV and a JSON sidecar in history/,
/// up to max_gb on disk (history.toml), the oldest deleted past it. Cut lines are kept too, marked
/// cut_short with heard_ms, so the history never claims a line was heard in full when it was not.</summary>
public static class History
{
    public sealed record Settings(bool Enabled, double MaxGb, int Keep, bool Player, double Rate, bool ShowList);

    public static Settings Load()
    {
        var t = Toml.Load(Paths.ConfigFile("history.toml"));
        return new Settings(
            t.GetBool("history", "enabled") ?? true,
            t.GetNumber("history", "max_gb") ?? 20,
            (int)(t.GetNumber("history", "keep") ?? 200),
            t.GetBool("history", "player") ?? false,
            t.GetNumber("history", "rate") ?? 1,
            t.GetBool("history", "show_list") ?? false);
    }

    /// <summary>Export on a worker thread so the daemon's actor never waits on the disk.</summary>
    public static void ExportLater(Line line, short[] pcm, long heardMs, bool cutShort)
    {
        var settings = Load();
        if (!settings.Enabled) return;
        _ = Task.Run(() =>
        {
            try { Export(line, pcm, heardMs, cutShort, settings); }
            catch (Exception e) { Daemon.Log($"history export failed for {line.LineId}: {e.Message}"); }
        });
    }

    public static string Export(Line line, short[] pcm, long heardMs, bool cutShort, Settings settings)
    {
        var now = DateTime.Now;
        var id = Guid.NewGuid().ToString("N")[..8];
        // File names carry UTC time (as the Python wrote them) so they sort in spoken order; spoken_at stays local.
        var stem = $"{now.ToUniversalTime():yyyyMMdd-HHmmss-fff}-{id}";
        Directory.CreateDirectory(Paths.HistoryDir);
        var wav = Path.Combine(Paths.HistoryDir, stem + ".wav");
        Wav.WriteMono(wav, pcm);
        var duration = Math.Round(Wav.Seconds(pcm.Length), 3);
        var spoken = line.Spoken ?? line.Text;
        var sidecar = new JsonObject
        {
            ["version"] = 1,
            ["id"] = id,
            ["text"] = spoken,
            ["spoken_at"] = now.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture),
            ["spoken_at_epoch"] = Math.Round(new DateTimeOffset(now).ToUnixTimeMilliseconds() / 1000.0, 3),
            ["sender"] = new JsonObject { ["session_id"] = line.SessionId, ["name"] = line.Sender },
            ["priority"] = line.Priority,
            ["priority_name"] = Line.PriorityName(line.Priority),
            ["duration_seconds"] = duration,
            ["heard_ms"] = heardMs,
            ["cut_short"] = cutShort,
            ["word_timings"] = WordTimings(spoken, duration),
            ["wav"] = stem + ".wav",
            ["voice_id"] = "system",
            ["speed"] = 1.0,
            ["source_hash"] = null,
            ["origin_file"] = line.OriginFile,
            ["line_id"] = line.LineId,
        };
        Files.WriteJson(Path.Combine(Paths.HistoryDir, stem + ".json"), sidecar);
        Prune(settings.MaxGb);
        return wav;
    }

    /// <summary>Estimated word timings: word length in characters plus a pause after commas and
    /// sentence ends, spread over the clip's duration (markers like [[slnc 500]] are skipped).</summary>
    public static JsonObject WordTimings(string text, double duration)
    {
        var words = System.Text.RegularExpressions.Regex.Replace(text, @"\[\[[^\]]*\]\]", " ")
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var weights = words.Select(w => (double)w.Length).ToArray();
        var pauses = words.Select(w => w.EndsWith('.') || w.EndsWith('?') || w.EndsWith('!') ? 3.0 : w.EndsWith(',') || w.EndsWith(';') || w.EndsWith(':') ? 1.5 : 0.0).ToArray();
        var total = weights.Sum() + pauses.Sum();
        var arr = new JsonArray();
        var t = 0.0;
        for (var i = 0; i < words.Length && total > 0; i++)
        {
            var start = t;
            t += weights[i] / total * duration;
            arr.Add((JsonNode)new JsonObject { ["w"] = words[i], ["start"] = Math.Round(start, 3), ["end"] = Math.Round(t, 3) });
            t += pauses[i] / total * duration;
        }
        return new JsonObject
        {
            ["source"] = "estimate",
            ["method"] = "word length in characters, plus a pause after commas and sentence ends, spread over the clip's duration",
            ["words"] = arr,
        };
    }

    /// <summary>Delete the oldest WAV+sidecar pairs until the folder is under max_gb.</summary>
    public static int Prune(double maxGb)
    {
        if (!Directory.Exists(Paths.HistoryDir) || maxGb <= 0) return 0;
        var limit = (long)(maxGb * 1024 * 1024 * 1024);
        var files = new DirectoryInfo(Paths.HistoryDir).GetFiles().OrderBy(f => f.Name).ToList();
        var size = files.Sum(f => f.Length);
        var removed = 0;
        foreach (var f in files.Where(f => f.Extension == ".wav"))
        {
            if (size <= limit) break;
            var side = Path.ChangeExtension(f.FullName, ".json");
            size -= f.Length;
            f.Delete();
            if (File.Exists(side)) { size -= new FileInfo(side).Length; File.Delete(side); }
            removed++;
        }
        return removed;
    }

    /// <summary>The sidecars, newest first.</summary>
    public static List<(string SidecarPath, JsonObject Sidecar)> List(int limit)
    {
        if (!Directory.Exists(Paths.HistoryDir)) return [];
        return Directory.EnumerateFiles(Paths.HistoryDir, "*.json")
            .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
            .Take(limit)
            .Select(p => (p, Files.ReadJson(p) as JsonObject))
            .Where(x => x.Item2 is not null)
            .Select(x => (x.p, x.Item2!))
            .ToList();
    }

    /// <summary>Find a history line by its sidecar id, its line_id, or its 1-based recency ordinal.</summary>
    public static (string Wav, string Text)? Find(string key)
    {
        var all = List(int.MaxValue);
        if (int.TryParse(key, out var ordinal) && ordinal >= 1 && ordinal <= all.Count && key.Length < 6)
        {
            var (p, s) = all[ordinal - 1];
            return (Path.Combine(Paths.HistoryDir, Files.Str(s, "wav") ?? ""), Files.Str(s, "text") ?? "");
        }
        foreach (var (_, s) in all)
            if (Files.Str(s, "id") == key || Files.Str(s, "line_id") == key)
                return (Path.Combine(Paths.HistoryDir, Files.Str(s, "wav") ?? ""), Files.Str(s, "text") ?? "");
        return null;
    }
}

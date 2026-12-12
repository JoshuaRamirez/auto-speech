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
        // One reader of history.toml: SpeechHistory's (it honours $AUTO_SPEECH_HISTORY_CONFIG and checks values).
        var s = SpeechHistory.LoadSettings();
        return new Settings(s.Enabled, s.MaxGb, s.Keep, s.Player, s.Rate, s.ShowList);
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

    /// <summary>Archive a played line through <see cref="SpeechHistory"/>, the one writer of the history: say's
    /// [[rate N]] / [[slnc N]] markup stripped from the text, eviction in decimal GB (1 GB = 10^9 bytes) and the
    /// history lock held, exactly as <c>speak</c> and the hooks archive. Null when the history is off or the
    /// disk refused.</summary>
    public static string? Export(Line line, short[] pcm, long heardMs, bool cutShort, Settings settings)
    {
        if (!settings.Enabled) return null;
        var meta = new JsonObject
        {
            ["text"] = line.Spoken ?? line.Text,
            ["session_id"] = line.SessionId,
            ["sender"] = line.Sender,
            ["priority"] = line.Priority,
            ["voice_id"] = "system",
            ["speed"] = 1.0,
            ["origin_file"] = line.OriginFile,
            ["line_id"] = line.LineId,
        };
        var extra = new JsonObject { ["heard_ms"] = heardMs, ["cut_short"] = cutShort };
        // The voice the clip actually came out in (VoiceCheck): its name, the check's verdict, pitch and renders.
        if (line.Voice is { } v)
        {
            extra["voice"] = v.Name;
            extra["voice_check"] = v.Result.ToString().ToLowerInvariant();
            extra["voice_pitch_hz"] = v.PitchHz;
            extra["voice_renders"] = v.Tries;
        }
        return SpeechHistory.ArchivePcm(pcm, meta, settings.MaxGb, extra);
    }

    /// <summary>The sidecars, newest first.</summary>
    public static List<(string SidecarPath, JsonObject Sidecar)> List(int limit)
    {
        if (!Directory.Exists(SpeechHistory.Dir)) return [];
        return Directory.EnumerateFiles(SpeechHistory.Dir, "*.json")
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
            return (Path.Combine(SpeechHistory.Dir, Files.Str(s, "wav") ?? ""), Files.Str(s, "text") ?? "");
        }
        foreach (var (_, s) in all)
            if (Files.Str(s, "id") == key || Files.Str(s, "line_id") == key)
                return (Path.Combine(SpeechHistory.Dir, Files.Str(s, "wav") ?? ""), Files.Str(s, "text") ?? "");
        return null;
    }
}

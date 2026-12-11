using System.Text.Json.Nodes;

namespace AutoSpeech;

/// <summary>The line ledger (lines.json): every line id the daemon was given and what became of it.
/// queued -> playing -> done, or dropped (with a reason). The Desk reads this file to prove a line
/// was heard, so its shape is kept as the old daemon wrote it. A line id that is queued, playing, or
/// done within the last day is not queued again; a dropped one may be.</summary>
public static class Ledger
{
    public const int MaxLines = 2000;
    public const double DedupDoneSeconds = 86400;
    const int TextPreview = 60;

    static readonly object Gate = new();

    public static JsonObject? Get(string lineId)
    {
        lock (Gate)
        {
            return Load().FirstOrDefault(l => Files.Str(l, "line_id") == lineId)?.DeepClone() as JsonObject;
        }
    }

    /// <summary>Admit a line id. Returns null when admitted (new or re-admitted after a drop), or the
    /// existing record when it blocks (already queued, playing, or done recently).</summary>
    public static JsonObject? Admit(string lineId, string text, double now)
    {
        lock (Gate)
        {
            var lines = Load();
            var rec = lines.FirstOrDefault(l => Files.Str(l, "line_id") == lineId);
            if (rec is not null)
            {
                var state = Files.Str(rec, "state");
                var doneAt = Files.Num(rec, "done_at");
                if (state is "queued" or "playing" || (state == "done" && doneAt is not null && now - doneAt < DedupDoneSeconds))
                {
                    rec["sends"] = (int)(Files.Num(rec, "sends") ?? 1) + 1;
                    Save(lines);
                    return (JsonObject)rec.DeepClone();
                }
                lines.Remove(rec);
            }
            lines.Add(new JsonObject
            {
                ["line_id"] = lineId,
                ["state"] = "queued",
                ["text"] = text.Length > TextPreview ? text[..TextPreview] : text,
                ["queued_at"] = now,
                ["synth_started"] = null,
                ["playing_at"] = null,
                ["done_at"] = null,
                ["dropped_at"] = null,
                ["reason"] = "",
                ["sends"] = 1,
                ["plays"] = 0,
                ["retries"] = 0,
                ["missed_id"] = "",
                ["in_pass"] = false,
            });
            Trim(lines);
            Save(lines);
            return null;
        }
    }

    public static void SynthStarted(string lineId) => Move(lineId, (r, now) =>
    {
        if (Files.Str(r, "state") == "queued" && Files.Num(r, "synth_started") is null) r["synth_started"] = now;
    });

    public static void Playing(string lineId, long durationMs = 0) => Move(lineId, (r, now) =>
    {
        if (Files.Str(r, "state") is "queued" or "playing")
        {
            r["state"] = "playing";
            r["playing_at"] = now;
            r["plays"] = (int)(Files.Num(r, "plays") ?? 0) + 1;
            r["duration_ms"] = durationMs;
        }
    });

    public static void Done(string lineId, long heardMs) => Move(lineId, (r, now) =>
    {
        r["state"] = "done";
        r["done_at"] = now;
        r["reason"] = "";
        r["in_pass"] = false;
        r["heard_ms"] = heardMs;
        r["cut_short"] = false;
    });

    /// <summary>A line that did not finish: dropped, with how much of it was heard. Cut short when some of it was heard,
    /// unless <paramref name="cutShort"/> says otherwise (a line playing when its daemon died is cut short even when
    /// no position was recorded yet).</summary>
    public static void Dropped(string lineId, string reason, long heardMs = 0, string missedId = "", bool? cutShort = null) => Move(lineId, (r, now) =>
    {
        if (Files.Str(r, "state") == "done") return;
        r["state"] = "dropped";
        r["dropped_at"] = now;
        r["reason"] = string.IsNullOrEmpty(reason) ? "failed" : reason;
        r["in_pass"] = false;
        r["heard_ms"] = heardMs;
        r["cut_short"] = cutShort ?? heardMs > 0;
        if (!string.IsNullOrEmpty(missedId)) r["missed_id"] = missedId;
    });

    /// <summary>A playing line cut short and put back in the queue (a higher priority took the speaker).</summary>
    public static void Requeued(string lineId, long heardMs) => Move(lineId, (r, now) =>
    {
        if (Files.Str(r, "state") == "done") return;
        r["state"] = "queued";
        r["playing_at"] = null;
        r["retries"] = (int)(Files.Num(r, "retries") ?? 0) + 1;
        r["heard_ms"] = heardMs;
        r["cut_short"] = heardMs > 0;
    });

    public static JsonObject Answer(string lineId)
    {
        var rec = Get(lineId);
        if (rec is null) return new JsonObject { ["id"] = lineId, ["line_id"] = lineId, ["state"] = "unknown" };
        rec["id"] = lineId;
        return rec;
    }

    static void Move(string lineId, Action<JsonObject, double> change)
    {
        if (string.IsNullOrEmpty(lineId)) return;
        lock (Gate)
        {
            var lines = Load();
            var rec = lines.FirstOrDefault(l => Files.Str(l, "line_id") == lineId);
            if (rec is null) return;
            change(rec, Files.Now());
            Save(lines);
        }
    }

    static void Trim(List<JsonObject> lines)
    {
        while (lines.Count > MaxLines)
        {
            var settled = lines.FirstOrDefault(l => Files.Str(l, "state") is "done" or "dropped");
            lines.Remove(settled ?? lines[0]);
        }
    }

    public static List<JsonObject> Load()
    {
        var root = Files.ReadJson(Paths.LinesFile);
        var arr = root?["lines"] as JsonArray;
        return arr is null ? [] : arr.OfType<JsonObject>().Select(o => (JsonObject)o.DeepClone()).ToList();
    }

    static void Save(List<JsonObject> lines)
    {
        var arr = new JsonArray();
        foreach (var l in lines) arr.Add(l.DeepClone());
        Files.WriteJson(Paths.LinesFile, new JsonObject { ["lines"] = arr });
    }
}

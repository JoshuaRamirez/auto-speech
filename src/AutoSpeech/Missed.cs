using System.Text.Json.Nodes;

namespace AutoSpeech;

/// <summary>The missed list (missed.json): lines that did not play. "held" while another app's sound
/// holds them; "missed" once they waited too long, went stale, or were cut. Entries older than a day
/// are forgotten. Lines are taken off once they are played again. Locked with missed.json.lock (the
/// Desk takes the same lock).</summary>
public static class Missed
{
    public const double MaxAgeSeconds = 24 * 3600;
    public const string Held = "held";
    public const string MissedStatus = "missed";

    public static List<JsonObject> Load()
    {
        var arr = Files.ReadJson(Paths.MissedFile)?["lines"] as JsonArray;
        var now = Files.Now();
        return arr is null
            ? []
            : arr.OfType<JsonObject>()
                .Select(o => (JsonObject)o.DeepClone())
                .Where(o => now - (Files.Num(o, "queued_at") ?? now) < MaxAgeSeconds)
                .ToList();
    }

    static void Save(List<JsonObject> lines)
    {
        var arr = new JsonArray();
        foreach (var l in lines) arr.Add(l.DeepClone());
        Files.WriteJson(Paths.MissedFile, new JsonObject { ["version"] = 1, ["lines"] = arr });
    }

    public static void Update(Action<List<JsonObject>> change) => Files.WithLock(Paths.MissedFile, () =>
    {
        var lines = Load();
        change(lines);
        Save(lines);
    });

    public static string NewId() => Guid.NewGuid().ToString("N")[..8];

    /// <summary>Record a line as held or missed. Returns its missed id.</summary>
    public static string Put(Line line, string status, string reason, IEnumerable<string>? heldFor = null, double? waited = null)
    {
        var id = string.IsNullOrEmpty(line.MissedId) ? NewId() : line.MissedId;
        line.MissedId = id;
        var now = Files.Now();
        Update(lines =>
        {
            lines.RemoveAll(l => Files.Str(l, "id") == id);
            var entry = new JsonObject
            {
                ["id"] = id,
                ["text"] = line.Text,
                ["queued_at"] = line.QueuedAt,
                ["status"] = status,
                ["reason"] = reason,
                ["held_for"] = new JsonArray((heldFor ?? []).Select(h => (JsonNode?)h).ToArray()),
                ["waited_seconds"] = waited ?? now - line.QueuedAt,
                ["missed_at"] = status == MissedStatus ? now : null,
                ["priority"] = line.Priority,
                ["source_hash"] = null,
                ["session_id"] = line.SessionId,
                ["voice_id"] = "system",
                ["speed"] = 1.0,
                ["announced"] = false,
                ["source"] = line.Source,
                ["line_id"] = line.LineId,
                ["origin_file"] = line.OriginFile,
                ["sender"] = line.Sender,
            };
            lines.Add(entry);
        });
        return id;
    }

    /// <summary>Add a line by hand (missed add): the caller's words, kept as missed.</summary>
    public static string Add(string text, string? source, double? at, string? id, string? lineId, string? originFile, string? sessionId)
    {
        var mid = string.IsNullOrWhiteSpace(id) ? NewId() : id.Trim();
        var now = Files.Now();
        Update(lines =>
        {
            lines.RemoveAll(l => Files.Str(l, "id") == mid);
            lines.Add(new JsonObject
            {
                ["id"] = mid,
                ["text"] = text,
                ["queued_at"] = at ?? now,
                ["status"] = MissedStatus,
                ["reason"] = "added",
                ["held_for"] = new JsonArray(),
                ["waited_seconds"] = 0.0,
                ["missed_at"] = now,
                ["priority"] = 2,
                ["source_hash"] = null,
                ["session_id"] = sessionId,
                ["voice_id"] = "system",
                ["speed"] = 1.0,
                ["announced"] = false,
                ["source"] = source,
                ["line_id"] = lineId,
                ["origin_file"] = originFile,
                ["sender"] = source,
            });
        });
        return mid;
    }

    public static void Remove(string id)
    {
        if (string.IsNullOrEmpty(id)) return;
        Update(lines => lines.RemoveAll(l => Files.Str(l, "id") == id));
    }

    public static int Clear()
    {
        var n = 0;
        Update(lines => { n = lines.Count; lines.Clear(); });
        return n;
    }

    /// <summary>Held entries left behind by a daemon that died become missed (on daemon start).</summary>
    public static void SettleHeld(string reason) => Update(lines =>
    {
        foreach (var l in lines.Where(l => Files.Str(l, "status") == Held))
        {
            l["status"] = MissedStatus;
            l["reason"] = reason;
            l["missed_at"] = Files.Now();
        }
    });
}

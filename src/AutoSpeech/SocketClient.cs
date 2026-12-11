using System.Globalization;
using System.Text.Json.Nodes;

namespace AutoSpeech;

/// <summary>Builds the daemon's requests and sends them. One JSON object per request; a key whose value
/// is null is left out, never sent as null. <see cref="Transport"/> lets tests stand in for the socket.</summary>
public static class SocketClient
{
    /// <summary>Test seam: when set, <see cref="Call"/> hands every request to it instead of the socket.</summary>
    public static Func<JsonObject, JsonObject?>? Transport { get; set; }

    /// <summary>A speak request. <paramref name="wav"/> (a full path) makes the line that WAV file instead of
    /// synthesised words; the text then only labels it.</summary>
    public static JsonObject SpeakRequest(string text, int priority, string? sessionId, string? lineId, string? sourceHash, string? source, string? wav = null)
    {
        var req = Request("speak");
        req["text"] = text;
        req["priority"] = priority;
        Put(req, "session_id", sessionId);
        Put(req, "line_id", lineId);
        Put(req, "source_hash", sourceHash);
        Put(req, "source", source);
        Put(req, "wav", wav);
        return req;
    }

    public static JsonObject PlayCacheRequest(string sourceHash, int priority, string? sessionId)
    {
        var req = Request("play_cache");
        req["source_hash"] = sourceHash;
        req["priority"] = priority;
        Put(req, "session_id", sessionId);
        return req;
    }

    public static JsonObject PlayHistoryRequest(string lineId)
    {
        var req = Request("play_history");
        req["line_id"] = lineId;
        return req;
    }

    public static JsonObject ReplayRequest(int ordinal)
    {
        var req = Request("replay");
        req["ordinal"] = ordinal;
        return req;
    }

    public static JsonObject InterruptRequest(string? sessionId, string source)
    {
        var req = Request("interrupt");
        Put(req, "session_id", sessionId);
        req["source"] = source;
        return req;
    }

    /// <summary>A request that is only its action: ping, resume, pause, restart, queue, shutdown,
    /// missed_play, missed_clear.</summary>
    public static JsonObject SimpleRequest(string action) => Request(action);

    public static JsonObject StatusRequest(string? lineId)
    {
        var req = Request("status");
        Put(req, "line_id", lineId);
        return req;
    }

    public static JsonObject MissedAddRequest(string text, string? source, double? at, string? id, string? lineId, string? originFile, string? sessionId)
    {
        var req = Request("missed_add");
        req["text"] = text;
        Put(req, "source", source);
        if (at is double a) req["at"] = a;
        Put(req, "id", id);
        Put(req, "line_id", lineId);
        Put(req, "origin_file", originFile);
        Put(req, "session_id", sessionId);
        return req;
    }

    /// <summary>Parse a seek target: "+N" and "-N" move relative, "N" is an absolute second (not
    /// negative), "end" goes to the end. Empty, NaN and infinite targets are refused.</summary>
    public static bool TryParseSeek(string? target, out JsonObject? request, out string error)
    {
        request = null;
        error = "control: seek requires a target (+N, -N, N, or 'end')";
        var t = target?.Trim() ?? "";
        if (t.Length == 0) return false;
        if (t == "end")
        {
            request = SeekRequest("end", 0);
            return true;
        }
        var relative = t[0] is '+' or '-';
        var number = t[0] == '+' ? t[1..] : t;
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)) return false;
        if (!double.IsFinite(seconds)) return false;
        if (!relative && seconds < 0) return false;
        request = SeekRequest(relative ? "relative" : "absolute", seconds);
        error = "";
        return true;
    }

    /// <summary>True when the daemon accepted the request: status "ok" or "queued".</summary>
    public static bool IsOk(JsonObject? reply)
    {
        var status = Files.Str(reply, "status");
        return status is "ok" or "queued";
    }

    /// <summary>Send one request; null when the daemon cannot be reached. With
    /// <paramref name="ensureDaemon"/> the daemon is started first if it is not answering.</summary>
    public static JsonObject? Call(JsonObject request, bool ensureDaemon = true, int timeoutMs = 5000)
    {
        if (Transport is { } transport) return transport(request);
        return ensureDaemon ? Client.SendEnsuring(request, timeoutMs) : Client.Send(request, timeoutMs);
    }

    static JsonObject SeekRequest(string mode, double seconds)
    {
        var req = Request("seek");
        req["mode"] = mode;
        req["seconds"] = seconds;
        return req;
    }

    static JsonObject Request(string action) => new() { ["action"] = action };

    static void Put(JsonObject req, string key, string? value)
    {
        if (value is not null) req[key] = value;
    }
}

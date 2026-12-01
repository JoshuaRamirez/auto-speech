using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoSpeech;

/// <summary>File helpers: atomic writes, a cross-process lock beside a file, JSON read/write, clocks.</summary>
public static class Files
{
    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    public static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    public static void WriteAtomic(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N")[..6];
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    public static JsonNode? ReadJson(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path);
            return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void WriteJson(string path, JsonNode node) => WriteAtomic(path, node.ToJsonString(Pretty) + "\n");

    public static string ToJson(JsonNode? node, bool indented = false) =>
        node is null ? "null" : node.ToJsonString(indented ? Pretty : null);

    /// <summary>Hold an exclusive lock on <c>path + ".lock"</c> (an flock, the same lock the Desk and the
    /// old Python took) while <paramref name="body"/> runs.</summary>
    public static T WithLock<T>(string path, Func<T> body)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var lockPath = path + ".lock";
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            FileStream? fs = null;
            try
            {
                fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(15);
                continue;
            }
            using (fs)
            {
                return body();
            }
        }
    }

    public static void WithLock(string path, Action body) => WithLock<int>(path, () => { body(); return 0; });

    public static string? Str(JsonNode? node, string key)
    {
        if (node is not JsonObject o || !o.TryGetPropertyValue(key, out var v) || v is null) return null;
        return v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : v.ToJsonString();
    }

    public static double? Num(JsonNode? node, string key)
    {
        if (node is not JsonObject o || !o.TryGetPropertyValue(key, out var v) || v is null) return null;
        return v.GetValueKind() switch
        {
            // In-memory numbers keep their CLR type (int, long), so read them through their JSON text.
            JsonValueKind.Number => v.AsValue().TryGetValue<double>(out var x) ? x
                : double.Parse(v.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture),
            JsonValueKind.String when double.TryParse(v.GetValue<string>(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var d) => d,
            _ => null,
        };
    }

    public static bool? Bool(JsonNode? node, string key)
    {
        if (node is not JsonObject o || !o.TryGetPropertyValue(key, out var v) || v is null) return null;
        return v.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    public static void AppendLog(string path, string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {line}\n");
        }
        catch (IOException)
        {
        }
    }
}

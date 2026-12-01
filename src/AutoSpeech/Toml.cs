using System.Globalization;
using System.Text;

namespace AutoSpeech;

/// <summary>The small TOML subset auto-speech's config files use: [section] and [section.sub] headers,
/// bare or quoted keys, and string, number, boolean and string-array values (arrays may span lines).
/// A document is a map of "section" (or "section.sub") to its key/value map.</summary>
public static class Toml
{
    public sealed class Doc : Dictionary<string, Dictionary<string, object>>
    {
        public Doc() : base(StringComparer.Ordinal) { }

        public Dictionary<string, object> Section(string name)
        {
            if (!TryGetValue(name, out var s)) this[name] = s = new Dictionary<string, object>(StringComparer.Ordinal);
            return s;
        }

        public string? GetString(string section, string key) =>
            TryGetValue(section, out var s) && s.TryGetValue(key, out var v) && v is string str ? str : null;

        public double? GetNumber(string section, string key) =>
            TryGetValue(section, out var s) && s.TryGetValue(key, out var v) && v is double d ? d : null;

        public bool? GetBool(string section, string key) =>
            TryGetValue(section, out var s) && s.TryGetValue(key, out var v) && v is bool b ? b : null;

        public List<string>? GetList(string section, string key) =>
            TryGetValue(section, out var s) && s.TryGetValue(key, out var v) && v is List<string> l ? l : null;
    }

    public static Doc Load(string path)
    {
        try
        {
            return File.Exists(path) ? Parse(File.ReadAllText(path)) : new Doc();
        }
        catch (IOException)
        {
            return new Doc();
        }
    }

    public static Doc Parse(string text)
    {
        var doc = new Doc();
        var section = "";
        var lines = text.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = StripComment(lines[i]).Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim();
                doc.Section(section);
                continue;
            }
            var eq = FindEquals(line);
            if (eq < 0) continue;
            var key = Unquote(line[..eq].Trim());
            var raw = line[(eq + 1)..].Trim();
            if (raw.StartsWith('[') && !BalancedArray(raw))
            {
                var sb = new StringBuilder(raw);
                while (++i < lines.Length)
                {
                    sb.Append(' ').Append(StripComment(lines[i]).Trim());
                    if (BalancedArray(sb.ToString())) break;
                }
                raw = sb.ToString();
            }
            doc.Section(section)[key] = ParseValue(raw);
        }
        return doc;
    }

    static bool BalancedArray(string raw)
    {
        var inStr = false;
        var depth = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c == '\\' && inStr) { i++; continue; }
            if (c == '"') inStr = !inStr;
            else if (!inStr && c == '[') depth++;
            else if (!inStr && c == ']') depth--;
        }
        return depth == 0;
    }

    static int FindEquals(string line)
    {
        var inStr = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') inStr = !inStr;
            else if (line[i] == '=' && !inStr) return i;
        }
        return -1;
    }

    static string StripComment(string line)
    {
        var inStr = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\\' && inStr) { i++; continue; }
            if (c == '"') inStr = !inStr;
            else if (c == '#' && !inStr) return line[..i];
        }
        return line;
    }

    static object ParseValue(string raw)
    {
        if (raw.StartsWith('"')) return Unquote(raw);
        if (raw == "true") return true;
        if (raw == "false") return false;
        if (raw.StartsWith('['))
        {
            var list = new List<string>();
            var inner = raw.Trim()[1..^1];
            var sb = new StringBuilder();
            var inStr = false;
            for (var i = 0; i < inner.Length; i++)
            {
                var c = inner[i];
                if (inStr && c == '\\' && i + 1 < inner.Length) { sb.Append(inner[++i]); continue; }
                if (c == '"')
                {
                    if (inStr) { list.Add(sb.ToString()); sb.Clear(); }
                    inStr = !inStr;
                    continue;
                }
                if (inStr) sb.Append(c);
            }
            return list;
        }
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : raw;
    }

    static string Unquote(string s)
    {
        s = s.Trim();
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
        {
            var inner = s[1..^1];
            var sb = new StringBuilder();
            for (var i = 0; i < inner.Length; i++)
            {
                if (inner[i] == '\\' && i + 1 < inner.Length)
                {
                    var n = inner[++i];
                    sb.Append(n switch { 'n' => '\n', 't' => '\t', _ => n });
                }
                else sb.Append(inner[i]);
            }
            return sb.ToString();
        }
        return s;
    }

    public static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    static string Key(string k) =>
        k.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') && k.Length > 0 ? k : Quote(k);

    public static string Format(object v) => v switch
    {
        string s => Quote(s),
        bool b => b ? "true" : "false",
        double d => d == Math.Floor(d) && Math.Abs(d) < 1e15 ? ((long)d).ToString(CultureInfo.InvariantCulture) : d.ToString("R", CultureInfo.InvariantCulture),
        int i => i.ToString(CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        IEnumerable<string> list => "[" + string.Join(", ", list.Select(Quote)) + "]",
        _ => Quote(v.ToString() ?? ""),
    };

    /// <summary>Write the doc back, keeping a leading comment block if one is given.</summary>
    public static string Serialize(Doc doc, string? headerComment = null)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(headerComment)) sb.Append(headerComment.TrimEnd()).Append('\n');
        foreach (var (section, values) in doc)
        {
            if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
            if (section.Length > 0) sb.Append('[').Append(section).Append("]\n");
            foreach (var (k, v) in values) sb.Append(Key(k)).Append(" = ").Append(Format(v)).Append('\n');
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd() + "\n";
    }

    /// <summary>The comment lines at the top of a file (kept when the file is rewritten).</summary>
    public static string LeadingComments(string path)
    {
        if (!File.Exists(path)) return "";
        var sb = new StringBuilder();
        foreach (var line in File.ReadLines(path))
        {
            if (!line.TrimStart().StartsWith('#')) break;
            sb.Append(line).Append('\n');
        }
        return sb.ToString();
    }

    public static void Save(string path, Doc doc) => Files.WriteAtomic(path, Serialize(doc, LeadingComments(path)));
}

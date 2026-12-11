using System.Globalization;
using System.Text.RegularExpressions;

namespace AutoSpeech;

/// <summary>How much silence the spacing step puts in, from the [spacing] table of autoplay.toml. Every
/// amount is milliseconds of `[[slnc]]`; 0 leaves that kind of pause out. Rate is words a minute for a
/// `[[rate]]` put first when the text has none (0 leaves the voice's own rate).</summary>
public sealed record SpacingSettings
{
    public bool Enabled { get; init; }
    public int Rate { get; init; }
    public int WordGap { get; init; }
    public int Comma { get; init; }
    public int Sentence { get; init; }
    public int Paragraph { get; init; }
    public int Line { get; init; }
    public int Colon { get; init; }
    public int Dash { get; init; }
    public int Phrase { get; init; }
    public IReadOnlyList<string> PhraseWords { get; init; } = [];
    public int BeforeNumber { get; init; }
    public int BeforeQuestion { get; init; }

    /// <summary>Everything off: the base the tests build on.</summary>
    public static readonly SpacingSettings Off = new();

    /// <summary>What he gets with no [spacing] table (chosen by rendering samples, 11 Dec 2026).</summary>
    public static readonly SpacingSettings Default = new()
    {
        Enabled = true,
        Rate = 165,
        WordGap = 0,
        Comma = 250,
        Sentence = 600,
        Paragraph = 1500,
        Line = 500,
        Colon = 400,
        Dash = 350,
        Phrase = 150,
        PhraseWords = ["but", "so", "because", "although", "which"],
        BeforeNumber = 100,
        BeforeQuestion = 900,
    };

    public static SpacingSettings Load() => From(Toml.Load(Paths.ConfigFile("autoplay.toml")));

    public static SpacingSettings From(Toml.Doc doc)
    {
        var d = Default;
        int N(string key, int fallback) =>
            doc.GetNumber("spacing", key) is double v ? (int)Math.Clamp(Math.Round(v), 0, 10_000) : fallback;
        return new SpacingSettings
        {
            Enabled = doc.GetBool("spacing", "enabled") ?? d.Enabled,
            Rate = N("rate", d.Rate),
            WordGap = N("word_gap", d.WordGap),
            Comma = N("comma", d.Comma),
            Sentence = N("sentence", d.Sentence),
            Paragraph = N("paragraph", d.Paragraph),
            Line = N("line", d.Line),
            Colon = N("colon", d.Colon),
            Dash = N("dash", d.Dash),
            Phrase = N("phrase", d.Phrase),
            PhraseWords = doc.GetList("spacing", "phrase_words") ?? d.PhraseWords,
            BeforeNumber = N("before_number", d.BeforeNumber),
            BeforeQuestion = N("before_question", d.BeforeQuestion),
        };
    }
}

/// <summary>The one spacing step every clip goes through before `say` renders it (task:auto-speech-spacing,
/// his words 11 Dec 2026: "put spaces in between words and more after paragraphs, and some after each post
/// comma"). Plain spaces and blank lines make almost no pause in `say`, so this writes real `[[slnc N]]`
/// silences. Text that already carries `[[slnc]]` or `[[rate]]` keeps its own: a pause is never added next to
/// one already there, and a rate only when the text has none. Where two pauses meet, the longer wins.</summary>
public static partial class Spacing
{
    const char PauseOpen = '\u0001', PauseClose = '\u0002', MarkOpen = '\u0003', MarkClose = '\u0004';

    [GeneratedRegex(@"\[\[.*?\]\]", RegexOptions.Singleline)]
    private static partial Regex Marker();

    [GeneratedRegex(@"\[\[\s*rate\s+[0-9.]+\s*\]\]", RegexOptions.IgnoreCase)]
    private static partial Regex RateMarker();

    [GeneratedRegex(@"(?<=[.!])\s+(?=[^.!?\n]*\?\s*$)")]
    private static partial Regex LastQuestion();

    [GeneratedRegex(@"[ \t]*\n[ \t]*\n\s*")]
    private static partial Regex ParagraphBreak();

    [GeneratedRegex(@"[ \t]*(?<!\n)\n(?!\n)")]
    private static partial Regex LineBreak();

    [GeneratedRegex(@"(?<!\b(?:e\.g|i\.e|etc|vs|Mr|Mrs|Ms|Dr|St|No))([.!?…]+[""'”’)\]]*)(?=\s)")]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@",(?=\s)")]
    private static partial Regex Comma();

    [GeneratedRegex(@"[:;](?=\s)")]
    private static partial Regex Colon();

    [GeneratedRegex(@"[ \t]+(?=(?:—|–|--?)[ \t])")]
    private static partial Regex Dash();

    [GeneratedRegex(@"(?<=[A-Za-z,])[ \t]+(?=\d)")]
    private static partial Regex BeforeNumber();

    [GeneratedRegex(@"(?<=[^\s\u0001-\u0004—–-])[ \t]+(?=[^\s\u0001-\u0004—–-])")]
    private static partial Regex WordSpace();

    [GeneratedRegex(@"\u0001(\d+)\u0002(?:[ \t]*\u0001(\d+)\u0002)+")]
    private static partial Regex PauseRun();

    [GeneratedRegex(@"\u0001\d+\u0002[ \t]*(?=\[\[\s*slnc\b)", RegexOptions.IgnoreCase)]
    private static partial Regex PauseBeforeOwn();

    [GeneratedRegex(@"(?<=\[\[\s*slnc\s+\d+\s*\]\][ \t]*)\u0001\d+\u0002[ \t]*", RegexOptions.IgnoreCase)]
    private static partial Regex PauseAfterOwn();

    [GeneratedRegex(@"\u0001(\d+)\u0002")]
    private static partial Regex Pause();

    [GeneratedRegex(@"[ \t]{2,}")]
    private static partial Regex Spaces();

    public static string Apply(string text, SpacingSettings s)
    {
        if (!s.Enabled || string.IsNullOrWhiteSpace(text)) return text;
        var hadRate = RateMarker().IsMatch(text);

        // Markers are set aside so nothing is put inside one ("rate 165" is not a word gap or a number).
        var marks = new List<string>();
        var t = Marker().Replace(text.Replace("\r\n", "\n"), m =>
        {
            marks.Add(m.Value);
            return $"{MarkOpen}{marks.Count - 1}{MarkClose}";
        });

        if (s.BeforeQuestion > 0) t = LastQuestion().Replace(t, $" {P(s.BeforeQuestion)} ", 1);
        if (s.Paragraph > 0) t = ParagraphBreak().Replace(t, $" {P(s.Paragraph)}\n\n");
        if (s.Line > 0) t = LineBreak().Replace(t, $" {P(s.Line)}\n");
        if (s.Sentence > 0) t = SentenceEnd().Replace(t, $"$1 {P(s.Sentence)}");
        if (s.Comma > 0) t = Comma().Replace(t, $", {P(s.Comma)}");
        if (s.Colon > 0) t = Colon().Replace(t, m => $"{m.Value} {P(s.Colon)}");
        if (s.Dash > 0) t = Dash().Replace(t, $" {P(s.Dash)} ");
        if (s.Phrase > 0 && s.PhraseWords.Count > 0)
        {
            var words = string.Join("|", s.PhraseWords.Where(w => w.Length > 0).Select(Regex.Escape));
            if (words.Length > 0)
                t = Regex.Replace(t, $@"(?<=\w)[ \t]+(?=(?:{words})\b)", $" {P(s.Phrase)} ");
        }
        if (s.BeforeNumber > 0) t = BeforeNumber().Replace(t, $" {P(s.BeforeNumber)} ");
        if (s.WordGap > 0) t = WordSpace().Replace(t, $" {P(s.WordGap)} ");

        // Where pauses meet, the longest stands for all of them.
        t = PauseRun().Replace(t, m =>
        {
            var max = m.Groups[1].Captures.Concat(m.Groups[2].Captures).Max(c => int.Parse(c.Value, CultureInfo.InvariantCulture));
            return P(max);
        });

        t = Regex.Replace(t, $@"{MarkOpen}(\d+){MarkClose}", m => marks[int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)]);

        // The text's own silences stand; none is added beside one.
        t = PauseBeforeOwn().Replace(t, "");
        t = PauseAfterOwn().Replace(t, "");

        t = t.Trim();
        t = Regex.Replace(t, @"^\u0001\d+\u0002\s*|\s*\u0001\d+\u0002$", "");
        t = Pause().Replace(t, m => $"[[slnc {m.Groups[1].Value}]]");
        t = Spaces().Replace(t, " ");

        if (s.Rate > 0 && !hadRate) t = $"[[rate {s.Rate}]] " + t;
        return t;
    }

    static string P(int ms) => $"{PauseOpen}{ms}{PauseClose}";

    /// <summary>The spacing his settings give, read fresh for each clip so a change to the file takes at once.
    /// A broken settings file never stops speech: the text goes through unspaced.</summary>
    public static string ForSpeech(string text)
    {
        try { return Apply(text, SpacingSettings.Load()); }
        catch (Exception e) when (e is IOException or FormatException or ArgumentException or RegexMatchTimeoutException)
        {
            Daemon.Log($"spacing skipped: {e.Message}");
            return text;
        }
    }
}

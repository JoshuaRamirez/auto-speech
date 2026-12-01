using System.Text;
using System.Text.RegularExpressions;

namespace AutoSpeech.Tests;

[Collection("env")]
public sealed class SynthSplitTests : IDisposable
{
    readonly TestEnv env = new();

    public void Dispose() => env.Dispose();

    static readonly Regex Rate = new(@"\[\[\s*rate\s+[0-9.]+\s*\]\]", RegexOptions.IgnoreCase);

    static string NoSpace(string s) => Regex.Replace(s, @"\s+", "");

    static string Sentences(int count, string word = "sentence")
    {
        var sb = new StringBuilder();
        for (var i = 0; i < count; i++) sb.Append($"This is {word} number {i} and it carries a few more words. ");
        return sb.ToString().TrimEnd();
    }

    /// <summary>Chunk text with each carried rate prefix taken off (the prefix is a copy, not new text).</summary>
    static string Rejoin(List<string> chunks)
    {
        var sb = new StringBuilder(chunks[0]);
        for (var i = 1; i < chunks.Count; i++)
        {
            var c = chunks[i];
            var m = Rate.Match(c);
            if (m.Success && m.Index == 0) c = c[m.Length..];
            sb.Append(' ').Append(c);
        }
        return sb.ToString();
    }

    [Fact]
    public void Short_text_is_one_chunk_unchanged()
    {
        var text = "[[rate 180]] Hello there. How are you?";
        var chunks = Synth.Split(text);
        Assert.Equal([text], chunks);
    }

    [Fact]
    public void Text_exactly_chunk_chars_is_one_chunk()
    {
        var text = new string('a', Synth.ChunkChars);
        Assert.Single(Synth.Split(text));
    }

    [Fact]
    public void Long_text_splits_into_chunks_under_the_limit()
    {
        var text = Sentences(120);
        Assert.True(text.Length > 3 * Synth.ChunkChars);
        var chunks = Synth.Split(text);
        Assert.True(chunks.Count >= 4, $"expected several chunks, got {chunks.Count}");
        foreach (var c in chunks)
        {
            Assert.True(c.Length <= Synth.ChunkChars, $"chunk of {c.Length} chars");
            Assert.False(string.IsNullOrWhiteSpace(c));
        }
    }

    [Fact]
    public void No_text_is_lost_apart_from_whitespace()
    {
        var text = Sentences(40, "alpha") + "\n\n  Second paragraph begins! Does it survive? Yes…  " + Sentences(40, "beta");
        var chunks = Synth.Split(text);
        Assert.True(chunks.Count > 1);
        Assert.Equal(NoSpace(text), NoSpace(string.Join(" ", chunks)));
    }

    [Fact]
    public void Rate_before_a_split_is_carried_into_the_next_chunk()
    {
        var text = "[[rate 120]] " + Sentences(60);
        var chunks = Synth.Split(text);
        Assert.True(chunks.Count >= 2);
        Assert.StartsWith("[[rate 120]]", chunks[0]);
        foreach (var c in chunks.Skip(1)) Assert.StartsWith("[[rate 120]] ", c);
        Assert.All(chunks, c => Assert.True(c.Length <= Synth.ChunkChars + 20, $"chunk of {c.Length} chars"));
        Assert.Equal(NoSpace(text), NoSpace(Rejoin(chunks)));
    }

    [Fact]
    public void One_sentence_longer_than_the_limit_is_still_split()
    {
        var words = string.Join(" ", Enumerable.Range(0, 600).Select(i => $"word{i}"));
        var chunks = Synth.Split(words);
        Assert.All(chunks, c => Assert.True(c.Length <= Synth.ChunkChars + 20, $"chunk of {c.Length} chars"));
        Assert.Equal(NoSpace(words), NoSpace(string.Join(" ", chunks)));
    }

    [Fact]
    public void Latest_rate_wins_for_later_chunks()
    {
        var text = "[[rate 120]] " + Sentences(30) + " [[rate 200]] Faster now. " + Sentences(30, "fast");
        var chunks = Synth.Split(text);
        Assert.StartsWith("[[rate 120]]", chunks[0]);
        Assert.StartsWith("[[rate 200]] ", chunks[^1]);
        Assert.Equal(NoSpace(text), NoSpace(Rejoin(chunks)));
        foreach (var c in chunks)
        {
            var markers = Rate.Matches(c);
            Assert.True(markers.Count > 0, "every chunk speaks at a known rate here");
        }
    }

    [Fact]
    public void Text_without_rate_gets_no_prefix()
    {
        var chunks = Synth.Split(Sentences(80));
        Assert.All(chunks, c => Assert.DoesNotMatch(Rate, c));
    }
}

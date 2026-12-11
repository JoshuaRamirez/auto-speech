namespace AutoSpeech.Tests;

/// <summary>The spacing step puts real silences into text before `say` renders it (task:auto-speech-spacing):
/// a short pause after a comma, a longer one after a sentence and the longest after a paragraph, and never a
/// second pause where the text already carries its own.</summary>
[Collection("env")]
public sealed class SpacingTests : IDisposable
{
    readonly TestEnv env = new();

    public void Dispose() => env.Dispose();

    /// <summary>Only the three main pauses on, so each expectation reads plainly.</summary>
    static readonly SpacingSettings Basic = SpacingSettings.Off with
    {
        Enabled = true,
        Comma = 250,
        Sentence = 600,
        Paragraph = 1500,
    };

    [Fact]
    public void A_paragraph_with_commas_gets_comma_sentence_and_paragraph_silences()
    {
        var text = "First point, second point. Third, and last.\n\nNew paragraph here.";

        var spaced = Spacing.Apply(text, Basic);

        Assert.Equal(
            "First point, [[slnc 250]] second point. [[slnc 600]] Third, [[slnc 250]] and last. [[slnc 1500]]\n\nNew paragraph here.",
            spaced);
    }

    [Fact]
    public void Text_that_already_pauses_keeps_its_own_and_is_not_paused_twice()
    {
        var text = "[[rate 150]] Hello, [[slnc 400]] world. [[slnc 900]] Next, line.";

        var spaced = Spacing.Apply(text, Basic with { Rate = 170 });

        Assert.Equal("[[rate 150]] Hello, [[slnc 400]] world. [[slnc 900]] Next, [[slnc 250]] line.", spaced);
    }

    [Fact]
    public void A_rate_is_added_only_when_the_text_has_none()
    {
        Assert.Equal("[[rate 170]] Hi there.", Spacing.Apply("Hi there.", Basic with { Rate = 170 }));
        Assert.Equal("[[rate 120]] Hi there.", Spacing.Apply("[[rate 120]] Hi there.", Basic with { Rate = 170 }));
    }

    [Fact]
    public void Pauses_that_meet_take_the_longest_not_the_sum()
    {
        var spaced = Spacing.Apply("It works, but slowly.", Basic with { Phrase = 150, PhraseWords = ["but"] });

        Assert.Equal("It works, [[slnc 250]] but slowly.", spaced);
    }

    [Fact]
    public void Markers_numbers_and_abbreviations_are_left_alone()
    {
        var spaced = Spacing.Apply("[[rate 165]] Pay 1,000 dollars, e.g. now.", Basic);

        Assert.Equal("[[rate 165]] Pay 1,000 dollars, [[slnc 250]] e.g. now.", spaced);
    }

    [Fact]
    public void The_extra_pauses_fall_where_they_are_named()
    {
        var settings = Basic with { Colon = 450, Dash = 350, BeforeNumber = 120, BeforeQuestion = 900, Line = 500 };

        var spaced = Spacing.Apply("Two things: the tests pass — mostly. Item 3 waits\nnext line. Ready to go?", settings);

        Assert.Equal(
            "Two things: [[slnc 450]] the tests pass [[slnc 350]] — mostly. [[slnc 600]] Item [[slnc 120]] 3 waits [[slnc 500]]\nnext line. [[slnc 900]] Ready to go?",
            spaced);
    }

    [Fact]
    public void A_word_gap_puts_a_silence_between_every_word()
    {
        var spaced = Spacing.Apply("One two three.", SpacingSettings.Off with { Enabled = true, WordGap = 60 });

        Assert.Equal("One [[slnc 60]] two [[slnc 60]] three.", spaced);
    }

    [Fact]
    public void Switched_off_the_text_is_unchanged()
    {
        Assert.Equal("Hello, world. Again.", Spacing.Apply("Hello, world. Again.", Basic with { Enabled = false }));
    }

    [Fact]
    public void Settings_are_read_from_the_spacing_table_in_autoplay_toml()
    {
        var doc = Toml.Parse("[spacing]\nenabled = true\ncomma = 300\nsentence = 700\nrate = 160\nphrase_words = [\"but\"]\n");

        var s = SpacingSettings.From(doc);

        Assert.True(s.Enabled);
        Assert.Equal(300, s.Comma);
        Assert.Equal(700, s.Sentence);
        Assert.Equal(160, s.Rate);
        Assert.Equal(SpacingSettings.Default.Paragraph, s.Paragraph);
        Assert.Equal(new[] { "but" }, s.PhraseWords);
    }

    [Fact]
    public void With_no_config_the_defaults_are_on()
    {
        var s = SpacingSettings.Load();

        Assert.True(s.Enabled);
        Assert.Equal(SpacingSettings.Default, s);
    }
}

namespace AutoSpeech.Tests;

/// <summary>Writes the spacing listening samples (task:auto-speech-spacing): the same passage unspaced, with a
/// silence between every word (A), and with the default slower rate and phrase pauses (B). Run on demand with
/// AUTO_SPEECH_SPACING_SAMPLES=&lt;folder&gt;; `say -f` then renders each .txt to a wav. Not in the default run.</summary>
public sealed class SpacingSamples
{
    public const string Passage =
        "Desk here, the spacing change is in. Every clip now pauses after a comma, longer after a sentence, " +
        "and longest after a paragraph. Two things changed: the rate is a little slower, and 3 kinds of break " +
        "get their own pause — so it breathes.\n\n" +
        "The amounts live in autoplay.toml, but you can turn it off. Want me to make the pauses longer?";

    [Fact]
    [Trait("Category", "Manual")]
    public void Write_the_listening_samples()
    {
        var dir = Environment.GetEnvironmentVariable("AUTO_SPEECH_SPACING_SAMPLES");
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "before.txt"), Passage);
        File.WriteAllText(Path.Combine(dir, "after-a-word-gaps.txt"),
            Spacing.Apply(Passage, SpacingSettings.Default with { Rate = 0, WordGap = 70 }));
        File.WriteAllText(Path.Combine(dir, "after-b-rate-and-phrases.txt"), Spacing.Apply(Passage, SpacingSettings.Default));
    }
}

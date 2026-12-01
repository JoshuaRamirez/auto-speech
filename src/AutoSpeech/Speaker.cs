namespace AutoSpeech;

/// <summary>The daemon's entry to speaker attribution; the rule lives in <see cref="SpeakerAttribution"/>.</summary>
public static class Speaker
{
    public static string? Prefix(string? sessionId, double now) => SpeakerAttribution.Prefix(sessionId, now);

    public static string? NameOf(string? sessionId) => SpeakerAttribution.NameOf(sessionId);
}

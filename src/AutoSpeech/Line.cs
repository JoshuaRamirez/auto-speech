namespace AutoSpeech;

/// <summary>One line of speech as the daemon holds it, from the moment it is queued until it is
/// heard in full, cut short, or set aside.</summary>
public sealed class Line
{
    public required string LineId { get; init; }
    public required string Text { get; set; }
    public int Priority { get; init; } = 2;
    public string? SessionId { get; init; }
    public double QueuedAt { get; init; } = Files.Now();
    public long Seq { get; init; }
    public bool Hold { get; init; } = true;
    public string MissedId { get; set; } = "";
    public string? Source { get; init; }
    public string? OriginFile { get; init; }
    public string? Sender { get; set; }

    /// <summary>A WAV already on disk (a history replay, or a speak request's "wav", such as an alarm's siren):
    /// played as it is, nothing to render.</summary>
    public string? WavPath { get; init; }

    /// <summary>The text actually rendered (speaker name prefixed when the speaker changed).</summary>
    public string? Spoken { get; set; }

    public Task<short[]>? Render { get; set; }
    public long HeardMs { get; set; }
    public double HoldStartedAt { get; set; }
    public List<string> HeldFor { get; set; } = [];

    /// <summary>The voice the rendered clip came out in, set when its render finishes (null for a WAV played as is).</summary>
    public VoiceCheck.Outcome? Voice { get; set; }

    public static string PriorityName(int p) => p switch
    {
        0 => "alarm",
        1 => "user_interrupt",
        2 => "explicit",
        3 => "autoplay",
        4 => "narration",
        _ => "explicit",
    };
}

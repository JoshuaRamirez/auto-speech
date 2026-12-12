using System.Diagnostics;
using System.Xml.Linq;

namespace AutoSpeech;

/// <summary>Checks that a clip `say` rendered is in the system default voice. With no -v, `say` speaks in the
/// Spoken Content default (here a Siri voice, com.apple.siri.natural.Aaron); when it cannot load that voice it
/// falls back, silently and with exit 0, to compact Samantha, the old voice heard on 11 Dec 2026 at 16:59.
/// `say` names neither, so the check is by ear, in numbers: the clip's median pitch against two reference
/// renders of one probe sentence, one with the default voice and one with Samantha. The references are
/// rendered to files and never played; the -v Samantha probe is the only -v this program uses, and nothing
/// rendered with it is ever spoken.</summary>
public static class VoiceCheck
{
    public enum Verdict { Default, Fallback, Unchecked }

    /// <summary>What the check found for one rendered clip: the default voice's name (from Spoken Content),
    /// the verdict, the clip's median pitch, and how many renders it took.</summary>
    public sealed record Outcome(string Name, Verdict Result, double PitchHz, int Tries);

    public const string FallbackVoice = "Samantha";
    public const int MaxTries = 3;

    /// <summary>Fewer voiced frames than this ("Yes.") and the clip is not judged.</summary>
    public const int MinVoicedFrames = 10;

    /// <summary>References nearer than this in log pitch (about 20%) cannot tell the voices apart.</summary>
    const double MinSeparation = 0.2;

    const string Probe = "This is the voice check. All seven boards are open, together in one window, with thumbnails down the side.";

    static readonly SemaphoreSlim RefGate = new(1, 1);
    static readonly object Sync = new();
    static (string Voice, double DefaultHz, double FallbackHz)? _refs;
    static Task? _warming;
    static (string Name, DateTime At)? _name;

    /// <summary>Forget the cached references and voice name (tests).</summary>
    public static void Reset()
    {
        lock (Sync) { _refs = null; _warming = null; _name = null; }
    }

    /// <summary>Start making the references in the background (the daemon calls this at start), unless they
    /// are made for the current default voice or already being made. A clip never waits for them.</summary>
    public static Task Warm()
    {
        lock (Sync)
        {
            if (_warming is { IsCompleted: false }) return _warming;
            if (_refs is { } r && r.Voice == DefaultVoiceName()) return Task.CompletedTask;
            _warming = Task.Run(async () =>
            {
                try { await ReferencesAsync(CancellationToken.None); }
                catch (Exception e) { Daemon.Log($"voice check references could not be made: {e.Message}"); }
            });
            return _warming;
        }
    }

    /// <summary>Median pitch (Hz) of the voiced 40 ms frames, by autocorrelation over 60 to 400 Hz, and how many
    /// voiced frames there were. At most ~240 frames are looked at, spread over the clip, so a long clip
    /// costs no more than a short one.</summary>
    public static (double Hz, int Voiced) MedianPitch(short[] pcm, int sampleRate)
    {
        var n = sampleRate / 25;
        var hop = n / 2;
        var frames = Math.Max(0, (pcm.Length - n) / hop);
        var stride = Math.Max(1, frames / 240);
        var lo = sampleRate / 400;
        var hi = sampleRate / 60;
        var f0 = new List<double>();
        for (var f = 0; f < frames; f += stride)
        {
            var at = f * hop;
            double e0 = 0;
            for (var i = 0; i < n; i++) e0 += (double)pcm[at + i] * pcm[at + i];
            if (Math.Sqrt(e0 / n) < 500) continue;
            double best = 0;
            var lag = 0;
            for (var k = lo; k < hi; k++)
            {
                double s = 0;
                for (var i = 0; i + k < n; i++) s += (double)pcm[at + i] * pcm[at + i + k];
                if (s > best) { best = s; lag = k; }
            }
            if (lag > 0 && best > 0.4 * e0) f0.Add((double)sampleRate / lag);
        }
        if (f0.Count == 0) return (0, 0);
        f0.Sort();
        return (f0[f0.Count / 2], f0.Count);
    }

    /// <summary>Default when the pitch is nearer the default voice's reference, Fallback when nearer Samantha's;
    /// Unchecked when the references are too close to tell apart or the clip has too little voiced speech.</summary>
    public static Verdict Judge(double hz, int voiced, double defaultHz, double fallbackHz)
    {
        if (voiced < MinVoicedFrames || hz <= 0 || defaultHz <= 0 || fallbackHz <= 0) return Verdict.Unchecked;
        if (Math.Abs(Math.Log(defaultHz / fallbackHz)) < MinSeparation) return Verdict.Unchecked;
        return Math.Abs(Math.Log(hz / defaultHz)) <= Math.Abs(Math.Log(hz / fallbackHz)) ? Verdict.Default : Verdict.Fallback;
    }

    /// <summary>Check one rendered clip against the references made so far. Never waits for them and never
    /// throws: with no references yet (they are started here if need be) or a check that cannot run, the
    /// clip is Unchecked.</summary>
    public static Task<(Verdict Result, double Hz)> CheckAsync(short[] pcm, CancellationToken ct)
    {
        try
        {
            var (hz, voiced) = MedianPitch(pcm, Wav.SampleRate);
            var refs = _refs;
            if (refs is null || refs.Value.Voice != DefaultVoiceName())
            {
                Warm();
                return Task.FromResult((Verdict.Unchecked, hz));
            }
            return Task.FromResult((Judge(hz, voiced, refs.Value.DefaultHz, refs.Value.FallbackHz), hz));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Daemon.Log($"voice check could not run: {e.Message}");
            return Task.FromResult((Verdict.Unchecked, 0.0));
        }
    }

    /// <summary>The default voice's and Samantha's probe pitches, rendered once and kept until the default voice
    /// changes. The default probe is rendered up to <see cref="MaxTries"/> times, since it can fall back too:
    /// the first that sounds unlike Samantha is the reference. Null when no reference could be made.</summary>
    static async Task<(string Voice, double DefaultHz, double FallbackHz)?> ReferencesAsync(CancellationToken ct)
    {
        var voice = DefaultVoiceName();
        if (_refs is { } r && r.Voice == voice) return r;
        await RefGate.WaitAsync(ct);
        try
        {
            if (_refs is { } again && again.Voice == voice) return again;
            var fallback = MedianPitch(await Synth.RenderProbeAsync(Probe, FallbackVoice, ct), Wav.SampleRate).Hz;
            double def = 0;
            for (var i = 0; i < MaxTries; i++)
            {
                def = MedianPitch(await Synth.RenderProbeAsync(Probe, null, ct), Wav.SampleRate).Hz;
                if (fallback <= 0 || def <= 0 || Math.Abs(Math.Log(def / fallback)) >= MinSeparation) break;
            }
            if (fallback <= 0 || def <= 0) return null;
            _refs = (voice, def, fallback);
            Daemon.Log($"voice check references: default {voice} {def:0} Hz, fallback {FallbackVoice} {fallback:0} Hz");
            return _refs;
        }
        finally { RefGate.Release(); }
    }

    /// <summary>The Spoken Content default voice for English, as macOS keeps it in com.apple.Accessibility
    /// (SpokenContentDefaultVoiceSelectionsByLanguage); "system default" when it cannot be read. Read at most
    /// once a minute.</summary>
    public static string DefaultVoiceName()
    {
        lock (Sync)
            if (_name is { } n && DateTime.UtcNow - n.At < TimeSpan.FromMinutes(1)) return n.Name;
        var name = ReadDefaultVoiceName();
        lock (Sync) _name = (name, DateTime.UtcNow);
        return name;
    }

    static string ReadDefaultVoiceName()
    {
        try
        {
            var psi = new ProcessStartInfo("/usr/bin/defaults") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in new[] { "export", "com.apple.Accessibility", "-" }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return "system default";
            var xml = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(5000)) { try { p.Kill(); } catch (InvalidOperationException) { } return "system default"; }
            return DefaultVoiceFrom(xml, "en") ?? "system default";
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return "system default";
        }
    }

    /// <summary>The voiceId chosen for <paramref name="language"/> in a com.apple.Accessibility plist: the
    /// selections array alternates a language string and its selection dict.</summary>
    public static string? DefaultVoiceFrom(string plistXml, string language)
    {
        var root = XDocument.Parse(plistXml).Root?.Element("dict");
        if (root is null) return null;
        var keys = root.Elements().ToList();
        var at = keys.FindIndex(e => e.Name == "key" && e.Value == "SpokenContentDefaultVoiceSelectionsByLanguage");
        if (at < 0 || at + 1 >= keys.Count || keys[at + 1].Name != "array") return null;
        var items = keys[at + 1].Elements().ToList();
        for (var i = 0; i + 1 < items.Count; i++)
        {
            if (items[i].Name != "string" || items[i].Value != language || items[i + 1].Name != "dict") continue;
            var sel = items[i + 1].Elements().ToList();
            var v = sel.FindIndex(e => e.Name == "key" && e.Value == "voiceId");
            if (v >= 0 && v + 1 < sel.Count) return sel[v + 1].Value;
        }
        return null;
    }
}

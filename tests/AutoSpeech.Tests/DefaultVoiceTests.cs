using System.Diagnostics;

namespace AutoSpeech.Tests;

/// <summary>11 Dec 2026, 16:59: one autoplay clip came out in compact Samantha, the old voice `say` falls
/// back to when it cannot load the Spoken Content default (a Siri voice). Every clip must be in the
/// system default voice. These tests only render to files; nothing is played.</summary>
[Collection("env")]
public sealed class DefaultVoiceTests : IDisposable
{
    readonly TestEnv env = new();
    readonly string _dir = Path.Combine(Path.GetTempPath(), "as-voice-" + Guid.NewGuid().ToString("N")[..8]);
    readonly string _oldSay = Synth.SayPath;

    const string Text = "All seven boards are open in Preview, together in one window with thumbnails down the side.";

    public DefaultVoiceTests()
    {
        Directory.CreateDirectory(_dir);
        VoiceCheck.Reset();
    }

    public void Dispose()
    {
        Synth.SayPath = _oldSay;
        VoiceCheck.Reset();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
        env.Dispose();
    }

    /// <summary>The stand-in's default voice: a voice on every Mac and nothing like Samantha, so the test holds
    /// whatever this machine's own default is (a CI runner's default sounds like Samantha).</summary>
    const string StandInDefault = "Fred";

    /// <summary>A `say` whose default (no -v) is <see cref="StandInDefault"/>, and that renders its first clip in
    /// Samantha, as the failing call did. Calls naming a voice (the fallback probe) and the voice check's own
    /// probe sentence are passed through as they are.</summary>
    string SayFallingBackOnce()
    {
        var marker = Path.Combine(_dir, "fell-back");
        var script = Path.Combine(_dir, "say");
        File.WriteAllText(script,
            "#!/bin/bash\n" +
            "file=''; named=0; prev=''\n" +
            "for a in \"$@\"; do [[ $prev == -f ]] && file=$a; [[ $a == -v ]] && named=1; prev=$a; done\n" +
            "if (( named )); then exec /usr/bin/say \"$@\"; fi\n" +
            $"if [[ -n $file ]] && ! grep -q 'voice check' \"$file\" && [[ ! -e '{marker}' ]]; then touch '{marker}'; exec /usr/bin/say -v Samantha \"$@\"; fi\n" +
            $"exec /usr/bin/say -v {StandInDefault} \"$@\"\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    static short[] RenderDirect(string? voice)
    {
        var wav = Path.Combine(Path.GetTempPath(), "as-voice-ref-" + Guid.NewGuid().ToString("N")[..8] + ".wav");
        var psi = new ProcessStartInfo("/usr/bin/say") { UseShellExecute = false };
        foreach (var a in new[] { "--file-format=WAVE", $"--data-format=LEI16@{Wav.SampleRate}", "-o", wav }) psi.ArgumentList.Add(a);
        if (voice is not null) { psi.ArgumentList.Add("-v"); psi.ArgumentList.Add(voice); }
        psi.ArgumentList.Add(Text);
        using (var p = Process.Start(psi)!) p.WaitForExit();
        try { return Wav.ReadMono(wav); } finally { File.Delete(wav); }
    }

    /// <summary>Median pitch of the voiced frames, by autocorrelation; written here, apart from the
    /// daemon's own check, so the test does not grade the code with itself.</summary>
    static double Pitch(short[] pcm)
    {
        var sr = Wav.SampleRate;
        var n = sr / 25;
        var f0 = new List<double>();
        for (var at = 0; at + n < pcm.Length; at += n / 2)
        {
            double e0 = 0;
            for (var i = 0; i < n; i++) e0 += (double)pcm[at + i] * pcm[at + i];
            if (Math.Sqrt(e0 / n) < 500) continue;
            var best = 0.0; var lag = 0;
            for (var k = sr / 400; k < sr / 60; k++)
            {
                double s = 0;
                for (var i = 0; i + k < n; i++) s += (double)pcm[at + i] * pcm[at + i + k];
                if (s > best) { best = s; lag = k; }
            }
            if (lag > 0 && best > 0.4 * e0) f0.Add((double)sr / lag);
        }
        f0.Sort();
        return f0.Count == 0 ? 0 : f0[f0.Count / 2];
    }

    [Fact]
    public async Task A_clip_say_rendered_in_the_fallback_voice_is_rendered_again_in_the_default_voice()
    {
        var defaultPitch = Pitch(RenderDirect(StandInDefault));
        var fallbackPitch = Pitch(RenderDirect("Samantha"));

        Synth.SayPath = SayFallingBackOnce();
        await VoiceCheck.Warm();
        var pcm = await Synth.RenderAsync(Text, CancellationToken.None);

        var got = Pitch(pcm);
        Assert.True(Math.Abs(Math.Log(got / defaultPitch)) < Math.Abs(Math.Log(got / fallbackPitch)),
            $"rendered clip pitch {got:0} Hz is nearer Samantha ({fallbackPitch:0} Hz) than the default voice ({defaultPitch:0} Hz)");
    }

    [Fact]
    public async Task The_render_reports_the_default_voice_and_how_many_tries_it_took()
    {
        Synth.SayPath = SayFallingBackOnce();
        await VoiceCheck.Warm();
        var r = await Synth.RenderWithVoiceAsync(Text, CancellationToken.None);
        Assert.Equal(VoiceCheck.Verdict.Default, r.Voice.Result);
        Assert.Equal(2, r.Voice.Tries);
        Assert.False(string.IsNullOrWhiteSpace(r.Voice.Name));
        Assert.DoesNotContain("Samantha", r.Voice.Name);
    }

    [Fact]
    public async Task A_clip_never_waits_for_the_references_and_is_unchecked_until_they_are_made()
    {
        Synth.SayPath = SayFallingBackOnce();
        VoiceCheck.Reset();
        var (result, _) = await VoiceCheck.CheckAsync(new short[Wav.SampleRate], CancellationToken.None);
        Assert.Equal(VoiceCheck.Verdict.Unchecked, result);
        await VoiceCheck.Warm();
    }

    [Fact]
    public void Pitch_of_a_pure_tone_is_its_frequency()
    {
        var sr = Wav.SampleRate;
        var pcm = new short[sr];
        for (var i = 0; i < pcm.Length; i++)
            pcm[i] = (short)(8000 * Math.Sin(2 * Math.PI * 120 * i / sr) + 3000 * Math.Sin(2 * Math.PI * 240 * i / sr));
        Assert.InRange(VoiceCheck.MedianPitch(pcm, sr).Hz, 115, 125);
    }

    [Theory]
    [InlineData(112, VoiceCheck.Verdict.Default)]
    [InlineData(177, VoiceCheck.Verdict.Fallback)]
    public void A_pitch_is_judged_by_the_nearer_reference(double hz, VoiceCheck.Verdict want)
        => Assert.Equal(want, VoiceCheck.Judge(hz, 40, defaultHz: 116, fallbackHz: 176));

    [Fact]
    public void References_too_close_to_tell_apart_leave_the_clip_unchecked()
        => Assert.Equal(VoiceCheck.Verdict.Unchecked, VoiceCheck.Judge(170, 40, defaultHz: 172, fallbackHz: 176));

    [Fact]
    public void Too_little_voiced_speech_leaves_the_clip_unchecked()
        => Assert.Equal(VoiceCheck.Verdict.Unchecked, VoiceCheck.Judge(177, 3, defaultHz: 116, fallbackHz: 176));

    [Fact]
    public void The_default_voice_name_comes_from_spoken_content()
    {
        const string plist = """
            <plist version="1.0"><dict><key>SpokenContentDefaultVoiceSelectionsByLanguage</key><array>
            <string>nb</string><dict><key>_type</key><string>Speech.VoiceSelection</string><key>voiceId</key><string>com.apple.ttsbundle.gryphon-neural_Ingrid_nb-NO_premium</string></dict>
            <string>en</string><dict><key>_type</key><string>Speech.VoiceSelection</string><key>voiceId</key><string>com.apple.siri.natural.Aaron</string></dict>
            </array></dict></plist>
            """;
        Assert.Equal("com.apple.siri.natural.Aaron", VoiceCheck.DefaultVoiceFrom(plist, "en"));
    }

    [Fact]
    public async Task Synth_requests_48khz_wave_from_say()
    {
        var argsFile = Path.Combine(_dir, "say-args.txt");
        var script = Path.Combine(_dir, "say-capture");
        File.WriteAllText(script,
            "#!/bin/bash\n" +
            $"printf '%s\\n' \"$@\" > '{argsFile}'\n" +
            "exec /usr/bin/say \"$@\"\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Synth.SayPath = script;

        var pcm = await Synth.RenderProbeAsync("Testing forty eight kilohertz.", null, CancellationToken.None);
        Assert.NotEmpty(pcm);
        var args = File.ReadAllLines(argsFile);
        Assert.Contains("--file-format=WAVE", args);
        Assert.Contains("--data-format=LEI16@48000", args);
    }
}

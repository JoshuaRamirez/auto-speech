using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace AutoSpeech;

/// <summary>Text to PCM with macOS `say`, the system default voice (no -v), rendered to a WAV at the
/// daemon's one format. Long text is split at paragraph and sentence breaks and the pieces rendered
/// in parallel, each carrying the [[rate N]] in force where it starts, so a long walk-through never
/// hits one giant `say` timeout and [[rate]]/[[slnc]] markers keep their timing.</summary>
public static partial class Synth
{
    public const int ChunkChars = 1200;
    public const int Parallel = 3;
    public static string SayPath = "/usr/bin/say";

    [GeneratedRegex(@"\[\[\s*rate\s+[0-9.]+\s*\]\]", RegexOptions.IgnoreCase)]
    private static partial Regex RateMarker();

    public static async Task<short[]> RenderAsync(string text, CancellationToken ct)
    {
        var chunks = Split(Spacing.ForSpeech(text));
        if (chunks.Count == 1) return await RenderChunkAsync(chunks[0], ct);
        using var gate = new SemaphoreSlim(Parallel);
        var tasks = chunks.Select(async c =>
        {
            await gate.WaitAsync(ct);
            try { return await RenderChunkAsync(c, ct); }
            finally { gate.Release(); }
        }).ToList();
        var parts = await Task.WhenAll(tasks);
        var total = parts.Sum(p => p.Length);
        var all = new short[total];
        var at = 0;
        foreach (var p in parts) { p.CopyTo(all, at); at += p.Length; }
        return all;
    }

    /// <summary>Split at blank lines, then sentence ends, into pieces of at most ~ChunkChars, each
    /// prefixed with the last [[rate N]] seen before it.</summary>
    public static List<string> Split(string text)
    {
        var result = new List<string>();
        if (text.Length <= ChunkChars) { result.Add(text); return result; }
        var sentences = Regex.Split(text, @"(?<=[.!?…])\s+|\n\s*\n").SelectMany(BreakLong);
        var sb = new StringBuilder();
        string? rate = null;
        string? chunkRate = null;
        foreach (var s in sentences)
        {
            if (sb.Length > 0 && sb.Length + s.Length + 1 > ChunkChars)
            {
                result.Add((chunkRate is null ? "" : chunkRate + " ") + sb.ToString().Trim());
                sb.Clear();
                chunkRate = rate;
            }
            sb.Append(s).Append(' ');
            var m = RateMarker().Matches(s);
            if (m.Count > 0) rate = m[^1].Value;
            if (sb.Length == s.Length + 1 && result.Count == 0) chunkRate = null;
        }
        if (sb.Length > 0) result.Add((chunkRate is null ? "" : chunkRate + " ") + sb.ToString().Trim());
        return result;
    }

    /// <summary>A run with no sentence break longer than ChunkChars is cut at the last space before the
    /// limit that is not inside a [[...]] marker (or at the limit when there is none).</summary>
    static IEnumerable<string> BreakLong(string piece)
    {
        while (piece.Length > ChunkChars)
        {
            var cut = -1;
            var depth = 0;
            for (var i = 0; i < ChunkChars; i++)
            {
                if (piece[i] == '[' && i + 1 < piece.Length && piece[i + 1] == '[') depth++;
                else if (piece[i] == ']' && i + 1 < piece.Length && piece[i + 1] == ']') depth = Math.Max(0, depth - 1);
                else if (piece[i] == ' ' && depth == 0) cut = i;
            }
            if (cut <= 0) cut = ChunkChars;
            yield return piece[..cut];
            piece = piece[cut..].TrimStart();
        }
        if (piece.Length > 0) yield return piece;
    }

    static async Task<short[]> RenderChunkAsync(string text, CancellationToken ct)
    {
        Directory.CreateDirectory(Paths.SynthDir);
        var stem = Path.Combine(Paths.SynthDir, "cs_" + Guid.NewGuid().ToString("N")[..10]);
        var txt = stem + ".txt";
        var wav = stem + ".wav";
        await File.WriteAllTextAsync(txt, text, new UTF8Encoding(false), ct);
        try
        {
            var timeout = TimeSpan.FromSeconds(45 + text.Length / 15.0);
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await RunSayAsync(txt, wav, timeout, ct);
                    return Wav.ReadMono(wav);
                }
                catch (TimeoutException) when (attempt < 2)
                {
                    Daemon.Log($"say timed out after {timeout.TotalSeconds:0}s (try {attempt} of 2): {Preview(text)}");
                }
            }
        }
        finally
        {
            TryDelete(txt);
            TryDelete(wav);
        }
    }

    static async Task RunSayAsync(string txtPath, string wavPath, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(SayPath)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var a in new[] { "--file-format=WAVE", $"--data-format=LEI16@{Wav.SampleRate}", "-o", wavPath, "-f", txtPath })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("could not start say");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch (InvalidOperationException) { }
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException();
        }
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"say exited {p.ExitCode}: {(await p.StandardError.ReadToEndAsync(ct)).Trim()}");
    }

    public static string Preview(string text) => text.Length > 50 ? text[..50] + "…" : text;

    static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { }
    }
}

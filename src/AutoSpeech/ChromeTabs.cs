using System.Buffers.Binary;
using System.Text;

namespace AutoSpeech;

/// <summary>Chrome's open tabs, read from its own session files on disk (no Apple Events, no Accessibility, so
/// no permission prompt). Chrome keeps each profile's session as an append-only command log
/// (<c>Profile/Sessions/Session_*</c>, format "SNSS"); replaying the tab, window and navigation commands gives
/// the tabs open now and the page each one shows. The sound gate asks one thing of it: is a meeting site open,
/// so Chrome using the microphone is a call and not dictation or a voice chat.</summary>
public static class ChromeTabs
{
    public const string ChromeDirEnv = "AUTO_SPEECH_CHROME_DIR";

    // SNSS command ids (Chrome's session_service_commands.cc).
    const byte CmdSetTabWindow = 0;
    const byte CmdUpdateTabNavigation = 6;
    const byte CmdSetSelectedNavigationIndex = 7;
    const byte CmdTabClosed = 16;
    const byte CmdWindowClosed = 17;

    static long _reads, _unknowns;

    /// <summary>How many times the session files have been read in this process.</summary>
    public static long Reads => Interlocked.Read(ref _reads);

    /// <summary>How many tab checks ended unreadable (so Chrome's microphone counted as a meeting).</summary>
    public static long Unknowns => Interlocked.Read(ref _unknowns);

    /// <summary>The last read error, or null.</summary>
    public static string? LastError { get; private set; }

    /// <summary>Chrome's data folder (each profile is a folder in it): $AUTO_SPEECH_CHROME_DIR, else
    /// ~/Library/Application Support/Google/Chrome.</summary>
    public static string ChromeDir() =>
        Environment.GetEnvironmentVariable(ChromeDirEnv) is { Length: > 0 } dir ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Application Support", "Google", "Chrome");

    /// <summary>The URL each open tab shows, replayed from one session file's bytes. Pure. A file that is not
    /// SNSS gives nothing; a torn last command (Chrome mid-write) is skipped.</summary>
    public static List<string> OpenTabUrls(ReadOnlySpan<byte> data)
    {
        var urls = new List<string>();
        if (data.Length < 8 || !data[..4].SequenceEqual("SNSS"u8)) return urls;
        // Versions 1 and 3 are plain; 2 and 4 are encrypted and would read as noise.
        int version = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        if (version is not (1 or 3)) throw new InvalidDataException($"session file version {version} is not readable");
        var navigations = new Dictionary<int, Dictionary<int, string>>();
        var selected = new Dictionary<int, int>();
        var tabWindow = new Dictionary<int, int>();
        var closedTabs = new HashSet<int>();
        var closedWindows = new HashSet<int>();
        int pos = 8;
        while (pos + 2 <= data.Length)
        {
            int size = BinaryPrimitives.ReadUInt16LittleEndian(data[pos..]);
            pos += 2;
            if (size == 0 || pos + size > data.Length) break;
            byte id = data[pos];
            var payload = data.Slice(pos + 1, size - 1);
            pos += size;
            switch (id)
            {
                case CmdUpdateTabNavigation when payload.Length >= 16:
                    {
                        // A pickle: 4-byte payload length, tab id, navigation index, then the URL as length + bytes.
                        int tab = BinaryPrimitives.ReadInt32LittleEndian(payload[4..]);
                        int index = BinaryPrimitives.ReadInt32LittleEndian(payload[8..]);
                        int len = BinaryPrimitives.ReadInt32LittleEndian(payload[12..]);
                        if (len < 0 || len > payload.Length - 16) break;
                        if (!navigations.TryGetValue(tab, out var byIndex)) navigations[tab] = byIndex = [];
                        byIndex[index] = Encoding.UTF8.GetString(payload.Slice(16, len));
                        closedTabs.Remove(tab);
                        break;
                    }
                case CmdSetSelectedNavigationIndex when payload.Length >= 8:
                    selected[BinaryPrimitives.ReadInt32LittleEndian(payload)] = BinaryPrimitives.ReadInt32LittleEndian(payload[4..]);
                    break;
                case CmdSetTabWindow when payload.Length >= 8:
                    tabWindow[BinaryPrimitives.ReadInt32LittleEndian(payload[4..])] = BinaryPrimitives.ReadInt32LittleEndian(payload);
                    break;
                case CmdTabClosed when payload.Length >= 4:
                    closedTabs.Add(BinaryPrimitives.ReadInt32LittleEndian(payload));
                    break;
                case CmdWindowClosed when payload.Length >= 4:
                    closedWindows.Add(BinaryPrimitives.ReadInt32LittleEndian(payload));
                    break;
            }
        }
        foreach (var (tab, byIndex) in navigations)
        {
            if (closedTabs.Contains(tab)) continue;
            if (tabWindow.TryGetValue(tab, out var window) && closedWindows.Contains(window)) continue;
            var url = selected.TryGetValue(tab, out var index) && byIndex.TryGetValue(index, out var shown)
                ? shown : byIndex[byIndex.Keys.Max()];
            urls.Add(url);
        }
        return urls;
    }

    /// <summary>Whether a URL is on one of the meeting sites: its host is a site or a subdomain of one
    /// ("zoom.us" covers "app.zoom.us"). Pure.</summary>
    public static bool IsMeetingUrl(string url, IEnumerable<string> sites)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) return false;
        var host = uri.Host.ToLowerInvariant();
        return sites.Select(s => s.Trim().ToLowerInvariant()).Where(s => s.Length > 0)
            .Any(s => host == s || host.EndsWith("." + s, StringComparison.Ordinal));
    }

    /// <summary>The host of an open Chrome tab on a meeting site, "" when no open tab is on one, or null when
    /// Chrome's session files cannot be read (the caller then keeps the old rule: Chrome's microphone is a
    /// meeting). Reads the newest session file of every profile.</summary>
    public static string? MeetingTabHost(IEnumerable<string> sites, string? chromeDir = null)
    {
        var dir = chromeDir ?? ChromeDir();
        var siteList = sites.ToList();
        bool readAny = false;
        try
        {
            if (!Directory.Exists(dir)) return null;
            foreach (var sessions in Directory.EnumerateDirectories(dir).Select(p => Path.Combine(p, "Sessions")).Where(Directory.Exists))
            {
                var newest = new DirectoryInfo(sessions).EnumerateFiles("Session_*")
                    .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
                if (newest is null) continue;
                readAny = true;
                foreach (var url in CachedOpenTabUrls(newest))
                    if (IsMeetingUrl(url, siteList))
                        return new Uri(url).Host;
            }
        }
        catch (Exception e)
        {
            // Anything unreadable (a locked or torn file, an encrypted or corrupt one) might hold the meeting tab:
            // unknown, so the old rule stands and Chrome's microphone counts as a meeting. Counted and kept, so a
            // reader that always fails shows in the yield telemetry instead of passing as the old rule.
            Interlocked.Increment(ref _unknowns);
            LastError = e.GetType().Name + ": " + e.Message;
            return null;
        }
        return readAny ? "" : null;
    }

    // The gate asks twice a second while Chrome has the microphone: a file is parsed again only once it changes.
    static readonly Lock CacheGate = new();
    static readonly Dictionary<string, (long Length, DateTime Written, List<string> Urls)> Cache = [];

    static List<string> CachedOpenTabUrls(FileInfo file)
    {
        lock (CacheGate)
        {
            if (Cache.TryGetValue(file.FullName, out var hit) && hit.Length == file.Length && hit.Written == file.LastWriteTimeUtc)
                return hit.Urls;
        }
        byte[] bytes;
        using (var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            bytes = new byte[fs.Length];
            fs.ReadExactly(bytes);
        }
        Interlocked.Increment(ref _reads);
        var urls = OpenTabUrls(bytes);
        lock (CacheGate) Cache[file.FullName] = (file.Length, file.LastWriteTimeUtc, urls);
        return urls;
    }
}

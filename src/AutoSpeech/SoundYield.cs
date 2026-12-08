using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AutoSpeech;

/// <summary>Sound yield: hold speech while another app is playing sound (the port of sound_yield.py, ADR-015/017).
/// Who is outputting comes from Core Audio's process-object list (kAudioHardwarePropertyProcessObjectList with each
/// process's IsRunningOutput / IsRunningInput flag, macOS 14.2+); when that list cannot be read, the default output
/// device's IsRunningSomewhere is the fallback (it says THAT sound plays, not who). auto-speech's own playback never
/// counts. A meeting app holding the microphone, or his own time-boxed <c>yield meeting on</c>, is a meeting: the
/// daemon sets the line aside at once instead of waiting. Settings live in ~/.config/auto-speech/sound-yield.toml
/// under [sound_yield], the same file and keys the Python wrote. All the deciding is in pure functions
/// (<see cref="Classify"/>, <see cref="ParseProcessTable"/>, <see cref="FromSection"/>) so tests need no live audio.</summary>
public static class SoundYield
{
    public const string ConfigFileName = "sound-yield.toml";
    public const string ConfigEnv = "AUTO_SPEECH_SOUND_YIELD_CONFIG";
    public const string MeetingFileEnv = "AUTO_SPEECH_MEETING_FILE";
    public const string Section = "sound_yield";

    public const bool DefaultEnabled = true;
    public const double DefaultMaxWaitSeconds = 180.0;
    public const double DefaultPollSeconds = 0.5;
    public const string HoldForPlayers = "players";
    public const string HoldForAny = "any";
    public static readonly string[] HoldFor = [HoldForPlayers, HoldForAny];
    public const string DefaultHoldFor = HoldForPlayers;

    /// <summary>Apps that play sound a person listens to. A bundle id matches itself and its helpers; a bare name
    /// matches a process name or a bundle id's last component.</summary>
    public static readonly string[] DefaultPlayers =
    [
        "com.apple.Music", "com.apple.TV", "com.apple.podcasts", "com.apple.QuickTimePlayerX", "com.apple.Safari",
        "com.apple.WebKit.GPU", "com.apple.FaceTime", "com.spotify.client", "org.videolan.vlc", "com.colliderli.iina",
        "io.mpv", "mpv", "afplay", "ffplay", "com.google.Chrome", "company.thebrowser.Browser", "com.microsoft.edgemac",
        "org.mozilla.firefox", "org.mozilla.plugincontainer", "com.brave.Browser", "us.zoom.xos", "com.microsoft.teams2",
        "com.openai.chat", "com.anthropic.claudefordesktop",
    ];

    /// <summary>Apps whose sound holds speech whatever the players list says. His exceptions list still wins:
    /// an app here that he lists as an exception does not hold.</summary>
    public static readonly string[] AlwaysHoldApps = ["com.google.Chrome"];

    public const bool DefaultMeetingHold = true;
    public static readonly string[] DefaultMeetingApps =
    [
        "com.microsoft.teams2", "com.microsoft.teams", "us.zoom.xos", "com.apple.FaceTime", "com.google.Chrome",
        "com.apple.Safari", "com.apple.WebKit.GPU", "company.thebrowser.Browser", "com.microsoft.edgemac",
        "org.mozilla.firefox", "org.mozilla.plugincontainer", "com.brave.Browser", "com.tinyspeck.slackmacgap",
        "com.cisco.webexmeetingsapp", "com.webex.meetingmanager", "com.hnc.Discord",
    ];
    /// <summary>Browsers whose open tabs the gate can read (<see cref="ChromeTabs"/>): their microphone counts as a
    /// meeting only while a tab is on one of the meeting sites, not for dictation or a voice chat.</summary>
    public static readonly string[] TabCheckedApps = ["com.google.Chrome"];

    /// <summary>Sites that hold calls: a Chrome tab on one of these (or a subdomain) makes Chrome's microphone a
    /// meeting.</summary>
    public static readonly string[] DefaultMeetingSites =
    [
        "meet.google.com", "teams.microsoft.com", "teams.live.com", "teams.cloud.microsoft", "zoom.us", "zoom.com",
        "webex.com", "whereby.com", "meet.jit.si", "gotomeeting.com", "goto.com", "bluejeans.com", "chime.aws",
        "around.co", "facetime.apple.com", "teams.microsoft.us", "zoomgov.com",
    ];
    public const bool DefaultMeetingSummary = true;
    public const int DefaultMeetingMinutes = 60;
    public const int MaxMeetingMinutes = 8 * 60;

    public const string ReasonSound = "sound";
    public const string ReasonMeeting = "meeting";
    public const string OwnCommandMarker = "auto-speech";

    public const string ModeProcessList = "process-list";
    public const string ModeDeviceFallback = "device-fallback";
    public const string ModeDisabled = "disabled";
    public const string ModeUnavailable = "unavailable";

    public static readonly string[] Actions =
    [
        "status", "on", "off", "add", "remove", "clear", "check",
        "hold-for", "player-add", "player-remove", "player-reset",
        "meeting",
    ];
    static readonly string[] MeetingWords = ["status", "on", "off", "for"];
    static readonly string[] Known =
    [
        "enabled", "exceptions", "hold_for", "players", "max_wait_seconds", "poll_seconds",
        "meeting_hold", "meeting_apps", "meeting_sites", "meeting_summary",
    ];

    // ------------------------------------------------------------------ data

    /// <summary>The user's sound-yield settings. Immutable; <c>with</c> to change.</summary>
    public sealed record Settings
    {
        public bool Enabled { get; init; } = DefaultEnabled;
        public string[] Exceptions { get; init; } = [];
        public string HoldFor { get; init; } = DefaultHoldFor;
        public string[] Players { get; init; } = DefaultPlayers;
        public double MaxWaitSeconds { get; init; } = DefaultMaxWaitSeconds;
        public double PollSeconds { get; init; } = DefaultPollSeconds;
        public bool MeetingHold { get; init; } = DefaultMeetingHold;
        public string[] MeetingApps { get; init; } = DefaultMeetingApps;
        public string[] MeetingSites { get; init; } = DefaultMeetingSites;
        public bool MeetingSummary { get; init; } = DefaultMeetingSummary;
        public string? ConfigPath { get; init; }
        public string[] Problems { get; init; } = [];
    }

    /// <summary>One process Core Audio reports as running output and/or input.</summary>
    public sealed record AudioProcess(int Pid, string BundleId = "", string Name = "", bool RunningOutput = true, bool RunningInput = false);

    /// <summary>His manual meeting mode while it is on (epoch seconds).</summary>
    public sealed record MeetingState(double Until, double SetAt, string Note = "");

    /// <summary>What the gate found at one instant.</summary>
    public sealed class Assessment
    {
        public bool Hold { get; set; }
        public string Mode { get; set; } = ModeProcessList;
        public Settings Settings { get; set; } = new();
        public List<AudioProcess> Blockers { get; } = [];
        public List<AudioProcess> Excepted { get; } = [];
        public List<AudioProcess> Others { get; } = [];
        public List<AudioProcess> Own { get; } = [];
        public List<AudioProcess> Meeting { get; } = [];
        public List<AudioProcess> Mic { get; } = [];
        public MeetingState? ManualMeeting { get; set; }
        /// <summary>The meeting site open in Chrome ("" none, null not checked or unreadable).</summary>
        public string? MeetingTab { get; set; }
        public string Reason { get; set; } = "";
        public string Note { get; set; } = "";
        public bool InMeeting => Reason == ReasonMeeting;
    }

    // ------------------------------------------------------------------ the daemon's questions

    /// <summary>Who holds speech right now: the labels of the apps whose sound holds it (or, in a meeting, the
    /// meeting apps and "meeting mode (manual)"). Empty when nothing holds, when sound-yield is off (unless his own
    /// meeting mode is on, which holds even then, as in Python) and when no probe can answer (fail open).</summary>
    public static List<string> WhoHolds() => Holders(Assess());

    /// <summary>Who holds speech in one assessment (see <see cref="WhoHolds()"/>). The daemon asks this and
    /// <see cref="Assessment.InMeeting"/> of the same assessment, so one tick costs one probe.</summary>
    public static List<string> Holders(Assessment a)
    {
        if (!a.Hold) return [];
        return a.InMeeting ? MeetingNames(a) : [.. a.Blockers.Select(Label)];
    }

    /// <summary>True when the gate is in a meeting: the daemon sets the line aside at once, never waits.</summary>
    public static bool InMeeting() => Assess().InMeeting;

    /// <summary>The longest hold, from the settings file.</summary>
    public static double MaxWaitSeconds() => Load().MaxWaitSeconds;

    /// <summary>The max-hold guard: true once a line has been held (counting its time already spent in the queue)
    /// for the configured longest wait; the daemon then sets it aside as missed, never holds longer.</summary>
    public static bool HoldExpired(double heldSeconds) => HoldExpired(Load(), heldSeconds);

    public static bool HoldExpired(Settings settings, double heldSeconds) =>
        Math.Max(0.0, heldSeconds) >= Math.Max(0.0, settings.MaxWaitSeconds);

    /// <summary>How much longer a line that has already waited <paramref name="heldSeconds"/> may still be held.</summary>
    public static double HoldBudget(Settings settings, double heldSeconds) =>
        Math.Max(0.0, settings.MaxWaitSeconds - Math.Max(0.0, heldSeconds));

    // ------------------------------------------------------------------ settings

    public static string ConfigPath() => Paths.Env(ConfigEnv) ?? Paths.ConfigFile(ConfigFileName);

    public static Settings Load() => Load(ConfigPath());

    public static Settings Load(string path)
    {
        if (!File.Exists(path)) return new Settings();
        Toml.Doc doc;
        try
        {
            doc = Toml.Parse(File.ReadAllText(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new Settings { ConfigPath = path, Problems = [$"{path}: could not read ({e.Message})"] };
        }
        return doc.TryGetValue(Section, out var section) ? FromSection(section, path) : new Settings { ConfigPath = path };
    }

    /// <summary>Settings from a parsed [sound_yield] table. Bad values fall back to defaults and are listed in
    /// Problems; nothing throws.</summary>
    public static Settings FromSection(IReadOnlyDictionary<string, object> section, string? configPath = null)
    {
        var problems = new List<string>();

        var enabled = DefaultEnabled;
        if (section.TryGetValue("enabled", out var en))
        {
            if (en is bool b) enabled = b;
            else problems.Add($"[{Section}] enabled should be true or false, got {Repr(en)}");
        }

        var exceptions = NameList(section, "exceptions", [], problems);
        var players = NameList(section, "players", DefaultPlayers, problems);

        var holdFor = DefaultHoldFor;
        if (section.TryGetValue("hold_for", out var hf))
        {
            if (hf is string s && HoldFor.Contains(s.Trim().ToLowerInvariant())) holdFor = s.Trim().ToLowerInvariant();
            else problems.Add($"[{Section}] hold_for should be {string.Join(" or ", HoldFor)}, got {Repr(hf)}");
        }

        var maxWait = DefaultMaxWaitSeconds;
        if (section.TryGetValue("max_wait_seconds", out var mw))
        {
            if (mw is double d && d >= 0) maxWait = d;
            else problems.Add($"[{Section}] max_wait_seconds should be a number >= 0, got {Repr(mw)}");
        }

        var poll = DefaultPollSeconds;
        if (section.TryGetValue("poll_seconds", out var ps))
        {
            if (ps is double d && d > 0) poll = d;
            else problems.Add($"[{Section}] poll_seconds should be a number > 0, got {Repr(ps)}");
        }

        var meetingHold = DefaultMeetingHold;
        if (section.TryGetValue("meeting_hold", out var mh))
        {
            if (mh is bool b) meetingHold = b;
            else problems.Add($"[{Section}] meeting_hold should be true or false, got {Repr(mh)}");
        }
        var meetingApps = NameList(section, "meeting_apps", DefaultMeetingApps, problems);
        var meetingSites = NameList(section, "meeting_sites", DefaultMeetingSites, problems);
        var meetingSummary = DefaultMeetingSummary;
        if (section.TryGetValue("meeting_summary", out var ms))
        {
            if (ms is bool b) meetingSummary = b;
            else problems.Add($"[{Section}] meeting_summary should be true or false, got {Repr(ms)}");
        }

        foreach (var key in section.Keys)
        {
            if (key == "after_max_wait")
                problems.Add($"[{Section}] after_max_wait is gone since 0.4.0: a held speech is never dropped; "
                    + "past the longest wait it goes to the missed list (ignored)");
            else if (!Known.Contains(key))
                problems.Add($"[{Section}] unknown key {Repr(key)} (ignored)");
        }

        return new Settings
        {
            Enabled = enabled,
            Exceptions = exceptions,
            HoldFor = holdFor,
            Players = players,
            MaxWaitSeconds = maxWait,
            PollSeconds = poll,
            MeetingHold = meetingHold,
            MeetingApps = meetingApps,
            MeetingSites = meetingSites,
            MeetingSummary = meetingSummary,
            ConfigPath = configPath,
            Problems = [.. problems],
        };
    }

    /// <summary>A list of app names: one string is one entry; a bad value falls back to the default and is
    /// reported; duplicates (case-insensitive) and blanks are dropped.</summary>
    static string[] NameList(IReadOnlyDictionary<string, object> section, string key, string[] fallback, List<string> problems)
    {
        if (!section.TryGetValue(key, out var raw)) return [.. fallback];
        List<string> items;
        if (raw is string one) items = [one];
        else if (raw is List<string> list) items = list;
        else
        {
            problems.Add($"[{Section}] {key} should be a list of app names, got {Repr(raw)}");
            return [.. fallback];
        }
        var outList = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item))
            {
                problems.Add($"[{Section}] {key} entry ignored: {Repr(item)}");
                continue;
            }
            if (seen.Add(Normalize(item))) outList.Add(item.Trim());
        }
        return [.. outList];
    }

    /// <summary>The settings file text, key for key as the Python wrote it.</summary>
    public static string ToToml(Settings s)
    {
        static string Arr(IEnumerable<string> xs) => "[" + string.Join(", ", xs.Select(Toml.Quote)) + "]";
        static string B(bool b) => b ? "true" : "false";
        return $"[{Section}]\n"
            + $"enabled = {B(s.Enabled)}\n"
            + $"hold_for = {Toml.Quote(s.HoldFor)}\n"
            + $"players = {Arr(s.Players)}\n"
            + $"exceptions = {Arr(s.Exceptions)}\n"
            + $"max_wait_seconds = {G(s.MaxWaitSeconds)}\n"
            + $"poll_seconds = {G(s.PollSeconds)}\n"
            + $"meeting_hold = {B(s.MeetingHold)}\n"
            + $"meeting_apps = {Arr(s.MeetingApps)}\n"
            + $"meeting_sites = {Arr(s.MeetingSites)}\n"
            + $"meeting_summary = {B(s.MeetingSummary)}\n";
    }

    public static Settings Save(Settings s) => Save(ConfigPath(), s);

    public static Settings Save(string path, Settings s)
    {
        Files.WriteAtomic(path, ToToml(s));
        return s with { ConfigPath = path, Problems = [] };
    }

    public static Settings SetEnabled(bool enabled) => Save(Load() with { Enabled = enabled });

    public static (Settings Settings, List<string> Added) AddExceptions(IEnumerable<string> names)
    {
        var current = Load();
        var (merged, added) = MergeNames(current.Exceptions, names);
        return (Save(current with { Exceptions = [.. merged] }), added);
    }

    /// <summary>Drops exceptions named exactly (case-insensitive), as the Python did.</summary>
    public static (Settings Settings, List<string> Removed) RemoveExceptions(IEnumerable<string> names)
    {
        var current = Load();
        var drop = names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(Normalize).ToHashSet(StringComparer.Ordinal);
        var kept = new List<string>();
        var removed = new List<string>();
        foreach (var e in current.Exceptions) (drop.Contains(Normalize(e)) ? removed : kept).Add(e);
        return (Save(current with { Exceptions = [.. kept] }), removed);
    }

    public static Settings ClearExceptions() => Save(Load() with { Exceptions = [] });

    public static Settings SetHoldFor(string holdFor)
    {
        var value = holdFor.Trim().ToLowerInvariant();
        if (!HoldFor.Contains(value))
            throw new ArgumentException($"hold_for should be {string.Join(" or ", HoldFor)}, got {Repr(holdFor)}");
        return Save(Load() with { HoldFor = value });
    }

    public static (Settings Settings, List<string> Added) AddPlayers(IEnumerable<string> names)
    {
        var current = Load();
        var (merged, added) = MergeNames(current.Players, names);
        return (Save(current with { Players = [.. merged] }), added);
    }

    public static (Settings Settings, List<string> Removed) RemovePlayers(IEnumerable<string> names)
    {
        var current = Load();
        var (kept, removed) = DropNames(current.Players, names);
        return (Save(current with { Players = [.. kept] }), removed);
    }

    public static Settings ResetPlayers() => Save(Load() with { Players = DefaultPlayers });

    /// <summary>Add names not already covered: a name is covered when it equals an entry or an entry's last
    /// component ("Music" is covered by "com.apple.Music"), case-insensitively.</summary>
    public static (List<string> Merged, List<string> Added) MergeNames(IEnumerable<string> have, IEnumerable<string> names)
    {
        var merged = have.ToList();
        var added = new List<string>();
        foreach (var raw in names)
        {
            var name = raw.Trim();
            if (name.Length == 0) continue;
            var key = Normalize(name);
            if (merged.Any(e => key == Normalize(e) || key == LastComponent(Normalize(e)))) continue;
            merged.Add(name);
            added.Add(name);
        }
        return (merged, added);
    }

    /// <summary>Drop entries named exactly (case-insensitive) or by a bundle id's last component ("Chrome" drops
    /// "com.google.Chrome").</summary>
    public static (List<string> Kept, List<string> Removed) DropNames(IEnumerable<string> have, IEnumerable<string> names)
    {
        var drop = names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(Normalize).ToHashSet(StringComparer.Ordinal);
        var kept = new List<string>();
        var removed = new List<string>();
        foreach (var e in have)
        {
            var key = Normalize(e);
            (drop.Contains(key) || drop.Contains(LastComponent(key)) ? removed : kept).Add(e);
        }
        return (kept, removed);
    }

    // ------------------------------------------------------------------ matching

    /// <summary>Case-insensitive app match: an entry equals the bundle id, or is a prefix of it at a dot
    /// ("com.google.Chrome" covers "com.google.Chrome.helper"), or equals the bundle id's last component, or the
    /// process name.</summary>
    public static bool Matches(IEnumerable<string> entries, AudioProcess proc)
    {
        var wanted = entries.Where(e => !string.IsNullOrWhiteSpace(e)).Select(Normalize).ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0) return false;
        var bid = string.IsNullOrEmpty(proc.BundleId) ? "" : Normalize(proc.BundleId);
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        if (bid.Length > 0)
        {
            candidates.Add(bid);
            candidates.Add(LastComponent(bid));
        }
        if (!string.IsNullOrEmpty(proc.Name)) candidates.Add(Normalize(proc.Name));
        if (wanted.Overlaps(candidates)) return true;
        return bid.Length > 0 && wanted.Any(w => w.Contains('.') && bid.StartsWith(w + ".", StringComparison.Ordinal));
    }

    public static bool IsException(Settings s, AudioProcess p) => Matches(s.Exceptions, p);
    public static bool IsPlayer(Settings s, AudioProcess p) => Matches(s.Players, p);
    public static bool AlwaysHolds(AudioProcess p) => Matches(AlwaysHoldApps, p);
    public static bool IsMeetingApp(Settings s, AudioProcess p) => Matches(s.MeetingApps, p);
    public static bool IsTabChecked(AudioProcess p) => Matches(TabCheckedApps, p);

    public static string Label(AudioProcess p)
    {
        var sb = new StringBuilder(string.IsNullOrEmpty(p.Name) ? "?" : p.Name);
        if (!string.IsNullOrEmpty(p.BundleId)) sb.Append(" (").Append(p.BundleId).Append(')');
        sb.Append(" (pid ").Append(p.Pid.ToString(CultureInfo.InvariantCulture)).Append(')');
        return sb.ToString();
    }

    static string Normalize(string name) => name.Trim().ToLowerInvariant();

    static string LastComponent(string s)
    {
        var dot = s.LastIndexOf('.');
        return dot < 0 ? s : s[(dot + 1)..];
    }

    // ------------------------------------------------------------------ process table

    /// <summary>Parse <c>ps -axo pid=,ppid=,command=</c> output into pid -> (ppid, command).</summary>
    public static Dictionary<int, (int Ppid, string Command)> ParseProcessTable(string psOutput)
    {
        var table = new Dictionary<int, (int, string)>();
        foreach (var rawLine in psOutput.Replace("\r\n", "\n").Split('\n'))
        {
            var parts = rawLine.Trim().Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)) continue;
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ppid)) continue;
            table[pid] = (ppid, parts.Length > 2 ? parts[2] : "");
        }
        return table;
    }

    /// <summary>The whole process table from /bin/ps: one fork. The gate no longer calls it per tick (see
    /// <see cref="ProcessTableFor"/>); it is the fallback when libproc cannot be loaded.</summary>
    public static Dictionary<int, (int Ppid, string Command)> ProcessTable()
    {
        Interlocked.Increment(ref _psForks);
        return ParseProcessTable(Client.Run("/bin/ps", "-axo", "pid=,ppid=,command="));
    }

    /// <summary>The process-table rows <see cref="NameOf"/> and <see cref="IsOwn"/> need for these pids: each
    /// pid and its ancestors up to six up, read in-process from libproc (proc_pidinfo short BSD info for the
    /// parent and name, proc_pidpath for the executable path), so no process is spawned. Falls back to one
    /// /bin/ps when libproc is not loadable.</summary>
    public static Dictionary<int, (int Ppid, string Command)> ProcessTableFor(IEnumerable<int> pids)
    {
        var table = new Dictionary<int, (int Ppid, string Command)>();
        try
        {
            foreach (var pid in pids.Distinct())
            {
                var cur = pid;
                for (var depth = 0; depth < 7 && cur > 0 && !table.ContainsKey(cur); depth++)
                {
                    if (NativeProcess(cur) is not { } row) break;
                    table[cur] = row;
                    if (row.Ppid <= 1 || row.Ppid == cur) break;
                    cur = row.Ppid;
                }
            }
            return table;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return ProcessTable();
        }
    }

    /// <summary>One process's parent and command (its executable path, or its short name when the path is not
    /// readable) from libproc; null when the process is gone or not visible.</summary>
    static unsafe (int Ppid, string Command)? NativeProcess(int pid)
    {
        if (!OperatingSystem.IsMacOS()) throw new DllNotFoundException("libproc is macOS only");
        Interlocked.Increment(ref _processLookups);
        var info = stackalloc byte[ShortBsdInfoSize];
        if (ProcPidInfo(pid, ProcPidtShortBsdInfo, 0, info, ShortBsdInfoSize) < ShortBsdInfoSize) return null;
        var ppid = *(int*)(info + 4);
        var path = stackalloc byte[ProcPidPathMax];
        var len = ProcPidPath(pid, path, ProcPidPathMax);
        string command;
        if (len > 0) command = Encoding.UTF8.GetString(path, len);
        else
        {
            var comm = info + 16;
            var n = 0;
            while (n < 16 && comm[n] != 0) n++;
            command = Encoding.UTF8.GetString(comm, n);
        }
        return (ppid, command);
    }

    /// <summary>The executable's base name from a process's command line ("" when unknown).</summary>
    public static string NameOf(IReadOnlyDictionary<int, (int Ppid, string Command)> table, int pid)
    {
        if (!table.TryGetValue(pid, out var entry)) return "";
        var command = entry.Command.Trim();
        if (command.Length == 0) return "";
        var dash = command.IndexOf(" -", StringComparison.Ordinal);
        var head = dash < 0 ? command : command[..dash];
        var first = head.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return first.Length == 0 ? "" : Path.GetFileName(first);
    }

    /// <summary>auto-speech's own playback: this process, the mpv it spawned, or a process whose command line (or an
    /// ancestor's, up to five up) carries "auto-speech" or whose parent is this process.</summary>
    public static bool IsOwn(int pid, IReadOnlyDictionary<int, (int Ppid, string Command)> table, int ownPid, int? ownMpv)
    {
        if (pid == ownPid || (ownMpv is { } m && pid == m)) return true;
        var cur = pid;
        for (var i = 0; i < 6; i++)
        {
            if (!table.TryGetValue(cur, out var entry)) return false;
            if (entry.Command.Contains(OwnCommandMarker, StringComparison.Ordinal)) return true;
            if (entry.Ppid == ownPid) return true;
            if (entry.Ppid <= 1 || entry.Ppid == cur) return false;
            cur = entry.Ppid;
        }
        return false;
    }

    public static string MpvPidPath() => Path.Combine(Paths.RuntimeDir, "auto-speech-mpv.pid");

    static int? OwnMpvPid()
    {
        try
        {
            var path = MpvPidPath();
            return File.Exists(path) && int.TryParse(File.ReadAllText(path).Trim(), out var pid) ? pid : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ the gate

    /// <summary>Assess the live system: settings, his meeting mode, Core Audio and the process table.</summary>
    public static Assessment Assess() => Assess(Load());

    public static Assessment Assess(Settings settings)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var manual = ReadMeeting(MeetingPath(), Files.Now());
            if (!settings.Enabled) return Disabled(settings, manual);
            var playing = PlayingProcesses(out var error);
            if (playing is null) return Finish(AssessFallback(settings, error), manual);
            var table = playing.Count == 0 ? [] : ProcessTableFor(playing.Select(p => p.Pid));
            // Chrome's tabs are read only when Chrome has the microphone, so an ordinary tick costs nothing more.
            var meetingTab = settings.MeetingHold && playing.Any(p => p.RunningInput && IsTabChecked(p) && IsMeetingApp(settings, p))
                ? ChromeTabs.MeetingTabHost(settings.MeetingSites) : null;
            return Classify(settings, playing, table, Environment.ProcessId, OwnMpvPid(), manual, meetingTab);
        }
        finally
        {
            var ticks = Stopwatch.GetElapsedTime(started).Ticks;
            Interlocked.Increment(ref _assessments);
            Interlocked.Add(ref _assessTicks, ticks);
            Interlocked.Exchange(ref _lastAssessTicks, ticks);
        }
    }

    // ------------------------------------------------------------------ telemetry

    static long _assessments, _assessTicks, _lastAssessTicks, _processLookups, _psForks;

    /// <summary>How many times the gate has assessed the system in this process.</summary>
    public static long Assessments => Interlocked.Read(ref _assessments);

    /// <summary>How many times /bin/ps has been spawned in this process (0 while libproc answers).</summary>
    public static long PsForks => Interlocked.Read(ref _psForks);

    /// <summary>How many native (libproc) process lookups the gate has made.</summary>
    public static long ProcessLookups => Interlocked.Read(ref _processLookups);

    /// <summary>The gate's cost so far: assessments, their mean and last duration, native process lookups
    /// and /bin/ps forks (the daemon's status carries this as "yield").</summary>
    public static JsonObject Telemetry()
    {
        var n = Assessments;
        var total = TimeSpan.FromTicks(Interlocked.Read(ref _assessTicks)).TotalMilliseconds;
        return new JsonObject
        {
            ["assessments"] = n,
            ["assess_mean_ms"] = n == 0 ? 0 : Math.Round(total / n, 3),
            ["assess_last_ms"] = Math.Round(TimeSpan.FromTicks(Interlocked.Read(ref _lastAssessTicks)).TotalMilliseconds, 3),
            ["process_lookups"] = ProcessLookups,
            ["ps_forks"] = PsForks,
            ["chrome_tab_reads"] = ChromeTabs.Reads,
            ["chrome_tab_unknown"] = ChromeTabs.Unknowns,
            ["chrome_tab_last_error"] = ChromeTabs.LastError,
        };
    }

    /// <summary><c>yield off</c>: no probe, no sound hold, no detected meeting; his own meeting mode still holds.</summary>
    public static Assessment Disabled(Settings settings, MeetingState? manual)
    {
        var a = new Assessment { Mode = ModeDisabled, Settings = settings, ManualMeeting = manual };
        if (manual is not null)
        {
            a.Hold = true;
            a.Reason = ReasonMeeting;
        }
        return a;
    }

    /// <summary>Sort each playing process into own / meeting / mic / blockers / excepted / others, then settle the
    /// hold. Pure: everything it needs is passed in. <paramref name="meetingTabHost"/> is what
    /// <see cref="ChromeTabs.MeetingTabHost"/> found: a host when a Chrome tab is on a meeting site, "" when none
    /// is, null when unknown. Chrome's microphone is a meeting only with a meeting tab open, or when that is
    /// unknown (the safe side). His exceptions list wins over the always-hold apps.</summary>
    public static Assessment Classify(Settings settings, IEnumerable<AudioProcess> playing,
        IReadOnlyDictionary<int, (int Ppid, string Command)> table, int ownPid, int? ownMpv, MeetingState? manual,
        string? meetingTabHost = null)
    {
        if (!settings.Enabled) return Disabled(settings, manual);
        var result = new Assessment { Mode = ModeProcessList, Settings = settings, MeetingTab = meetingTabHost };
        foreach (var proc in playing)
        {
            var named = string.IsNullOrEmpty(proc.Name) ? proc with { Name = NameOf(table, proc.Pid) } : proc;
            if (IsOwn(named.Pid, table, ownPid, ownMpv)) result.Own.Add(named);
            else if (named.RunningInput && settings.MeetingHold && IsMeetingApp(settings, named)
                && (!IsTabChecked(named) || meetingTabHost != "")) result.Meeting.Add(named);
            else if (named.RunningInput && !named.RunningOutput) result.Mic.Add(named);
            else if (IsException(settings, named)) result.Excepted.Add(named);
            else if (AlwaysHolds(named)) result.Blockers.Add(named);
            else if (settings.HoldFor == HoldForPlayers && !IsPlayer(settings, named)) result.Others.Add(named);
            else result.Blockers.Add(named);
        }
        return Finish(result, manual);
    }

    /// <summary>A meeting (detected or manual) wins over sound, since a meeting sets the line aside at once.</summary>
    static Assessment Finish(Assessment result, MeetingState? manual)
    {
        result.ManualMeeting = manual;
        if (result.Meeting.Count > 0 || manual is not null)
        {
            result.Hold = true;
            result.Reason = ReasonMeeting;
        }
        else if (result.Blockers.Count > 0)
        {
            result.Hold = true;
            result.Reason = ReasonSound;
        }
        else
        {
            result.Hold = false;
            result.Reason = "";
        }
        return result;
    }

    static Assessment AssessFallback(Settings settings, string reason)
    {
        var running = DeviceRunningSomewhere(out var error);
        if (running is null)
            return new Assessment { Mode = ModeUnavailable, Settings = settings, Note = error };
        return Fallback(settings, running.Value, OwnMpvPid() is { } mpv && PidAlive(mpv) ? mpv : null, reason);
    }

    /// <summary>The device-fallback decision. Pure: whether the default output device runs, and auto-speech's own
    /// live mpv (if any).</summary>
    public static Assessment Fallback(Settings settings, bool deviceRunning, int? liveOwnMpv, string reason)
    {
        var a = new Assessment { Mode = ModeDeviceFallback, Settings = settings, Note = reason };
        if (!deviceRunning) return a;
        if (liveOwnMpv is { } mpv)
        {
            a.Own.Add(new AudioProcess(mpv, Name: "mpv"));
            return a;
        }
        a.Hold = true;
        a.Reason = ReasonSound;
        a.Blockers.Add(new AudioProcess(0, Name: "another app (device busy)"));
        a.Note = reason + "; the players list and exceptions cannot apply in device fallback";
        return a;
    }

    public static List<string> MeetingNames(Assessment a)
    {
        var names = a.Meeting.Select(Label).ToList();
        if (a.ManualMeeting is not null) names.Add("meeting mode (manual)");
        return names;
    }

    // ------------------------------------------------------------------ Core Audio (read only; nothing captured)

    const string CoreAudioLib = "/System/Library/Frameworks/CoreAudio.framework/CoreAudio";
    const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    const uint SystemObject = 1;
    const uint CfUtf8 = 0x08000100;

    [StructLayout(LayoutKind.Sequential)]
    struct PropertyAddress
    {
        public uint Selector;
        public uint Scope;
        public uint Element;
    }

    [DllImport(CoreAudioLib, ExactSpelling = true)]
    static extern unsafe int AudioObjectGetPropertyDataSize(uint objectId, PropertyAddress* address, uint qualifierSize, void* qualifier, uint* dataSize);

    [DllImport(CoreAudioLib, ExactSpelling = true)]
    static extern unsafe int AudioObjectGetPropertyData(uint objectId, PropertyAddress* address, uint qualifierSize, void* qualifier, uint* dataSize, void* data);

    [DllImport(CoreFoundationLib, ExactSpelling = true)]
    static extern unsafe byte CFStringGetCString(IntPtr theString, byte* buffer, nint bufferSize, uint encoding);

    [DllImport(CoreFoundationLib, ExactSpelling = true)]
    static extern void CFRelease(IntPtr cf);

    [DllImport("libc", EntryPoint = "kill", ExactSpelling = true)]
    static extern int SysKill(int pid, int sig);

    const string LibProc = "/usr/lib/libproc.dylib";
    const int ProcPidtShortBsdInfo = 13; // PROC_PIDT_SHORTBSDINFO: struct proc_bsdshortinfo
    const int ShortBsdInfoSize = 64;     // pid, ppid, pgid, status, comm[16], flags, 6 ids, rfu
    const int ProcPidPathMax = 4096;     // PROC_PIDPATHINFO_MAXSIZE

    [DllImport(LibProc, EntryPoint = "proc_pidinfo", ExactSpelling = true)]
    static extern unsafe int ProcPidInfo(int pid, int flavor, ulong arg, void* buffer, int bufferSize);

    [DllImport(LibProc, EntryPoint = "proc_pidpath", ExactSpelling = true)]
    static extern unsafe int ProcPidPath(int pid, byte* buffer, uint bufferSize);

    public static uint FourCC(string code) =>
        ((uint)code[0] << 24) | ((uint)code[1] << 16) | ((uint)code[2] << 8) | code[3];

    static PropertyAddress Address(string selector) =>
        new() { Selector = FourCC(selector), Scope = FourCC("glob"), Element = 0 };

    static unsafe bool TryGetU32(uint obj, string selector, out uint value)
    {
        var addr = Address(selector);
        uint v = 0;
        uint size = 4;
        var status = AudioObjectGetPropertyData(obj, &addr, 0, null, &size, &v);
        value = v;
        return status == 0;
    }

    static unsafe uint[]? GetU32List(uint obj, string selector, out string error)
    {
        var addr = Address(selector);
        uint size = 0;
        var status = AudioObjectGetPropertyDataSize(obj, &addr, 0, null, &size);
        if (status != 0)
        {
            error = $"AudioObjectGetPropertyDataSize('{selector}') failed: {status}";
            return null;
        }
        var count = (int)(size / 4);
        error = "";
        if (count == 0) return [];
        var arr = new uint[count];
        fixed (uint* p = arr)
        {
            status = AudioObjectGetPropertyData(obj, &addr, 0, null, &size, p);
        }
        if (status != 0)
        {
            error = $"AudioObjectGetPropertyData('{selector}') failed: {status}";
            return null;
        }
        return arr[..Math.Min(count, (int)(size / 4))];
    }

    static unsafe string GetCFString(uint obj, string selector)
    {
        var addr = Address(selector);
        IntPtr reference = IntPtr.Zero;
        var size = (uint)IntPtr.Size;
        var status = AudioObjectGetPropertyData(obj, &addr, 0, null, &size, &reference);
        if (status != 0 || reference == IntPtr.Zero) return "";
        var buf = stackalloc byte[1024];
        try
        {
            if (CFStringGetCString(reference, buf, 1024, CfUtf8) == 0) return "";
            var len = 0;
            while (len < 1024 && buf[len] != 0) len++;
            return Encoding.UTF8.GetString(buf, len);
        }
        finally
        {
            CFRelease(reference);
        }
    }

    /// <summary>Every process Core Audio says is running output or input right now (bundle id when it has one; the
    /// name is filled in from the process table). Null, with the reason, when the list cannot be read.</summary>
    public static List<AudioProcess>? PlayingProcesses(out string error)
    {
        if (!OperatingSystem.IsMacOS())
        {
            error = "Core Audio is macOS only";
            return null;
        }
        try
        {
            var objects = GetU32List(SystemObject, "prs#", out error);
            if (objects is null) return null;
            var result = new List<AudioProcess>();
            foreach (var obj in objects)
            {
                // One stale object can vanish between the list read and the flag read: skip it.
                if (!TryGetU32(obj, "piro", out var running)) continue;
                if (!TryGetU32(obj, "piri", out var recording)) recording = 0;
                if (running == 0 && recording == 0) continue;
                if (!TryGetU32(obj, "ppid", out var pid)) continue;
                result.Add(new AudioProcess((int)pid, GetCFString(obj, "pbid"), "", running != 0, recording != 0));
            }
            return result;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            error = "Core Audio not loadable: " + e.Message;
            return null;
        }
    }

    /// <summary>Fallback: is the default output device running for anyone? Null, with the reason, when unknown.</summary>
    public static bool? DeviceRunningSomewhere(out string error)
    {
        error = "";
        if (!OperatingSystem.IsMacOS())
        {
            error = "Core Audio is macOS only";
            return null;
        }
        try
        {
            if (!TryGetU32(SystemObject, "dOut", out var device) || device == 0)
            {
                error = "no default output device";
                return null;
            }
            if (!TryGetU32(device, "gone", out var running))
            {
                error = "device read failed";
                return null;
            }
            return running != 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            error = "Core Audio not loadable: " + e.Message;
            return null;
        }
    }

    static bool PidAlive(int pid)
    {
        try
        {
            return SysKill(pid, 0) == 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ his own meeting mode

    public static string MeetingPath() => Paths.Env(MeetingFileEnv) ?? Paths.MeetingFile;

    /// <summary>The meeting flag while it lasts; past <c>until</c> it reads as off, so a forgotten
    /// <c>meeting on</c> never mutes him for good.</summary>
    public static MeetingState? ReadMeeting(string path, double now)
    {
        if (Files.ReadJson(path) is not JsonObject o) return null;
        var until = Files.Num(o, "until") ?? 0.0;
        if (until <= now) return null;
        return new MeetingState(until, Files.Num(o, "set_at") ?? 0.0, Files.Str(o, "note") ?? "");
    }

    public static MeetingState SetMeeting(string path, int minutes, string note, double now)
    {
        minutes = Math.Clamp(minutes, 1, MaxMeetingMinutes);
        var state = new MeetingState(now + minutes * 60.0, now, note);
        Files.WriteAtomic(path, new JsonObject { ["until"] = state.Until, ["set_at"] = state.SetAt, ["note"] = state.Note }.ToJsonString() + "\n");
        return state;
    }

    /// <summary>True when a meeting mode was on.</summary>
    public static bool ClearMeeting(string path, double now)
    {
        var wasOn = ReadMeeting(path, now) is not null;
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return wasOn;
    }

    public static int MinutesLeft(MeetingState m, double now) => Math.Max(0, (int)Math.Floor((m.Until - now + 59) / 60));

    public static string DescribeMeeting(MeetingState m, double now)
    {
        var end = DateTimeOffset.FromUnixTimeMilliseconds((long)(m.Until * 1000)).ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        return $"on until {end} (manual, {MinutesLeft(m, now)} min left)";
    }

    public static string DescribeMeetingFlag(string path, double now)
    {
        var state = ReadMeeting(path, now);
        return "meeting mode: " + (state is not null ? DescribeMeeting(state, now) : "off");
    }

    static readonly Regex DurationPattern = new(@"^(?:(\d+)\s*h(?:ours?|rs?)?)?\s*(?:(\d+)\s*m(?:in(?:utes?)?)?)?$", RegexOptions.CultureInvariant);

    /// <summary><c>45m</c>, <c>45min</c>, <c>2h</c>, <c>1h30m</c>, <c>90</c> (minutes), <c>for 45m</c>. Null with the
    /// reason when the words are not a duration, are under one minute, or run past the 8 h cap.</summary>
    public static int? ParseMeetingMinutes(IEnumerable<string> words, out string error)
    {
        error = "";
        var text = string.Join(" ", words.Select(w => w.Trim().ToLowerInvariant()).Where(w => w.Length > 0));
        if (text.StartsWith("for ", StringComparison.Ordinal)) text = text[4..].Trim();
        if (text.Length == 0)
        {
            error = "say how long, like 45m or 2h";
            return null;
        }
        long minutes;
        if (text.All(char.IsAsciiDigit))
        {
            minutes = long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : long.MaxValue;
        }
        else
        {
            var m = DurationPattern.Match(text);
            if (!m.Success || (!m.Groups[1].Success && !m.Groups[2].Success))
            {
                error = $"not a duration: {Repr(text)} (say 45m, 2h or 1h30m)";
                return null;
            }
            long Part(Group g) => g.Success && long.TryParse(g.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0;
            minutes = Part(m.Groups[1]) * 60 + Part(m.Groups[2]);
        }
        if (minutes < 1)
        {
            error = "a meeting lasts at least one minute";
            return null;
        }
        if (minutes > MaxMeetingMinutes)
        {
            error = $"the longest meeting mode is {MaxMeetingMinutes / 60} h (say yield meeting on again later)";
            return null;
        }
        return (int)minutes;
    }

    /// <summary><c>yield meeting [status | on | off | for &lt;duration&gt;]</c>.</summary>
    public static (bool Ok, string Text) RunMeetingAction(IEnumerable<string> rawWords, string path, double now)
    {
        var words = rawWords.Select(w => w.Trim().ToLowerInvariant()).Where(w => w.Length > 0).ToList();
        var verb = words.Count > 0 ? words[0] : "status";
        if (verb == "status")
            return words.Count > 1 ? (false, "yield meeting status takes no other word") : (true, DescribeMeetingFlag(path, now));
        if (verb == "off")
            return (true, ClearMeeting(path, now) ? "meeting mode: off (was on)" : "meeting mode: off (it was not on)");
        if (verb == "on" && words.Count == 1)
        {
            var state = SetMeeting(path, DefaultMeetingMinutes, "yield meeting on", now);
            return (true, $"meeting mode: {DescribeMeeting(state, now)}; speech is set aside as missed until then");
        }
        if (verb is "on" or "for" || char.IsDigit(words[0][0]))
        {
            var rest = verb is "on" or "for" ? words.Skip(1).ToList() : words;
            var minutes = ParseMeetingMinutes(rest, out var error);
            if (minutes is null) return (false, $"yield meeting: {error}");
            var state = SetMeeting(path, minutes.Value, $"yield meeting for {string.Join(" ", rest)}", now);
            return (true, $"meeting mode: {DescribeMeeting(state, now)}; speech is set aside as missed until then");
        }
        return (false, $"yield meeting: say {string.Join(" | ", MeetingWords)} <duration>, not {Repr(verb)}");
    }

    // ------------------------------------------------------------------ text shared by CLI and MCP

    public static string FormatSettings(Settings s)
    {
        var state = s.Enabled ? "ON — speech holds while another app plays sound" : "OFF — speech plays over other apps' sound";
        var exceptions = s.Exceptions.Length > 0 ? string.Join(", ", s.Exceptions) : "none";
        var players = s.Players.Length > 0 ? string.Join(", ", s.Players) : "none";
        var where = s.ConfigPath ?? "defaults (no config file yet)";
        var rule = s.HoldFor == HoldForPlayers
            ? "players only (an unknown app's open stream never holds)"
            : "any app that plays sound, except the exceptions";
        var meetingApps = s.MeetingApps.Length > 0 ? string.Join(", ", s.MeetingApps) : "none";
        var meeting = s.MeetingHold
            ? "ON — speech is set aside as missed while a meeting app holds the microphone"
            : "OFF — an open microphone never holds; only `yield meeting on` does";
        var lines = new List<string>
        {
            $"sound yield: {state}",
            $"holds for: {rule}",
            $"players (apps whose sound holds speech): {players}",
            $"exceptions (apps whose sound does not hold speech): {exceptions}",
            $"always hold (their sound holds speech whatever the lists say): {string.Join(", ", AlwaysHoldApps)}",
            $"longest hold: {G(s.MaxWaitSeconds)} s, then set aside as missed (auto-speech missed)",
            $"meeting hold: {meeting}",
            $"meeting apps (an open microphone here is a meeting): {meetingApps}",
            $"meeting sites (Chrome's microphone is a meeting only while a tab is on one): {(s.MeetingSites.Length > 0 ? string.Join(", ", s.MeetingSites) : "none")}",
            $"after a meeting: {(s.MeetingSummary ? "one spoken line says how many lines were missed" : "no summary line")}",
            $"config: {where}",
        };
        lines.AddRange(s.Problems.Select(p => $"warning: {p}"));
        return string.Join("\n", lines);
    }

    static string Playing(AudioProcess p) => p.RunningInput ? "playing, microphone open" : "playing";

    public static string FormatAssessment(Assessment a, double now)
    {
        var lines = new List<string>();
        var s = a.Settings;
        var manual = a.ManualMeeting;
        if (manual is not null)
            lines.Add($"meeting mode: {DescribeMeeting(manual, now)} — speech is set aside as missed");
        var wouldPlay = manual is not null ? "speech is set aside (meeting mode)" : "speech would play now";
        if (a.Mode == ModeDisabled)
        {
            lines.Add("sound yield is OFF; " + wouldPlay);
            return string.Join("\n", lines);
        }
        if (a.Mode == ModeUnavailable)
        {
            lines.Add($"no audio probe available ({a.Note}); " + wouldPlay);
            return string.Join("\n", lines);
        }
        var any = a.Meeting.Count + a.Mic.Count + a.Blockers.Count + a.Excepted.Count + a.Others.Count + a.Own.Count > 0;
        if (!any && manual is null)
        {
            lines.Add("nothing else is playing sound; speech would play now");
        }
        else
        {
            foreach (var p in a.Meeting)
            {
                var tab = !IsTabChecked(p) ? ""
                    : string.IsNullOrEmpty(a.MeetingTab) ? " (its tabs could not be read, so it counts as a meeting)"
                    : $" (a tab is on {a.MeetingTab})";
                lines.Add($"in a meeting: {Label(p)} holds the microphone{tab} — speech is set aside as missed");
            }
            foreach (var p in a.Mic)
            {
                var why = IsTabChecked(p) && IsMeetingApp(s, p) && a.MeetingTab == ""
                    ? "no tab is on a meeting site, does not hold" : "not a meeting app, does not hold";
                lines.Add($"microphone in use: {Label(p)} — {why}");
            }
            foreach (var p in a.Blockers)
            {
                var why = AlwaysHolds(p) ? " (always, unless it is on the exception list)" : "";
                lines.Add($"{Playing(p)}: {Label(p)} — holds speech{why}");
            }
            foreach (var p in a.Excepted) lines.Add($"{Playing(p)}: {Label(p)} — on the exception list, does not hold");
            foreach (var p in a.Others) lines.Add($"{Playing(p)}: {Label(p)} — not a meeting app nor a player, does not hold");
            foreach (var p in a.Own) lines.Add($"playing: {Label(p)} — auto-speech's own, does not hold");
            if (a.InMeeting)
                lines.Add("speech would be SET ASIDE at once (a meeting; auto-speech missed lists it; one summary line follows the meeting)");
            else if (a.Hold)
                lines.Add($"speech would HOLD (up to {G(s.MaxWaitSeconds)} s, then set aside as missed)");
            else
                lines.Add("speech would play now");
        }
        lines.Add(a.Mode == ModeDeviceFallback
            ? "detection: default output device only (process list unavailable); the players list and exceptions cannot apply"
            : "detection: Core Audio process list");
        return string.Join("\n", lines);
    }

    /// <summary>One verb for the CLI (<c>auto-speech yield &lt;action&gt; [apps…]</c>) and the MCP tool, so both
    /// say the same thing.</summary>
    public static (bool Ok, string Text) RunAction(string? action, IEnumerable<string> rawApps)
    {
        action = string.IsNullOrWhiteSpace(action) ? "status" : action.Trim().ToLowerInvariant();
        var apps = rawApps.Select(a => a.Trim()).Where(a => a.Length > 0).ToList();
        if (!Actions.Contains(action))
            return (false, $"yield: unknown action {Repr(action)} (expected {string.Join(" | ", Actions)})");
        switch (action)
        {
            case "meeting":
                return RunMeetingAction(apps, MeetingPath(), Files.Now());
            case "status":
                return (true, FormatSettings(Load()) + "\n" + DescribeMeetingFlag(MeetingPath(), Files.Now()));
            case "on":
            case "off":
                return (true, FormatSettings(SetEnabled(action == "on")));
            case "add":
                {
                    if (apps.Count == 0)
                        return (false, "yield add: name at least one app (bundle id like com.apple.Music, or name like Music)");
                    var (settings, added) = AddExceptions(apps);
                    var head = added.Count > 0 ? $"added: {string.Join(", ", added)}" : "added: nothing new (already on the list)";
                    return (true, head + "\n" + FormatSettings(settings));
                }
            case "remove":
                {
                    if (apps.Count == 0) return (false, "yield remove: name at least one app to remove");
                    var (settings, removed) = RemoveExceptions(apps);
                    var head = removed.Count > 0 ? $"removed: {string.Join(", ", removed)}" : "removed: nothing (not on the list)";
                    return (true, head + "\n" + FormatSettings(settings));
                }
            case "clear":
                return (true, "exceptions cleared\n" + FormatSettings(ClearExceptions()));
            case "hold-for":
                if (apps.Count != 1 || !HoldFor.Contains(apps[0].ToLowerInvariant()))
                    return (false, $"yield hold-for: say {string.Join(" or ", HoldFor)}");
                return (true, FormatSettings(SetHoldFor(apps[0])));
            case "player-add":
                {
                    if (apps.Count == 0)
                        return (false, "yield player-add: name at least one app (bundle id like com.apple.Music, or name like Music)");
                    var (settings, added) = AddPlayers(apps);
                    var head = added.Count > 0 ? $"players added: {string.Join(", ", added)}" : "players added: nothing new (already on the list)";
                    return (true, head + "\n" + FormatSettings(settings));
                }
            case "player-remove":
                {
                    if (apps.Count == 0) return (false, "yield player-remove: name at least one app to remove");
                    var (settings, removed) = RemovePlayers(apps);
                    var head = removed.Count > 0 ? $"players removed: {string.Join(", ", removed)}" : "players removed: nothing (not on the list)";
                    return (true, head + "\n" + FormatSettings(settings));
                }
            case "player-reset":
                return (true, "players reset to the defaults\n" + FormatSettings(ResetPlayers()));
            default: // check
                return (true, FormatAssessment(Assess(), Files.Now()));
        }
    }

    // ------------------------------------------------------------------ CLI and MCP entry points

    static readonly string[] NoAppVerbs = ["status", "on", "off", "clear", "check", "player-reset"];

    public const string Usage =
        "usage: auto-speech yield <status|on|off|add|remove|clear|check|hold-for|player-add|player-remove|player-reset|meeting> [apps…]";

    /// <summary><c>auto-speech yield|sound-yield &lt;action&gt; [apps…]</c> (args exclude the command word). Prints the
    /// result to stdout and returns 0; an error goes to stderr with exit code 2 (the Python's EXIT_INVALID_INPUT).</summary>
    public static int Cli(string[] args)
    {
        if (args.Length > 0 && args[0] is "-h" or "--help")
        {
            Console.WriteLine(Usage);
            return 0;
        }
        var action = args.Length > 0 ? args[0] : null;
        var apps = args.Skip(1).ToList();
        var verb = action?.Trim().ToLowerInvariant();
        if (verb is not null && NoAppVerbs.Contains(verb) && apps.Count > 0)
        {
            Console.Error.WriteLine($"{Usage}\nauto-speech yield: error: unrecognized arguments: {string.Join(" ", apps)}");
            return 2;
        }
        var (ok, text) = RunAction(action, apps);
        if (!ok)
        {
            Console.Error.WriteLine(text);
            return 2;
        }
        Console.WriteLine(text);
        return 0;
    }

    /// <summary>The MCP <c>sound_yield</c> tool: <c>{action, apps?}</c> per mcp-tools.json.</summary>
    public static (string Text, bool IsError) Tool(JsonObject args)
    {
        var actionNode = args["action"];
        var action = actionNode is JsonValue av && av.TryGetValue<string>(out var a) ? a : null;
        if (action is null || !Actions.Contains(action.Trim().ToLowerInvariant()))
        {
            var shown = action is not null ? Repr(action) : actionNode is null ? "None" : actionNode.ToJsonString();
            return ($"invalid action: {shown} (expected {string.Join(", ", Actions)})", true);
        }
        var apps = new List<string>();
        var appsNode = args["apps"];
        if (appsNode is JsonValue single && single.TryGetValue<string>(out var one)) apps.Add(one);
        else if (appsNode is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is JsonValue iv && iv.TryGetValue<string>(out var s)) apps.Add(s);
                else return ("apps must be a list of strings", true);
            }
        }
        else if (appsNode is not null) return ("apps must be a list of strings", true);
        try
        {
            var (ok, text) = RunAction(action, apps);
            return (text, !ok);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return ($"sound_yield failed: {e.Message}", true);
        }
    }

    // ------------------------------------------------------------------ small formatting helpers

    /// <summary>Python's <c>{x:g}</c>: 180 -> "180", 0.5 -> "0.5", 1e6 -> "1e+06".</summary>
    public static string G(double d) => d.ToString("G6", CultureInfo.InvariantCulture).Replace("E", "e");

    /// <summary>Python's repr for the values a TOML table can hold, so messages read as they did.</summary>
    public static string Repr(object? v) => v switch
    {
        null => "None",
        string s => s.Contains('\'') && !s.Contains('"')
            ? "\"" + s.Replace("\\", "\\\\") + "\""
            : "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'",
        bool b => b ? "True" : "False",
        double d => d == Math.Floor(d) && Math.Abs(d) < 1e15 ? ((long)d).ToString(CultureInfo.InvariantCulture) : d.ToString("R", CultureInfo.InvariantCulture),
        IEnumerable<string> list => "[" + string.Join(", ", list.Select(x => Repr(x))) + "]",
        _ => v.ToString() ?? "",
    };
}

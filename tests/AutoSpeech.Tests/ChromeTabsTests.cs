using System.Buffers.Binary;
using System.Text;

namespace AutoSpeech.Tests;

/// <summary>Chrome's open tabs, replayed from session-file bytes built here in Chrome's own SNSS layout.</summary>
[Collection("env")]
public sealed class ChromeTabsTests : IDisposable
{
    static readonly string[] Sites = SoundYield.DefaultMeetingSites;
    readonly string _root = Path.Combine(Path.GetTempPath(), "as-chrome-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    /// <summary>A tiny SNSS writer: header, then (uint16 size, id, payload) commands.</summary>
    sealed class Snss
    {
        readonly MemoryStream _ms = new();

        public Snss()
        {
            _ms.Write("SNSS"u8);
            _ms.Write(BitConverter.GetBytes(3));
        }

        void Command(byte id, byte[] payload)
        {
            var size = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(size, (ushort)(payload.Length + 1));
            _ms.Write(size);
            _ms.WriteByte(id);
            _ms.Write(payload);
        }

        static byte[] Ints(params int[] xs) => xs.SelectMany(BitConverter.GetBytes).ToArray();

        public Snss Navigate(int tab, int index, string url)
        {
            var u = Encoding.UTF8.GetBytes(url);
            var body = Ints(tab, index, u.Length).Concat(u).Concat(new byte[(4 - u.Length % 4) % 4]).ToArray();
            Command(6, BitConverter.GetBytes(body.Length).Concat(body).ToArray());
            return this;
        }

        public Snss Select(int tab, int index) { Command(7, Ints(tab, index)); return this; }
        public Snss InWindow(int tab, int window) { Command(0, Ints(window, tab)); return this; }
        public Snss CloseTab(int tab) { Command(16, Ints(tab, 0, 0)); return this; }
        public Snss CloseWindow(int window) { Command(17, Ints(window, 0, 0)); return this; }
        public byte[] Bytes() => _ms.ToArray();
    }

    [Fact]
    public void OpenTabUrls_replays_navigation_selection_and_closes()
    {
        var bytes = new Snss()
            .Navigate(1, 0, "https://chatgpt.com/").InWindow(1, 10)
            .Navigate(2, 0, "https://teams.microsoft.com/v2/").Navigate(2, 1, "https://example.com/").Select(2, 1).InWindow(2, 10)
            .Navigate(3, 0, "https://meet.google.com/abc-defg-hij").InWindow(3, 10).CloseTab(3)
            .Navigate(4, 0, "https://zoom.us/j/1").InWindow(4, 20).CloseWindow(20)
            .Bytes();
        var urls = ChromeTabs.OpenTabUrls(bytes);
        Assert.Equal(["https://chatgpt.com/", "https://example.com/"], urls.Order());
    }

    [Fact]
    public void OpenTabUrls_ignores_what_is_not_a_session_file_and_a_torn_tail()
    {
        Assert.Empty(ChromeTabs.OpenTabUrls("not a session"u8));
        var bytes = new Snss().Navigate(1, 0, "https://meet.google.com/x").Bytes();
        var torn = bytes.Concat(new byte[] { 0xFF, 0x00, 6 }).ToArray(); // a command cut off mid-write
        Assert.Equal(["https://meet.google.com/x"], ChromeTabs.OpenTabUrls(torn));
    }

    [Theory]
    [InlineData("https://meet.google.com/abc-defg-hij", true)]
    [InlineData("https://teams.cloud.microsoft/", true)]
    [InlineData("https://app.zoom.us/wc/1/join", true)]
    [InlineData("https://acme.webex.com/meet/x", true)]
    [InlineData("https://notzoom.us/", false)]
    [InlineData("https://chatgpt.com/", false)]
    [InlineData("file:///Users/x/teams.microsoft.com.html", false)]
    [InlineData("not a url", false)]
    public void IsMeetingUrl_matches_a_site_or_its_subdomains(string url, bool expected) =>
        Assert.Equal(expected, ChromeTabs.IsMeetingUrl(url, Sites));

    [Fact]
    public void MeetingTabHost_reads_the_newest_session_of_every_profile()
    {
        var old = Path.Combine(_root, "Default", "Sessions");
        var other = Path.Combine(_root, "Profile 1", "Sessions");
        Directory.CreateDirectory(old);
        Directory.CreateDirectory(other);
        // Default: an older file had Teams, the newest has only chat; Profile 1 has nothing either.
        File.WriteAllBytes(Path.Combine(old, "Session_1"), new Snss().Navigate(1, 0, "https://teams.microsoft.com/").Bytes());
        File.SetLastWriteTimeUtc(Path.Combine(old, "Session_1"), DateTime.UtcNow.AddHours(-2));
        File.WriteAllBytes(Path.Combine(old, "Session_2"), new Snss().Navigate(1, 0, "https://chatgpt.com/").Bytes());
        File.WriteAllBytes(Path.Combine(other, "Session_9"), new Snss().Navigate(5, 0, "https://example.com/").Bytes());
        Assert.Equal("", ChromeTabs.MeetingTabHost(Sites, _root));

        // A Meet tab opens in Profile 1.
        File.WriteAllBytes(Path.Combine(other, "Session_9"),
            new Snss().Navigate(5, 0, "https://example.com/").Navigate(6, 0, "https://meet.google.com/abc-defg-hij").Bytes());
        Assert.Equal("meet.google.com", ChromeTabs.MeetingTabHost(Sites, _root));
    }

    [Fact]
    public void OpenTabUrls_survives_a_length_that_would_overflow()
    {
        // An UpdateTabNavigation whose URL length is near int.MaxValue: skipped, not thrown.
        var payload = new byte[20];
        BitConverter.GetBytes(16).CopyTo(payload, 0);
        BitConverter.GetBytes(1).CopyTo(payload, 4);
        BitConverter.GetBytes(0).CopyTo(payload, 8);
        BitConverter.GetBytes(int.MaxValue - 8).CopyTo(payload, 12);
        var bytes = "SNSS"u8.ToArray().Concat(BitConverter.GetBytes(3))
            .Concat(BitConverter.GetBytes((ushort)(payload.Length + 1))).Append((byte)6).Concat(payload).ToArray();
        Assert.Empty(ChromeTabs.OpenTabUrls(bytes));
    }

    [Fact]
    public void An_encrypted_or_corrupt_session_file_is_unknown_so_the_mic_still_counts_as_a_meeting()
    {
        var sessions = Path.Combine(_root, "Default", "Sessions");
        Directory.CreateDirectory(sessions);
        var encrypted = new Snss().Navigate(1, 0, "https://chatgpt.com/").Bytes();
        BitConverter.GetBytes(4).CopyTo(encrypted, 4); // version 4: encrypted
        File.WriteAllBytes(Path.Combine(sessions, "Session_1"), encrypted);
        Assert.Throws<InvalidDataException>(() => ChromeTabs.OpenTabUrls(encrypted));
        var unknownBefore = ChromeTabs.Unknowns;
        Assert.Null(ChromeTabs.MeetingTabHost(Sites, _root));
        Assert.Equal(unknownBefore + 1, ChromeTabs.Unknowns);
        Assert.Contains("version 4", ChromeTabs.LastError);
    }

    [Fact]
    public void MeetingTabHost_parses_a_file_again_only_once_it_changes()
    {
        var sessions = Path.Combine(_root, "Default", "Sessions");
        Directory.CreateDirectory(sessions);
        var file = Path.Combine(sessions, "Session_1");
        File.WriteAllBytes(file, new Snss().Navigate(1, 0, "https://chatgpt.com/").Bytes());
        var before = ChromeTabs.Reads;
        Assert.Equal("", ChromeTabs.MeetingTabHost(Sites, _root));
        Assert.Equal("", ChromeTabs.MeetingTabHost(Sites, _root));
        Assert.Equal(before + 1, ChromeTabs.Reads);

        File.WriteAllBytes(file, new Snss().Navigate(1, 0, "https://chatgpt.com/").Navigate(2, 0, "https://zoom.us/j/9").Bytes());
        Assert.Equal("zoom.us", ChromeTabs.MeetingTabHost(Sites, _root));
        Assert.Equal(before + 2, ChromeTabs.Reads);
    }

    [Fact]
    public void MeetingTabHost_is_unknown_without_chrome_data()
    {
        Assert.Null(ChromeTabs.MeetingTabHost(Sites, Path.Combine(_root, "missing")));
        Directory.CreateDirectory(Path.Combine(_root, "Default"));
        Assert.Null(ChromeTabs.MeetingTabHost(Sites, _root)); // a profile with no session file says nothing
    }
}

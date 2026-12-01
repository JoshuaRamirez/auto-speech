using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

[Collection("env")]
public sealed class MissedTests : IDisposable
{
    readonly TestEnv env = new();

    public void Dispose() => env.Dispose();

    static Line NewLine(string id = "line-1", string text = "hello there") => new()
    {
        LineId = id,
        Text = text,
        Priority = 3,
        SessionId = "sess-1",
        Source = "autoplay",
        OriginFile = "/tmp/origin.md",
        Sender = "Relay",
    };

    static JsonObject Entry(string id) => Missed.Load().Single(l => Files.Str(l, "id") == id);

    [Fact]
    public void Missed_file_lives_in_the_test_folder() => Assert.StartsWith(env.Root, Paths.MissedFile);

    [Fact]
    public void Put_held_then_missed_keeps_one_entry_with_same_id()
    {
        var line = NewLine();
        var id = Missed.Put(line, Missed.Held, "sound", ["Music"], 1.5);
        Assert.Equal(id, line.MissedId);
        Assert.Equal(8, id.Length);

        var held = Entry(id);
        Assert.Equal("held", Files.Str(held, "status"));
        Assert.Equal("sound", Files.Str(held, "reason"));
        Assert.Null(Files.Num(held, "missed_at"));
        Assert.Equal(1.5, Files.Num(held, "waited_seconds"));
        Assert.Equal("Music", Assert.Single(Assert.IsType<JsonArray>(held["held_for"]))!.GetValue<string>());
        Assert.Equal("hello there", Files.Str(held, "text"));
        Assert.Equal(3.0, Files.Num(held, "priority"));
        Assert.Equal("sess-1", Files.Str(held, "session_id"));
        Assert.Equal("line-1", Files.Str(held, "line_id"));
        Assert.Equal("/tmp/origin.md", Files.Str(held, "origin_file"));
        Assert.Equal("Relay", Files.Str(held, "sender"));
        Assert.Equal("autoplay", Files.Str(held, "source"));

        var again = Missed.Put(line, Missed.MissedStatus, "waited too long");
        Assert.Equal(id, again);
        var missed = Assert.Single(Missed.Load());
        Assert.Equal("missed", Files.Str(missed, "status"));
        Assert.Equal("waited too long", Files.Str(missed, "reason"));
        Assert.NotNull(Files.Num(missed, "missed_at"));
        Assert.Empty(Assert.IsType<JsonArray>(missed["held_for"]));
    }

    [Fact]
    public void Add_records_a_missed_line_by_hand()
    {
        var at = Files.Now() - 60;
        var id = Missed.Add("by hand", "cli", at, " given-id ", "lid", "/o.md", "s9");
        Assert.Equal("given-id", id);
        var e = Entry(id);
        Assert.Equal("missed", Files.Str(e, "status"));
        Assert.Equal("added", Files.Str(e, "reason"));
        Assert.Equal("by hand", Files.Str(e, "text"));
        Assert.Equal(at, Files.Num(e, "queued_at"));
        Assert.Equal(2.0, Files.Num(e, "priority"));
        Assert.Equal("lid", Files.Str(e, "line_id"));
        Assert.Equal("s9", Files.Str(e, "session_id"));
        Assert.Equal("cli", Files.Str(e, "sender"));

        var generated = Missed.Add("second", null, null, null, null, null, null);
        Assert.Equal(8, generated.Length);
        Assert.Equal(2, Missed.Load().Count);
    }

    [Fact]
    public void Add_with_same_id_replaces()
    {
        Missed.Add("one", null, null, "same", null, null, null);
        Missed.Add("two", null, null, "same", null, null, null);
        Assert.Equal("two", Files.Str(Assert.Single(Missed.Load()), "text"));
    }

    [Fact]
    public void Remove_takes_one_entry_off()
    {
        var a = Missed.Add("a", null, null, null, null, null, null);
        var b = Missed.Add("b", null, null, null, null, null, null);
        Missed.Remove(a);
        Missed.Remove("");
        Missed.Remove("not-there");
        Assert.Equal(b, Files.Str(Assert.Single(Missed.Load()), "id"));
    }

    [Fact]
    public void Clear_returns_count_and_empties()
    {
        Missed.Add("a", null, null, null, null, null, null);
        Missed.Add("b", null, null, null, null, null, null);
        Assert.Equal(2, Missed.Clear());
        Assert.Empty(Missed.Load());
        Assert.Equal(0, Missed.Clear());
    }

    [Fact]
    public void SettleHeld_turns_held_into_missed_and_leaves_missed_alone()
    {
        var held = Missed.Put(NewLine("h"), Missed.Held, "sound", ["Zoom"]);
        var missed = Missed.Add("m", null, null, null, null, null, null);
        Missed.SettleHeld("daemon restarted");

        var h = Entry(held);
        Assert.Equal("missed", Files.Str(h, "status"));
        Assert.Equal("daemon restarted", Files.Str(h, "reason"));
        Assert.NotNull(Files.Num(h, "missed_at"));
        Assert.Equal("added", Files.Str(Entry(missed), "reason"));
    }

    [Fact]
    public void Entries_older_than_a_day_are_dropped_on_load()
    {
        var now = Files.Now();
        Missed.Add("old", null, now - Missed.MaxAgeSeconds - 10, "old", null, null, null);
        Missed.Add("fresh", null, now - Missed.MaxAgeSeconds + 600, "fresh", null, null, null);

        var ids = Missed.Load().Select(l => Files.Str(l, "id")).ToList();
        Assert.Equal(["fresh"], ids);

        // The next write drops it from the file too.
        Missed.Remove("none");
        var raw = JsonNode.Parse(File.ReadAllText(Paths.MissedFile))!["lines"]!.AsArray();
        Assert.Single(raw);
    }

    [Fact]
    public void File_has_version_one_and_lines_array()
    {
        Missed.Add("v", null, null, null, null, null, null);
        var root = JsonNode.Parse(File.ReadAllText(Paths.MissedFile))!.AsObject();
        Assert.Equal(1, root["version"]!.GetValue<int>());
        Assert.Single(root["lines"]!.AsArray());
        Assert.True(File.Exists(Paths.MissedFile + ".lock"));
    }

    [Fact]
    public void Load_missing_file_is_empty() => Assert.Empty(Missed.Load());
}

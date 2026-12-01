using System.Text.Json.Nodes;

namespace AutoSpeech.Tests;

[Collection("env")]
public sealed class LedgerTests : IDisposable
{
    readonly TestEnv env = new();

    public void Dispose() => env.Dispose();

    static readonly string[] RecordFields =
    [
        "line_id", "state", "text", "queued_at", "synth_started", "playing_at", "done_at", "dropped_at",
        "reason", "sends", "plays", "retries", "missed_id", "in_pass",
    ];

    [Fact]
    public void Lines_file_lives_in_the_test_folder()
    {
        Assert.StartsWith(env.Root, Paths.LinesFile);
        Assert.StartsWith(env.Root, Paths.MissedFile);
        Assert.StartsWith(env.Root, Paths.Home);
    }

    [Fact]
    public void Admit_new_line_returns_null_and_writes_record()
    {
        var now = Files.Now();
        Assert.Null(Ledger.Admit("a1", "hello", now));

        var rec = Ledger.Get("a1");
        Assert.NotNull(rec);
        Assert.Equal("queued", Files.Str(rec, "state"));
        Assert.Equal("hello", Files.Str(rec, "text"));
        Assert.Equal(now, Files.Num(rec, "queued_at"));
        Assert.Equal(1.0, Files.Num(rec, "sends"));
    }

    [Fact]
    public void Admit_truncates_text_to_sixty_chars()
    {
        Ledger.Admit("long", new string('x', 200), Files.Now());
        Assert.Equal(60, Files.Str(Ledger.Get("long"), "text")!.Length);
    }

    [Fact]
    public void Admit_blocks_queued_and_counts_sends()
    {
        var now = Files.Now();
        Ledger.Admit("q", "t", now);
        var block = Ledger.Admit("q", "t", now + 1);
        Assert.NotNull(block);
        Assert.Equal("queued", Files.Str(block, "state"));
        Assert.Equal(2.0, Files.Num(block, "sends"));
        Assert.Single(Ledger.Load());
        Assert.Equal(2.0, Files.Num(Ledger.Get("q"), "sends"));
    }

    [Fact]
    public void Admit_blocks_playing()
    {
        Ledger.Admit("p", "t", Files.Now());
        Ledger.Playing("p", 0);
        var block = Ledger.Admit("p", "t", Files.Now());
        Assert.NotNull(block);
        Assert.Equal("playing", Files.Str(block, "state"));
        Assert.Equal(1.0, Files.Num(block, "plays"));
    }

    [Fact]
    public void Admit_blocks_done_within_a_day_and_allows_after()
    {
        Ledger.Admit("d", "t", Files.Now());
        Ledger.Done("d", 1234);
        var doneAt = Files.Num(Ledger.Get("d"), "done_at")!.Value;

        Assert.NotNull(Ledger.Admit("d", "t", doneAt + 3600));
        Assert.NotNull(Ledger.Admit("d", "t", doneAt + Ledger.DedupDoneSeconds - 1));
        Assert.Null(Ledger.Admit("d", "t", doneAt + Ledger.DedupDoneSeconds + 1));
        Assert.Equal("queued", Files.Str(Ledger.Get("d"), "state"));
        Assert.Single(Ledger.Load());
    }

    [Fact]
    public void Admit_readmits_after_dropped()
    {
        Ledger.Admit("x", "t", Files.Now());
        Ledger.Dropped("x", "stale");
        Assert.Equal("dropped", Files.Str(Ledger.Get("x"), "state"));

        Assert.Null(Ledger.Admit("x", "t again", Files.Now()));
        var rec = Ledger.Get("x");
        Assert.Equal("queued", Files.Str(rec, "state"));
        Assert.Equal("t again", Files.Str(rec, "text"));
        Assert.Single(Ledger.Load());
    }

    [Fact]
    public void Done_sets_heard_ms_and_not_cut_short()
    {
        Ledger.Admit("d", "t", Files.Now());
        Ledger.SynthStarted("d");
        Ledger.Playing("d", 0);
        Ledger.Done("d", 4200);
        var rec = Ledger.Get("d")!;
        Assert.Equal("done", Files.Str(rec, "state"));
        Assert.Equal(4200.0, Files.Num(rec, "heard_ms"));
        Assert.False(Files.Bool(rec, "cut_short"));
        Assert.NotNull(Files.Num(rec, "done_at"));
        Assert.NotNull(Files.Num(rec, "synth_started"));
        Assert.NotNull(Files.Num(rec, "playing_at"));
        Assert.Equal(1.0, Files.Num(rec, "plays"));
    }

    [Fact]
    public void Dropped_sets_heard_ms_cut_short_reason_and_missed_id()
    {
        Ledger.Admit("c", "t", Files.Now());
        Ledger.Playing("c", 0);
        Ledger.Dropped("c", "interrupted", 800, "m123");
        var rec = Ledger.Get("c")!;
        Assert.Equal("dropped", Files.Str(rec, "state"));
        Assert.Equal("interrupted", Files.Str(rec, "reason"));
        Assert.Equal(800.0, Files.Num(rec, "heard_ms"));
        Assert.True(Files.Bool(rec, "cut_short"));
        Assert.Equal("m123", Files.Str(rec, "missed_id"));
        Assert.NotNull(Files.Num(rec, "dropped_at"));
    }

    [Fact]
    public void Dropped_unheard_is_not_cut_short_and_defaults_reason()
    {
        Ledger.Admit("u", "t", Files.Now());
        Ledger.Dropped("u", "");
        var rec = Ledger.Get("u")!;
        Assert.Equal("failed", Files.Str(rec, "reason"));
        Assert.Equal(0.0, Files.Num(rec, "heard_ms"));
        Assert.False(Files.Bool(rec, "cut_short"));
    }

    [Fact]
    public void Dropped_does_not_undo_done()
    {
        Ledger.Admit("k", "t", Files.Now());
        Ledger.Done("k", 10);
        Ledger.Dropped("k", "late", 5);
        Ledger.Requeued("k", 5);
        var rec = Ledger.Get("k")!;
        Assert.Equal("done", Files.Str(rec, "state"));
        Assert.Equal(10.0, Files.Num(rec, "heard_ms"));
    }

    [Fact]
    public void Requeued_sets_heard_ms_cut_short_and_counts_retry()
    {
        Ledger.Admit("r", "t", Files.Now());
        Ledger.Playing("r", 0);
        Ledger.Requeued("r", 1500);
        var rec = Ledger.Get("r")!;
        Assert.Equal("queued", Files.Str(rec, "state"));
        Assert.Null(Files.Num(rec, "playing_at"));
        Assert.Equal(1.0, Files.Num(rec, "retries"));
        Assert.Equal(1500.0, Files.Num(rec, "heard_ms"));
        Assert.True(Files.Bool(rec, "cut_short"));
    }

    [Fact]
    public void Moves_on_unknown_or_empty_id_do_nothing()
    {
        Ledger.Done("nobody", 1);
        Ledger.Dropped("", "x");
        Assert.Empty(Ledger.Load());
        Assert.False(File.Exists(Paths.LinesFile));
    }

    [Fact]
    public void Answer_reports_unknown_and_known()
    {
        var unknown = Ledger.Answer("zz");
        Assert.Equal("unknown", Files.Str(unknown, "state"));
        Assert.Equal("zz", Files.Str(unknown, "id"));

        Ledger.Admit("kn", "t", Files.Now());
        var known = Ledger.Answer("kn");
        Assert.Equal("queued", Files.Str(known, "state"));
        Assert.Equal("kn", Files.Str(known, "id"));
    }

    [Fact]
    public void Lines_json_has_lines_array_with_listed_fields()
    {
        Ledger.Admit("s1", "shape", Files.Now());
        var root = JsonNode.Parse(File.ReadAllText(Paths.LinesFile)) as JsonObject;
        Assert.NotNull(root);
        var arr = Assert.IsType<JsonArray>(root["lines"]);
        var rec = Assert.IsType<JsonObject>(Assert.Single(arr));
        foreach (var f in RecordFields) Assert.True(rec.ContainsKey(f), $"missing field {f}");
        Assert.Null(rec["synth_started"]);
        Assert.Null(rec["playing_at"]);
        Assert.Null(rec["done_at"]);
        Assert.Null(rec["dropped_at"]);
        Assert.Equal("", Files.Str(rec, "reason"));
        Assert.Equal(0.0, Files.Num(rec, "plays"));
        Assert.Equal(0.0, Files.Num(rec, "retries"));
        Assert.Equal("", Files.Str(rec, "missed_id"));
        Assert.False(Files.Bool(rec, "in_pass"));
    }

    [Fact]
    public void Trim_at_max_lines_drops_settled_first_and_keeps_unsettled()
    {
        var now = Files.Now();
        var arr = new JsonArray();
        arr.Add(new JsonObject { ["line_id"] = "unsettled-0", ["state"] = "queued", ["queued_at"] = now });
        arr.Add(new JsonObject { ["line_id"] = "unsettled-1", ["state"] = "playing", ["queued_at"] = now });
        for (var i = 2; i < Ledger.MaxLines; i++)
            arr.Add(new JsonObject { ["line_id"] = $"done-{i}", ["state"] = "done", ["done_at"] = now - 200000 });
        Files.WriteJson(Paths.LinesFile, new JsonObject { ["lines"] = arr });

        Assert.Null(Ledger.Admit("new-1", "t", now));
        Assert.Null(Ledger.Admit("new-2", "t", now));

        var lines = Ledger.Load();
        Assert.Equal(Ledger.MaxLines, lines.Count);
        var ids = lines.Select(l => Files.Str(l, "line_id")).ToHashSet();
        Assert.Contains("unsettled-0", ids);
        Assert.Contains("unsettled-1", ids);
        Assert.Contains("new-1", ids);
        Assert.Contains("new-2", ids);
        Assert.DoesNotContain("done-2", ids);
        Assert.DoesNotContain("done-3", ids);
        Assert.Contains("done-4", ids);
    }

    [Fact]
    public void Trim_with_nothing_settled_drops_oldest()
    {
        var now = Files.Now();
        var arr = new JsonArray();
        for (var i = 0; i < Ledger.MaxLines; i++)
            arr.Add(new JsonObject { ["line_id"] = $"q-{i}", ["state"] = "queued", ["queued_at"] = now });
        Files.WriteJson(Paths.LinesFile, new JsonObject { ["lines"] = arr });

        Assert.Null(Ledger.Admit("newest", "t", now));
        var lines = Ledger.Load();
        Assert.Equal(Ledger.MaxLines, lines.Count);
        Assert.Equal("q-1", Files.Str(lines[0], "line_id"));
        Assert.Equal("newest", Files.Str(lines[^1], "line_id"));
    }

    [Fact]
    public void Load_tolerates_missing_or_corrupt_file()
    {
        Assert.Empty(Ledger.Load());
        Files.WriteAtomic(Paths.LinesFile, "{ not json");
        Assert.Empty(Ledger.Load());
    }

    [Fact]
    public void Files_num_reads_in_memory_ints_and_strings()
    {
        var o = new JsonObject { ["i"] = 3, ["l"] = 4L, ["d"] = 1.5, ["s"] = "2.5", ["b"] = true };
        Assert.Equal(3.0, Files.Num(o, "i"));
        Assert.Equal(4.0, Files.Num(o, "l"));
        Assert.Equal(1.5, Files.Num(o, "d"));
        Assert.Equal(2.5, Files.Num(o, "s"));
        Assert.Null(Files.Num(o, "b"));
        Assert.Null(Files.Num(o, "missing"));
        Assert.True(Files.Bool(o, "b"));
        Assert.Equal("3", Files.Str(o, "i"));
    }
}

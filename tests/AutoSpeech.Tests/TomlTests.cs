namespace AutoSpeech.Tests;

[Collection("env")]
public sealed class TomlTests : IDisposable
{
    readonly TestEnv env = new();

    public void Dispose() => env.Dispose();

    const string SpeakerToml = """
        # auto-speech speaker names
        # kept across rewrites

        [speaker]
        announce = true
        gap_seconds = 90
        ratio = 0.75
        negative = -3
        prefix = "From # the desk" # a trailing comment

        [speaker.names]
        "0f7c2a9e-1111-2222-3333-444455556666" = "Relay"
        "session with space" = "Desk"
        plain_key = "Plain"
        """;

    [Fact]
    public void Parse_reads_sections_quoted_keys_numbers_bools_and_comments()
    {
        var doc = Toml.Parse(SpeakerToml);

        Assert.True(doc.GetBool("speaker", "announce"));
        Assert.Equal(90.0, doc.GetNumber("speaker", "gap_seconds"));
        Assert.Equal(0.75, doc.GetNumber("speaker", "ratio"));
        Assert.Equal(-3.0, doc.GetNumber("speaker", "negative"));
        Assert.Equal("From # the desk", doc.GetString("speaker", "prefix"));
        Assert.Equal("Relay", doc.GetString("speaker.names", "0f7c2a9e-1111-2222-3333-444455556666"));
        Assert.Equal("Desk", doc.GetString("speaker.names", "session with space"));
        Assert.Equal("Plain", doc.GetString("speaker.names", "plain_key"));
    }

    [Fact]
    public void Parse_false_and_missing_values()
    {
        var doc = Toml.Parse("[a]\nflag = false\n");
        Assert.False(doc.GetBool("a", "flag"));
        Assert.Null(doc.GetBool("a", "missing"));
        Assert.Null(doc.GetString("nope", "flag"));
        Assert.Null(doc.GetString("a", "flag"));
    }

    [Fact]
    public void Parse_multi_line_string_array_with_comments()
    {
        var text = """
            [sound_yield]
            apps = [
              "Music",   # the music app
              "zoom.us",
              "Quick # Time",
              "with \"quote\"",
            ]
            after = "x"
            """;
        var doc = Toml.Parse(text);
        Assert.Equal(["Music", "zoom.us", "Quick # Time", "with \"quote\""], doc.GetList("sound_yield", "apps"));
        Assert.Equal("x", doc.GetString("sound_yield", "after"));
    }

    [Fact]
    public void Parse_single_line_array_and_empty_array()
    {
        var doc = Toml.Parse("[q]\nlist = [\"a\", \"b]\"]\nnone = []\n");
        Assert.Equal(["a", "b]"], doc.GetList("q", "list"));
        Assert.Empty(doc.GetList("q", "none")!);
    }

    [Fact]
    public void Parse_root_keys_go_to_empty_section()
    {
        var doc = Toml.Parse("enabled = true\n[x]\ny = 1\n");
        Assert.True(doc.GetBool("", "enabled"));
        Assert.Equal(1.0, doc.GetNumber("x", "y"));
    }

    [Fact]
    public void Parse_string_escapes()
    {
        var doc = Toml.Parse("[s]\nv = \"a\\tb\\nc \\\"q\\\" \\\\ d\"\n");
        Assert.Equal("a\tb\nc \"q\" \\ d", doc.GetString("s", "v"));
    }

    [Fact]
    public void Serialize_round_trips_values()
    {
        var doc = Toml.Parse(SpeakerToml);
        doc.Section("speaker")["apps"] = new List<string> { "Music", "with \"q\"" };
        var again = Toml.Parse(Toml.Serialize(doc));

        Assert.True(again.GetBool("speaker", "announce"));
        Assert.Equal(90.0, again.GetNumber("speaker", "gap_seconds"));
        Assert.Equal(0.75, again.GetNumber("speaker", "ratio"));
        Assert.Equal("From # the desk", again.GetString("speaker", "prefix"));
        Assert.Equal(["Music", "with \"q\""], again.GetList("speaker", "apps"));
        Assert.Equal("Relay", again.GetString("speaker.names", "0f7c2a9e-1111-2222-3333-444455556666"));
        Assert.Equal("Desk", again.GetString("speaker.names", "session with space"));
    }

    [Fact]
    public void Serialize_writes_integers_without_decimal_point()
    {
        var doc = new Toml.Doc();
        doc.Section("a")["n"] = 90.0;
        doc.Section("a")["f"] = 0.5;
        var text = Toml.Serialize(doc);
        Assert.Contains("n = 90\n", text);
        Assert.Contains("f = 0.5\n", text);
    }

    [Fact]
    public void Save_keeps_leading_comment_block()
    {
        var path = env.PathIn("cfg/speaker.toml");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, SpeakerToml);

        var doc = Toml.Load(path);
        doc.Section("speaker.names")["new-session"] = "Fresh";
        Toml.Save(path, doc);

        var text = File.ReadAllText(path);
        Assert.StartsWith("# auto-speech speaker names\n# kept across rewrites\n", text);
        var again = Toml.Load(path);
        Assert.Equal("Fresh", again.GetString("speaker.names", "new-session"));
        Assert.Equal("Relay", again.GetString("speaker.names", "0f7c2a9e-1111-2222-3333-444455556666"));
    }

    [Fact]
    public void Serialize_with_header_comment_puts_it_first()
    {
        var doc = new Toml.Doc();
        doc.Section("a")["b"] = true;
        var text = Toml.Serialize(doc, "# head\n# two\n");
        Assert.StartsWith("# head\n# two\n", text);
        Assert.True(Toml.Parse(text).GetBool("a", "b"));
    }

    [Fact]
    public void Load_missing_file_is_empty_doc()
    {
        Assert.Empty(Toml.Load(env.PathIn("absent.toml")));
        Assert.Equal("", Toml.LeadingComments(env.PathIn("absent.toml")));
    }
}

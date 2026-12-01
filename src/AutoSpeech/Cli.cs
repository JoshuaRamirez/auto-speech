namespace AutoSpeech;

/// <summary>The CLI entry: every verb is routed by <see cref="CliDispatch"/>.</summary>
public static class Cli
{
    public static int Run(string[] args) => CliDispatch.Run(args);
}

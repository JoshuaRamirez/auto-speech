using AutoSpeech;

// One binary, three roles: `auto-speech daemon` (the always-on audio host launchd runs),
// `auto-speech mcp` (the stdio MCP server), and every other word is the CLI.
return args.Length > 0 && args[0] == "daemon" ? Daemon.Run(args[1..])
    : args.Length > 0 && args[0] == "mcp" ? Mcp.Run(args[1..])
    : Cli.Run(args);

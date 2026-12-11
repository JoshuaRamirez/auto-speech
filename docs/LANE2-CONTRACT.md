# Lane 2 contract: CLI verbs, socket client, lifecycle hooks (agent/auto-speech-csharp-cli)

All files: namespace AutoSpeech; public static classes; procedural, no DI/interfaces. .NET 10, nullable on, implicit usings on.
Base files (coordinator's, do not edit): Paths.cs, Files.cs, Toml.cs, Ledger.cs, Missed.cs, Line.cs, Client.cs, Daemon.cs, Mcp.cs, Synth.cs, Wav.cs, Program.cs.
Only Cli.cs gets a one-line change: `public static int Run(string[] args) => CliDispatch.Run(args);`

## Daemon wire protocol (Unix socket Paths.Socket, one JSON object per line each way; transport = Client.Send / Client.SendEnsuring)
Requests carry "action": ping | speak {text, priority 0-4, wav?, session_id?, line_id?, source_hash?, source?} | play_cache {source_hash, priority, session_id?}
| play_history {line_id} | replay {ordinal} | interrupt {session_id?, source} | resume | pause | restart
| seek {mode: relative|absolute|end, seconds} | queue | status {line_id?}
| missed_add {text, source?, at?, id?, line_id?, origin_file?, session_id?} | missed_play | missed_clear | shutdown.
Replies: {status: ok|queued|error, message?, ...}. resume -> was_stopped, set_aside. queue -> items[], playing.
Priorities: 0 alarm (cuts the line playing, never held), 1 user_interrupt, 2 explicit (speak/MCP default), 3 autoplay (hook stop), 4 narration.

## SocketClient.cs  (static class SocketClient)
  JsonObject SpeakRequest(string text, int priority, string? sessionId, string? lineId, string? sourceHash, string? source)
  JsonObject PlayCacheRequest(string sourceHash, int priority, string? sessionId)
  JsonObject PlayHistoryRequest(string lineId)
  JsonObject ReplayRequest(int ordinal)
  JsonObject InterruptRequest(string? sessionId, string source)
  JsonObject SimpleRequest(string action)            // ping, resume, pause, restart, queue, shutdown, missed_play, missed_clear
  JsonObject StatusRequest(string? lineId)
  JsonObject MissedAddRequest(string text, string? source, double? at, string? id, string? lineId, string? originFile, string? sessionId)
  bool TryParseSeek(string? target, out JsonObject? request, out string error)   // "+N" "-N" "N" "end"; rejects empty, NaN/inf, negative absolute
  bool IsOk(JsonObject? reply)                       // status is "ok" or "queued"
  JsonObject? Call(JsonObject request, bool ensureDaemon = true, int timeoutMs = 5000)
  Func<JsonObject, JsonObject?>? Transport { get; set; }   // test seam; when non-null Call uses it instead of the socket
  Null keys are omitted from requests, never sent as null.

## ConfigCommands.cs  (static class ConfigCommands)
  int Autoplay(string[] args, TextWriter stdout, TextWriter stderr)   // args after "autoplay": on|off|status|mode [v]|scope [all|solo] ; --session-id X
  int Narrate(string[] args, TextWriter stdout, TextWriter stderr)    // args after "narrate": on|off|status [--json]|stop|restart [--when-quiet] [--timeout S]|config [show|edit|path]
  bool IsEnrolled(string? sessionId)        // file Paths.AutoplayEnabledDir/<sid>
  void Enroll(string sessionId); void Withdraw(string sessionId)
  string? SoloSession()                      // trimmed contents of Paths.AutoplaySoloFile, null if absent/empty
  bool SessionAllowed(string? sessionId)     // no solo marker, empty sid, or sid == solo -> true
  bool NarrateEnabled(string? sessionId)     // file Paths.NarrateSessionsDir/<sid>
  void SetNarrate(string sessionId, bool on)
  (string Mode, string SummarySize) AutoplayMode()   // from ~/.config/auto-speech/autoplay.toml [autoplay] mode/summary_size, default ("summary","small")

## Hooks.cs  (static class Hooks)
  int Run(string[] args, TextReader stdin, TextWriter stdout, TextWriter stderr)   // args after "hook": stop | narrator | bootstrap [--force]
  int Stop(string payloadJson, TextWriter stderr)
  int Narrator(string payloadJson, string cwd, TextWriter stderr)
  int Bootstrap(bool force, TextWriter stderr)
  string? SpeechText(JsonObject payload)     // what Stop would say; null = say nothing
  string CleanForSpeech(string markdown)     // strip code fences/blocks, inline backticks, headings, tables, bullets, link urls, html
  string NarratorEventsFile                  // Path.Combine(Paths.RuntimeDir, "auto-speech-narrator-events.jsonl")
  Func<JsonObject, JsonObject?>? Send { get; set; }   // test seam for the speak request; default SocketClient.Call(req, ensureDaemon:false, 1500)
  Hooks always exit 0 and never send interrupt (a prompt in session A must never stop session B's speech).

## CliDispatch.cs  (static class CliDispatch)
  const int ExitOk = 0, ExitFailure = 1, ExitInvalidInput = 2, ExitNoSession = 2, ExitNoHistoryLine = 2, ExitIpcFail = 3, ExitBadArg = 4, ExitPlaybackFail = 6, ExitInterrupted = 130
  int Run(string[] args)  => Run(args, Console.In, Console.Out, Console.Error, !Console.IsInputRedirected)
  int Run(string[] args, TextReader stdin, TextWriter stdout, TextWriter stderr, bool stdinIsTty)
  Verbs: speak, replay, pause, resume, restart, stop, seek, autoplay, narrate, missed, queue, hook, --version, help/-h/--help.
  sound-yield|yield|speaker|history|doctor|update: owned by Lane 3; routed through one method FeatureVerb(string verb, string[] rest, ...) that
  prints "auto-speech <verb>: built by the features lane, not wired in this branch yet" and returns ExitInvalidInput (coordinator rewires on merge).

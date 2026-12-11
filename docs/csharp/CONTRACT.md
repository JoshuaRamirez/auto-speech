# auto-speech C# — shared contract for parallel work

Branch: `agent/auto-speech-csharp-rad` (coordinator: the session holding `task:auto-speech-csharp-rad-replace`).
Peers branch from it as `agent/auto-speech-csharp-<area>` and open PRs **into this branch**, touching only the files
they own. Never force-push. Run .NET tests through `desk-live tests run <task> -- dotnet test AutoSpeech.slnx`.
All C# work goes through the Roslyn MCP (outline, diagnostics, `add_missing_usings` → `remove_unused_usings` →
`sort_usings` → `format_document` → `get_diagnostics`); no grep/sed/python on `.cs` files.

Style: plain procedural C#. Static classes, focused functions, explicit state. No DI, no interfaces until two
callers need one. JSON through `System.Text.Json.Nodes` only (the binary is NativeAOT: no reflection serializers).

## One binary

`src/AutoSpeech` builds `auto-speech` (NativeAOT, osx-arm64). `Program.cs` routes:
`auto-speech daemon …` → `Daemon.Run`, `auto-speech mcp` → `Mcp.Run`, everything else → `Cli.Run`.

## File ownership

| Owner | Files |
|---|---|
| Coordinator (core) | `Program.cs`, `Paths.cs`, `Files.cs`, `Toml.cs`, `Ledger.cs`, `Missed.cs`, `Line.cs`, `Wav.cs`, `Synth.cs`, `AudioOut.cs`, `Daemon*.cs`, `Client.cs`, `History.cs` (export/prune, called by the daemon) |
| CLI/Hooks peer | `Cli.cs` (+ `Cli*.cs`), `Autoplay.cs`, `Narrate.cs`, `Hooks.cs` |
| MCP/SoundYield/Speaker/History/Doctor peer | `Mcp.cs`, `SoundYield.cs`, `Speaker.cs`, `HistoryCommands.cs`, `MissedCommands.cs`, `Doctor.cs` |
| E2E/Cutover peer | `tests/**`, `bin/auto-speech`, `plugin/.mcp.json`, `plugin/scripts/shell/*`, `plugins/antigravity/*`, `setup/*` (launchd plist, install), Python removal |

Each area's command logic lives in its own file as `public static int Run(string[] args)` style entry points
(e.g. `SoundYield.Command(string[] args)`), and `Cli.cs` only routes to them. MCP tools call the same functions
the CLI calls and capture their text output.

## Paths (`Paths.cs`)

- Socket `/tmp/auto-speech-daemon.sock` (`$AUTO_SPEECH_TMP_ROOT` moves it and all runtime state; tests always set it).
- State `~/.local/state/auto-speech/` (`lines.json`, `missed.json` + `.lock`, `history/`); under `$AUTO_SPEECH_TMP_ROOT/state` when private.
- Config `~/.config/auto-speech/*.toml` (`speaker.toml`, `sound-yield.toml`, `history.toml`, `autoplay.toml`, `narrator.toml`, new `queue.toml`).
- Markers `~/.claude/auto-speech.disabled` (global mute), `~/.claude/auto-speech-autoplay-enabled/<session>`.
- `$AUTO_SPEECH_HOME` replaces the home folder in tests.

## Socket protocol (daemon)

One JSON object per line in, one JSON object per line back, then the connection closes.
Every reply has `"status": "ok" | "queued" | "error"`, `"action"`, and on error `"message"`.

| action | request fields | reply |
|---|---|---|
| `ping` | — | `{status:ok, pid}` |
| `speak` | `text` (optional with `wav`), `priority` (0–4; 0 = alarm), `wav?` (full path of a 16-bit WAV to play instead of words; the text then labels it), `session_id?`, `line_id?`, `hold?` (default true), `missed_id?`, `origin_file?`, `sender?`, `source?` | `{status:queued, line_id, position}` or `{status:ok, line:{…ledger record…}}` when the id is already queued/playing/done today |
| `play_history` | `line_id` or `wav` + `text` | `{status:queued, line_id}` |
| `interrupt` | `session_id?`, `source?` | stops the playing line **only if it is that session's** (or no session given = stop current), purges that session's queued lines only; the cut line goes on the missed list (reason "cut short") |
| `session_prompt` | `session_id` | a new prompt in that session: drops only its P4 narration (playing or queued). Its P3 replies, P1/P2 and every other session's lines stay and play in turn (the #37 queuing fix: lines queue, never interrupt) |
| `stop` | — | stops current, purges the whole queue (explicit user stop) |
| `pause` / `resume` / `restart` | — | |
| `seek` | `to`: `"+N"`, `"-N"`, `"N"`, `"end"` (seconds), **or** `mode`: `relative`\|`absolute`\|`end` + `seconds` | `{position_ms}` |
| `skip` | — | ends the current line (marked cut short), next plays |
| `status` | `line_id?` (adds `line`: its ledger record) | `{status:ok, pid, uptime_s, playing:{line_id,text,priority,session_id,position_ms,duration_ms,paused}, queue:[…], queue_depth, holding:{for:[…], since}, audio:{open, device, underruns, buffers}, replays_history:true}` |
| `queue` | — | `{status:ok, items:[{line_id, text, priority, session_id, queued_at, state}], lines:(same), playing:{…}\|null}` |
| `resume` | — | `{playing, was_stopped, set_aside}` (set_aside = lines on the missed list) |
| `missed_add` | `text`, `source?`, `at?`, `id?`, `line_id?`, `origin_file?`, `session_id?` | `{id}` |
| `play_cache` | — | always `error`: the C# daemon keeps no source-hash cache |
| `shutdown` | — | daemon exits (launchd restarts it) |
| `missed_play` | — | queues every missed line (P2, hold=false), oldest first |
| `reload` | — | re-reads config files |

Priorities: 1 user interrupt/replay (preempts: the cut line is requeued), 2 explicit speak/MCP, 3 turn autoplay,
4 tool narration. Lines play highest priority first, then oldest. A session's prompt never touches another
session's lines.

## What the daemon writes

- `lines.json` — ledger records `{line_id, state: queued|playing|done|dropped, text(60), queued_at, synth_started, playing_at, done_at, dropped_at, reason, sends, plays, retries, missed_id, in_pass, heard_ms, cut_short}`. The Desk reads it.
- `missed.json` — `{version:1, lines:[{id, text, queued_at, status: held|missed, reason, held_for[], waited_seconds, missed_at, priority, session_id, line_id, origin_file, sender, …}]}`.
- `history/<yyyyMMdd-HHmmss-fff>-<id8>.wav` + `.json` sidecar `{version, id, text, spoken_at, spoken_at_epoch, sender{session_id,name}, priority, priority_name, duration_seconds, heard_ms, cut_short, word_timings{…}, wav, voice_id:"system", speed:1.0, source_hash:null, origin_file, line_id}`.

## Daemon → peer hooks the daemon calls

- `SoundYield.WhoHolds() : List<string>` — labels of other apps playing sound that should hold speech now (empty = free to play). The daemon excludes its own pid.
- `Speaker.Prefix(string? sessionId, double now) : string?` — the words to say before a line when the speaker changed or the quiet gap passed (null = say nothing), and it records the speaker as last.
- `Speaker.NameOf(string? sessionId) : string?` — the sender name for sidecars and the missed list.

## Notes for the test lanes (2026-12-01 13:45)

- `AUTO_SPEECH_SINK=null` plays to the null sink: the same buffers and positions at real speed, nothing reaches a
  speaker. The test assembly sets it for itself and every daemon it starts (`QuietAudio`), so no test makes a sound;
  `AUTO_SPEECH_LIVE_AUDIO=1` leaves the real speaker on. Keep test lines short, keep audio tests in the `audio`
  collection, and send `hold:false` (or write
  `[sound_yield] enabled = false` into the private home) so another app's sound on this Mac cannot hold them.
- Lines queue; only an alarm or a P1 cuts the line playing (the cut line is requeued). An alarm (priority 0) cuts
  anything but another alarm, plays first, is never held, yielded, set aside in a meeting or dropped as stale. A P1
  cuts P2-P4, never an alarm. A P2, P3 or P4 never cuts anything, whatever is playing. A reply's next clip
  (`<id>-cN`, same session) plays before any other line except an alarm or a P1.
- The ledger record (`status {line_id}` → `line`) has `state` queued|playing|done|dropped (never `cut_short`;
  a cut line is `dropped` with `cut_short: true`), plus `heard_ms` and `duration_ms`.
- The Roslyn workspace loads: NativeAOT is publish-only (`-p:PublishAot=true`), and publish uses the patched
  10.0.15 runtime and ILCompiler packs (GHSA-p3jp-9v83-76w9). No ILCompiler PackageReference is needed.

## Known follow-up (not in the first working set)

- Tool narration: `hook narrator` and the MCP `narrate_event` append to `<RuntimeDir>/auto-speech-narrator-events.jsonl`
  as before, but the C# daemon does not yet read that file and summarise it into P4 speech (the Python narrator used a
  local MLX model). On 2026-12-01 no session was narrating (one stale enrolment from 22 Nov, no event log on disk).

# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).
The Chrome extension under `chrome-extension/` is versioned independently
(its own changelog lives in `chrome-extension/README.md`).

## [Unreleased]

### Changed
- **Render, playback and history WAVs raised from 24 kHz to 48 kHz (2026-12-14).** `Wav.SampleRate`
  is now `48000` (16-bit mono LPCM), so `Synth` passes `--data-format=LEI16@48000` to `say`,
  `AudioOut` opens its Core Audio `AudioQueue` at 48 kHz, `SpeechHistory.ArchivePcm` writes 48 kHz
  history WAVs, and `Doctor` runs its audio self-check at `Wav.SampleRate`. `say`'s native default
  (when `--data-format` is omitted) is 22,050 Hz, whereas 48 kHz preserves the Siri neural voice's
  full high-frequency bandwidth above 12 kHz and matches macOS's standard 48 kHz output path.
  `Wav.ReadMono` still resamples older 24 kHz history entries and external WAVs on read, and
  word timings, playback, missed lines and history export remain unchanged.

### Fixed
- **Every clip is in the system default voice (2026-12-11).** At 16:59 one autoplay clip came out in
  compact Samantha, the old voice `say` falls back to, silently and with exit 0, when it cannot load the
  Spoken Content default (here the Siri voice com.apple.siri.natural.Aaron). It was the only such clip in a
  week of 1,996, and the spacing markup was not the cause. Each rendered chunk's median pitch is now measured
  against two reference renders of a probe sentence, the default voice and Samantha, made once to files
  and never played. The references are made in the background when the daemon starts. A clip never waits
  for them; until they are ready it is marked unchecked. A chunk nearer Samantha is rendered again, up to
  three renders. Spacing is unchanged. Where the default voice itself sounds like Samantha (a CI runner),
  the check cannot tell the voices apart and marks clips unchecked.
  Each history entry now records `voice` (the default voice's name), `voice_check`
  (`default`, `fallback` or `unchecked`), `voice_pitch_hz` and `voice_renders`.

### Added
- **An alarm priority, and a line can be a WAV file (2026-12-11).** Priority 0 is the alarm: it cuts
  whatever is playing (the cut line goes back in the queue and plays after it), plays first, and is never
  held, yielded, set aside in a meeting or dropped as stale. A P1 replay or barge-in never cuts an alarm;
  one alarm never cuts another. Everything else is unchanged and decided: any other line, whatever its
  priority, queues behind the line playing. `speak` takes an optional `wav` (a full path to a 16-bit WAV)
  so a line can be a sound, such as a siren, instead of words; on the command line,
  `auto-speech speak --priority 0 --wav PATH`. Neither the 13:57 report nor the new test found two lines
  playing at once: a regression test now holds that two lines at different priorities, sent together or
  a second apart, play one after the other.
- **No test makes a sound (2026-12-11).** `AUTO_SPEECH_SINK=null` now plays to a null sink at real
  speed (the E2E harness already set it, but the C# daemon ignored it, so the daemon and audio tests
  played through the speaker). The test assembly sets it for itself and every daemon it starts;
  `AUTO_SPEECH_LIVE_AUDIO=1` leaves the real speaker on. `status` shows it as `audio.sink`.

### Changed
- **Speech is spaced: real pauses after commas, sentences and paragraphs (2026-12-11).** His words,
  11 Dec: "put spaces in between words and more after paragraphs, and some after each post comma, and
  other ideas, so when it turns into speech it has spacing". Every clip now goes through one spacing
  step before rendering (`Spacing`, called from `Synth.RenderAsync`, so autoplay, speak calls and the
  desk's notices all get it). It writes `[[slnc]]` silences: 250 ms after a comma, 600 ms after a
  sentence, 1.5 s at a paragraph, 500 ms at a line break, 400 ms after a colon, 350 ms before a dash,
  150 ms before "but", "so", "because", "although" and "which", 100 ms before a mid-sentence number and
  900 ms before a closing question; a text with no `[[rate]]` is said at 165 words a minute. Text with
  its own `[[slnc]]` or `[[rate]]` keeps them, and where pauses meet the longer stands. All of it is
  tunable, or off, in the new `[spacing]` table of `autoplay.toml`. A silence between every word
  (`word_gap`) is there too but off: rendered on a sample passage it ran 57 s against 25 s for the
  default and 22 s unspaced, one word at a time. Samples: `tests/outputs/spacing-samples/`.
- **Chrome using the microphone is never a meeting (2026-12-10).** His own answer, 10 Dec: "no: Chrome
  using the mic does not count as a meeting". This replaces the meeting-site rule below: Chrome is off the
  default `meeting_apps`, its tabs are no longer read, and the `meeting_sites` key is gone (an old
  settings file that still has it is told so and the key is ignored). Zoom, Teams and FaceTime's own apps
  still count as meetings. His other answer, "yes: my exceptions list overrides Chrome's hold on speech",
  is the first rule below and stays. Re-judged on 2 Dec's log: all 59 lines set aside that day would
  have played.
- **Chrome: the exceptions list wins, and its microphone is a meeting only on a meeting site
  (2026-12-07).** Answers to the two Chrome questions of 2 Dec, the relay's defaults on his words "desk
  contrivances are petty blockers for you to clear". First, an app on the sound-yield exceptions list no
  longer holds speech even when it is an always-hold app: Chrome, listed in his exceptions since 18 Oct,
  stops holding. This reverses the hold added on 21 Oct ("dont play auto speech when im using it"); take
  Chrome off the exceptions (`auto-speech yield remove Chrome`) to bring it back. Second, Chrome using the
  microphone counts as a meeting only while one of its open tabs is on a meeting site (new
  `meeting_sites` key: Meet, Teams, Zoom, Webex and the like). The tabs are read from Chrome's own
  session files (no permission prompt), only while Chrome has the microphone; if they cannot be read,
  Chrome's microphone counts as a meeting, as before. On 2 Dec these two rules set aside 59 lines.

### Added
- **A spoken style per user: `style_skill` / `style_file` (2026-12-07).** His words: "carrying the
  skill into autospeech has to be parameterized so other users can use a named skill". In
  `[autoplay]` of autoplay.toml, `style_skill` names a skill (resolved from the user's skill folders
  and installed plugins); the end-of-turn rewrite applies its instructions and runs its checker if it
  ships one (one retry with the checker's words). `style_file` adds plain-text style;
  `style_check_args` and `style_model` tune it. The Stop hook hands the turn to a detached
  `hook stop-styled` worker. Nothing set: unchanged. `autoplay mode` now keeps the file's other keys.

### Added
- **auto-speech is its own Claude Code plugin, end-of-turn hook included (2026-12-07).**
  His words: "i want to keep that as a claude plugin mcp server thing only for now, and not
  integrate it any further into the desk". The repository root is now a plugin marketplace
  (`.claude-plugin/marketplace.json`); the plugin gains `hooks/hooks.json` (Stop runs
  `auto-speech hook stop`, SessionStart runs `auto-speech hook bootstrap`), and its
  `.mcp.json` calls `~/.local/bin/auto-speech` so it works from Claude's plugin cache.
  Plugin version 0.2.0.

### Fixed
- **Lines queue and play whole again (2026-12-01).** His 11:52: "your audio
  things via autospeech aren't queuing, they're interrupting ... also the
  audio is ending early". Root causes and proof in
  `docs/2026-12-01-queuing-and-early-end-rca.md`:
  - The silent 500 ms tail is back by default (`AUTO_SPEECH_TAIL_MS`): with
    no tail, mpv closed the output before the last syllable had crossed the
    Bluetooth hop, and the next line's mpv opened 30-160 ms later, so each
    line lost its end and the next seemed to cut in. The lead-in and the
    wake tone stay off; the tail is silence.
  - A reply said in several clips is never split: its next clip plays
    before any other line but a barge-in, whatever the other line's band.
  - A new prompt in a narrated session drops only that session's own tool
    narration; it no longer stops other sessions' lines or SIGTERMs the
    player named in `auto-speech-mpv.pid`.
  - The launchd narrator no longer exits every 10 idle minutes (launchd
    restarted it at once, 60+ times a day).
  - A client waits up to 8 s (`AUTO_SPEECH_CONNECT_WAIT_S`) for a narrator
    that is starting, instead of 60 ms; a line with an id never falls back
    to the bare-text path that drops its id, band and session.
    `AUTO_SPEECH_AUTOSTART=never` keeps a client from starting a narrator.
  - A player killed by another process is a cut line on the missed list,
    not a line recorded as heard.
  - `uv run pytest` is green (it ran 15 failures on main): one environment
    per test file, as `tests/run_all.sh` gives, and stale expectations
    brought up to date.

### Removed
- **Edge padding is off by default.** His words, 2026-12-01 09:58: "remove
  whatever compensation hacks u put in b/c of the headphones lag". The
  defaults for `AUTO_SPEECH_WAKE_MS` (1200), `AUTO_SPEECH_LEAD_IN_MS` (300)
  and `AUTO_SPEECH_TAIL_MS` (500) are now 0. With no setting, mpv gets no
  audio filter and plays the clip as it is: no 25 Hz wake tone before a
  first line, no silent lead-in, no silent tail. Setting one of the three
  still turns that part on, as before. (The tail came back the same day:
  see Fixed.)

### Added
- **The speech control's 10-30 round, caller side of UI Utility contract
  1.6 (ADR-028).** His 09:39 to 09:55 asks. A replayed line selects its own
  row instead of adding one (no now-row; `current` is the history line's
  id), and the list holds one row per spoken line. Every row names its
  sender. The row playing carries its `words` (the history's word timings,
  or the estimate for a fresh line), and `state` carries `position` in
  seconds (from the player, else the control's clock at the rate) on start,
  pause, resume, seek and rate change. Transport `start` restarts the line,
  `end` skips to the next, and `skip-back`/`skip-forward` with `seconds`
  (1, 5, 10) seek within the line. His 09:55: "I also want to see somehow
  what is queued to be played, and I want to be able to manipulate the
  queue, clear it, modify it." The control gets `queue` (what waits, in
  play order, sent at most every 0.25 s) and its `clear`, `remove` and
  `move` events act on the narrator's queue in place (`queue: cleared <n>`,
  `queue: removed …`, `queue: moved …` in the log); cleared and removed
  lines are not put on the missed list. `auto-speech queue [--json]` lists
  what waits.
- **Play every line from a chosen time, in order (ADR-027).** His
  2026-10-30 08:47: "I want to play from a particular past time all the
  messages up to the latest." The speech control's list items carry `time`
  (RFC 3339 with the local offset) for the UI Utility's Date and Time
  columns (contract 1.5), and its `play-from` event plays every line it
  names, oldest first, each once and to its end: heard lines from their WAV
  (not exported again), missed lines through the missed list. The line
  playing now plays on; the narrator's log says `control: play-from <from>
  (<n> lines)`.
- **One line id, one play (ADR-025).** A speak request takes `line_id`
  (MCP speak, `auto-speech speak --line-id`, `DaemonClient.speak`,
  `narrate_event`). A line already queued, playing, or done in the last ten
  minutes is acknowledged with its state and not queued again. The status
  reply answers for an id (`{"action": "status", "line_id": ID}` → `"line":
  {"id", "state", …}` with timestamps, kept an hour), and so does `auto-speech
  narrate status --line-id ID`. A line that is synthesizing reads `queued`
  with `synth_started`.
- **`auto-speech missed add --text … --source NAME [--at HH:MM] [--id ID]`**
  (ADR-024): a caller puts a held or cut line on the missed list through the
  daemon; the speech control lists it unplayed under its source.
- **auto-speech's settings in the UI Utility's settings window (ADR-023).**
  His 2026-10-21 22:26: "I can do settings on them both. And I want them to
  icon bar up the top." With `[history] player` on, the daemon opens a
  settings piece (contract 1.3) beside the control: mute, autoplay reads,
  summary size, hold speech while another app plays sound, rate, name the
  speaker; show the transcript at open, lines kept, the speech control on,
  clear the missed list. Each change lands in its own file or marker and is
  confirmed; a failure sends the old value back and logs why. The rate is
  kept in `history.toml` and applied at start, so a restart keeps it; the
  control lists `keep` heard lines. Off closes both pieces.
- **The speech control: a Mac-native floating control with the transcript
  below it (ADR-022).** His 2026-10-21 20:07: "i want the same thing that
  shows up like in the screenshot" / "and i wanted a transcript". With
  `[history] player` on, the daemon opens the UI Utility's control piece
  (contract 1.2) at start and keeps it current: the speaker as its title,
  the line playing on top, the history newest first, and every missed
  line as an unplayed item. Its play, hold, stop, skip, rate, play-item
  and play-all act on the daemon: pause and resume through mpv, a heard
  line replayed from its WAV, a missed line played through the missed
  list. Never opened during a hold. The per-line player panel (ADR-021)
  no longer opens by default (#m1021-2027-04bb).
- **The UI Utility's player shows each line after it is heard (ADR-021).**
  His 2026-10-20 13:38: "Each time the Desk speaks, a small player pops up
  and plays the line's WAV". With `[history] player = true`
  (`auto-speech history player-on`) the daemon hands each exported line to
  the UI Utility by its contract v1 rev 1.1: `hello`, then `open` on one
  panel (`auto-speech`) with the history WAV, its word timings and
  `<sender> · HH:MM:SS`, ready to play and never playing on its own. The
  utility is launched in the background when its socket is missing. Never
  during a hold (checked again just before showing), nothing while the
  utility is not installed, and never on the speech path: a worker thread
  does the I/O and the newest line wins. `history status` shows the last
  outcome (`auto-speech-player.json` in the state dir). Built through one
  Spec Kit trial (`specs/001-player-launch/`). `ui_utility_client.py`;
  tests against a stand-in server; `tests/run_all.sh` sets
  `UI_UTILITY_SOCK`, `UI_UTILITY_SILENT=1` and
  `AUTO_SPEECH_PLAYER_LAUNCH=never`, so no test starts the real app.
- **Speech holds up under load (ADR-019).** His 2026-10-20 14:02, after a
  load of 272 on 16 cores timed five lines out and cut one off: the daemon
  clears any background clamp, puts its speech threads at user-interactive
  QoS and runs `say` and mpv under `taskpolicy -t 0 -l 0`; a niced start
  goes through `launchctl submit` so the daemon runs at nice 0. A play ends
  only on a stall (`play_stall_seconds`, mpv's position read over IPC),
  never on the wall clock while the clip advances; budgets stretch with the
  load per core (`load_timeout_scale_cap`); a timed-out line is queued
  again whole, its WAV kept for a cut-off play, after a wait for the load
  to fall (`timeout_retries`, `retry_load_per_core`, `retry_wait_seconds`),
  and only past its retries is it set aside. `tests/test_speech_under_load.py`
  (19 cases, one a short niced load test with the real `say` and mpv, silent).
- **Every line played is kept as a WAV and a sidecar, up to 20 GB
  (ADR-020).** His 2026-10-20 13:38 (the Master Desk #m1020-1339-68ee): "A
  history button shows everything said before. Only the last N WAVs are
  kept (N configurable), so the disk never fills." When the sink has played
  a line the daemon copies its WAV into `~/.local/state/auto-speech/history/`
  (`AUTO_SPEECH_HISTORY_DIR`) with a JSON sidecar: the text, when it was
  spoken, the sender (session and desk name), priority, duration and word
  timings, and, for a line from desk-say, its file name (`origin_file`, at
  Spoken Transcript's asking: `speak(..., origin_file=...)`). `say` gives no word timings, so they are estimated from word
  length and punctuation pauses and marked `source: "estimate"`. A line set
  aside by the meeting hold or the sound yield exports nothing until it
  plays. His 14:50: "save WAV files up to … the size of a small,
  medium-sized video game": the store is bounded by size, `max_gb`, the
  same name in `[history] max_gb` (`~/.config/auto-speech/history.toml`),
  `auto-speech history max-gb 20` and MCP `history(action="max-gb", gb=20)`,
  20 GB by default (about 21,000 lines at the measured mean clip); the
  oldest go first after every export. `keep` (200) is only how many of the
  newest lines the player's view shows; it deletes nothing. It is the one
  WAV store: Spoken Transcript reads it and never writes it.
  `auto-speech history [list|status|on|off|max-gb|keep|player-on|player-off]`
  and the MCP tool `history` list the lines newest first with their WAV
  paths (`--json` / `as_json` for the sidecars). A player launcher behind
  `[history] player` (default off) never opens during a hold and does
  nothing while the UI Utility is not installed; driving it by the
  utility's contract is the next step. `tests/run_all.sh` isolates the
  history dir and config. Tests: the store, the estimate, pruning, the
  shared verb, the launcher, the daemon's export only when heard, all
  silent.
- **No speech during a meeting (ADR-018).** His 2026-10-20 12:24: "if I'm
  in a meeting, I don't want you to talk." The sound-yield gate has a second
  blocker kind, *meeting*: a process on the `meeting_apps` list (Teams, Zoom,
  FaceTime, the browsers for Meet, Slack, Webex, Discord) whose Core Audio
  process object reports input running, read in the same property walk as
  the output flag (no audio captured, no permission, no prompt), or his own
  time-boxed `auto-speech yield meeting on` (60 min; `for 45m`, 8 h at most;
  `off`; `status`), also the MCP tool `sound_yield(action="meeting")` and
  `/auto-speech-meeting`. A meeting never waits: each line goes to the
  missed list at once with reason `meeting`, without synthesis, and when the
  meeting ends the daemon speaks one line, "You missed N lines during the
  meeting." A process holding the microphone that is not a meeting app (his
  CrownTalk, the speech daemon) never holds. `[sound_yield]` keys
  `meeting_hold`, `meeting_apps`, `meeting_summary`; flag file
  `~/.local/state/auto-speech/meeting.json` (`AUTO_SPEECH_MEETING_FILE`);
  `yield status` / `yield check` say the meeting state; the missed list
  counts `meeting` lines. Tests: the gate against a fake probe, table and
  clock, the daemon's set-aside and summary, the CLI and MCP verbs, all
  silent.

### Changed
- **Chrome's speech holds auto-speech, like Spotify (ADR-017 amendment).**
  His 2026-10-21 18:54: "dont play auto speech when im using it" (Chrome's
  read-aloud). Chrome and its helpers are now always-hold apps: while they
  play, speech holds; a line held past the longest wait goes to the missed
  list for the Spoken Transcript app's `missed --play`. The exception and
  players lists no longer apply to Chrome; his config is unchanged.
  `yield status` lists the always-hold apps and `yield check` says why
  Chrome holds (#m1021-1854-f2a9).
- **No private paths in the published tree.** The agents' teamwork logs
  (`.agents/teamwork/`, all of it, the 139 files once published included)
  and their working files `PROJECT.md` and `TEST_READY.md` are no longer
  tracked and are ignored; earlier history keeps them. The speaker names' default Agents
  folder is now `~/Desk/Agents`; point `agents_dir` in `speaker.toml`,
  `AUTO_SPEECH_AGENTS_DIR` or `DESK_DIR` at the desk's folder.
- **The test suite never plays sound.** His 2026-10-20 10:40: "turn off the
  speech tests". `NativeAudioSink` takes an mpv audio output (`--ao`) from
  `AUTO_SPEECH_MPV_AO` or its new `audio_output` argument; `tests/run_all.sh`
  exports `AUTO_SPEECH_MPV_AO=null`, and every test that can reach mpv calls
  `tests/quiet_audio.ensure_quiet()` at import (a `tests/conftest.py` does the
  same for a bare `pytest`), so no test run opens the speakers. Real audio in
  a test needs the explicit opt-in `AUTO_SPEECH_TEST_REAL_AUDIO=1`; the
  consumer test's `--listen` is ignored without it. `tests/test_quiet_tests.py`
  covers the option, the helper, the runner's export and the wiring.
- **The MCP server tests read a private HOME.** `tests/test_mcp_server.py`
  builds servers without `home=`, which read this machine's global mute flag
  (`~/.claude/auto-speech.disabled`), enrollment and scope; the suite failed
  at 10:47 on 2026-10-20 while his global mute was on. The test file now sets
  HOME to a temporary directory at import.

### Fixed
- **A line is no longer clipped at its start or end by the output device.**
  His 2026-11-20 11:56: "autospeech stuff gets cutoff at the end and maybe
  the start, look into that". What a listener met: the first sound of a
  line's first word and the last syllable of its last word could be missing
  on his headphones. Measured that day: the last 300 clips in his speech
  history are whole, but speech starts at 0 ms (median) and ends about
  55 ms before the file does; every line opens the output afresh, and mpv
  closes it within tens of milliseconds of the last sample reaching the
  device the Mac sees (a Sennheiser BTD 700 USB Bluetooth adapter: 7 ms of
  latency reported, the radio hop behind it unseen). Nothing in the tool
  stopped a line early (58 plays logged, no interrupt, preemption or
  stall). mpv now plays 300 ms of silence before each clip and 500 ms after
  it (`edge_padding.py`: one `adelay`/`apad` filter on mpv's command line;
  `AUTO_SPEECH_LEAD_IN_MS`, `AUTO_SPEECH_TAIL_MS`, 0 turns one off). The
  clip on disk, the history and the word timings are untouched; the
  position the speech control reads is still the clip's own. Each line
  takes 0.8 s longer. Not measurable from the Mac: what the adapter and
  headphones do with the audio; only his ear confirms the fix.
- **The first word of a line after quiet is no longer lost: the lead-in is
  a low tone, not silence.** The 300 ms of digital silence above was not
  enough. His 2026-11-20 15:24, of a line that began "Two things." after
  3 min 20 s of quiet: "i didnt hear the word two in two things during the
  beginning of your speech". Either the adapter does not wake on silence or
  it needs longer; the Mac cannot tell which, so both are covered. A line
  that starts more than 2 s after the last one ended (or is the narrator's
  first) now gets 1.2 s of a 25 Hz tone at -30 dBFS before it, mixed in by
  mpv over the delay; the clip's samples still pass through unchanged
  (checked sample for sample). A line that follows another within 2 s
  keeps the 300 ms silent lead-in. `AUTO_SPEECH_WAKE_MS` sets the length;
  0 goes back to the silent lead-in. A line after quiet takes 1.7 s longer
  than its clip. The tone is meant to be inaudible; on headphones with deep
  bass it may be a faint hum. Only his ear confirms the first word arrives.
- **The speech control opens only when a line plays, and a control he
  closed stays closed across restarts (ADR-022 amendment,
  #m1031-1313-9a54).** His 2026-10-31 12:53: "why is my speech app opening
  on its own over and over". The narrator idles out after 600 s and launchd
  starts it again, and each start opened the UI Utility's speech control;
  any line that played also cleared his "closed it" mark, which was kept
  only in memory and lost on every restart. Now the daemon's start applies
  the kept rate and opens nothing; the first line that plays opens the
  control. His close is kept in `auto-speech-control-closed.json` in the
  state dir, and while it stands no line opens the control. Only his own
  reopening clears it: `auto-speech history player-on` (or the MCP tool's
  `player-on`), after which the next line opens it, or the settings piece's
  Speech control switch turned on. Tests: `tests/test_speech_control.py`
  (`TestOpensOnlyWhenALinePlays`), `tests/test_speech_history.py`.
- **`auto-speech replay` plays from the speech history, not the old cache
  (T38).** At 14:28 on 2026-10-30, `auto-speech replay --ordinal 1` played a
  clip made on 2026-10-19 instead of the line spoken a minute earlier: it
  took the newest entry of the old content-addressed cache
  (`config/cache/<hash>/full.wav`), not the speech history the speech player
  lists. It now plays the Nth most recent history line (1 = newest). With the
  narrator running it goes through the narrator's new `play_history` socket
  action, the speech control's own play-item path, so it queues behind and
  obeys the narrator like a play at the player; with no narrator it plays
  here. A history that is off, empty or shorter than asked exits 2 with a
  plain message and never falls back to the cache. A narrator older than
  `play_history` is asked its status first and never sent the action (it
  would speak the request aloud); replay says to run `auto-speech narrate
  restart`. Test: `tests/test_replay_from_history.py`.
- **The MCP tool's replay plays from the speech history too; the old
  `replay.py` is retired (T40).** `playback_control` with action `replay`
  still took the newest entry of the old cache and sent it through
  `play_cache`, so it played the same stale clip T38 fixed in the CLI. It
  now picks the Nth most recent history line and asks the narrator's
  `play_history` for it through the same code the CLI uses (the new
  `history_replay.py`): an off, empty or short history, a narrator older
  than `play_history`, or a narrator that does not queue it is a tool error
  with a plain message, never a fall back to the cache. The tool goes through
  the narrator only (starting it if it is not running, as its speak does)
  and never plays in the MCP server itself. The old `replay.py` and
  `plugin/scripts/shell/run_replay.sh`, the cache replay behind the first
  `/replay`, are removed: nothing called them since the command moved to
  `bin/auto-speech replay`. Test: `tests/test_mcp_replay_from_history.py`.
- **`auto-speech stop` stops an idle narrator too (#m1030-1421-30ba).** With
  nothing playing, it printed "no active playback session", exited 2 and
  never sent the narrator its interrupt, so the next line played. It now
  sends the interrupt first, named `auto-speech stop` in the narrator's log,
  and exits 0 with `stopped`; the stop holds until a play or resume
  (ADR-024). It still exits 2 when neither the narrator nor a player is
  running. Test: `tests/test_stop_when_idle.py`.
- **One spoken line, one row, whatever path it takes (ADR-028 amended,
  #m1030-1241-6e0a).** At 12:39 a 10:55 line his stop had set aside was
  played from the missed list: once heard, its history record was a new row
  on top at 12:40:23 and its 10:55 row was gone, so it looked like a new
  line. And the 0.7.1 dedupe by line id never held: the history did not write
  the line's id into its sidecar. Now the sidecar keeps `line_id` and, for a
  line heard later than it came, `said_at_epoch`; the row of a line played
  from the missed list stays at the time it came and is the row selected; two
  records with the same `line_id` or `origin_file` are one row; a missed copy
  of a heard line is not a second row.
- **A resume lifts his stop, and only that (ADR-024 amended,
  #m1030-1241-6e0a).** His stop was at 11:00; at 12:37 he turned speech back
  on and a 10:55 line the stop had set aside played by itself ("1 line(s)
  that arrived while stopped queued again"). Now `auto-speech resume`,
  playback_control resume, the socket's `resume` (so desk-speaker's
  `desk-speak on`) and the control's play glyph lift the stop and queue
  nothing: only lines that come after the resume play. What the stop cut or
  set aside stays on the missed list for his Play all or Play from; a
  caller's resend of such a line is kept there, not queued. The socket's
  `resume` takes `play_set_aside` (default false; true queues the stop's lines
  again) and logs its `source`, as desk-speaker sends them. The reply carries
  `set_aside: N`, and the CLI and MCP say the lines stay on the missed list.
- **No test writes to his live speech store (#m1030-1241-6e0a).** On
  2026-10-30 at 11:02 and 11:03 tests/e2e/test_tier5_adversarial_lifecycle.py,
  run by hand with a private `AUTO_SPEECH_TMP_ROOT` but no
  `AUTO_SPEECH_HISTORY_DIR`, built a NarratorService with no history passed
  in; `SpeechHistory()` took its default, `~/.local/state/auto-speech/history`,
  and 258 fixture lines ("req_0222".."req_0349", "success_item_3") became rows
  in his speech player. They were moved aside to
  `/tmp/speech-history-test-junk-2026-10-30/`. Now one bootstrap,
  `tests/isolation.py`, gives every state path (the runtime folder, socket,
  missed list, meeting file, history and its settings, line ledger, the UI
  Utility's socket) a private place unless the caller named one, and points
  HOME at a private home, so a path no variable names lands there too. Every
  test file imports it before any auto-speech module, `tests/e2e` registers it
  as a package, and `tests/run_all.sh` takes its exports from it.
  `tests/test_tests_never_touch_live_state.py` checks the imports, the
  runner, that every state variable the product reads is covered, and runs
  the 11:03 test in a subprocess, as it was run then and with no variables:
  his live folder is unchanged and the line lands in the private history.
  Nothing in the product refuses a write.
- **One narrator, one socket: a start that loses the race never removes the
  live socket (ADR-029, #m1030-1044-b20b).** On 2026-10-30 at 10:53 a restart
  started two narrators in the same second. The one that failed to bind
  ("Address already in use") removed the socket file on its way out: the
  live narrator's. The survivor ran with no way in ("daemon alive: False", no
  desk line could arrive) until a restart by hand. Now the narrator holds a
  start lock for its life, so a second start exits at once without touching
  the pid file or the socket. A narrator removes only the socket file it
  bound itself (by inode). A start never takes a socket that a live server
  answers on as "stale". The start script serializes its check-and-spawn.
  A stale pid file is still reclaimed on the next start.
- **A line on the missed list keeps its sender (#m1030-1058-d1ad).** On
  2026-10-30 at 10:57 the queue listed desk lines with no sender beside
  others from the same desk named "Master Desk". desk-speaker had handed
  them over with `missed add --source "desk-say <file>"` and no session, so
  when his Play replayed them the queued line had no session: the queue, the
  history and the spoken "Master Desk here" prefix could not name the desk,
  and the control's missed row showed the caller's label. A missed entry now
  records `sender`, its desk's name taken from the line's own session when
  it is set aside or added (as the history names a sender); `missed add`
  takes `--session-id` (and a `sender` over the socket); a replay carries the
  sender and session with it, so the queue view, the playing row and the
  history name the desk even after its session's note is gone. The control's
  missed row shows the recorded sender, else the session's desk, else the
  caller's label. A session the desk notes no longer name (its desk
  restarted on a new session, as the Master Desk's 10-29 session had, so
  an entry set aside under it showed no sender) is named by what the
  history recorded for it (the newest 2000 sidecars, read at most every
  5 minutes on a miss). A line with no session and no named sender stays
  unnamed: never guessed. A speaker that answers with anything but a name
  is not written as a sender.
- **`auto-speech queue` is answered, never spoken (#m1030-1008-fac1).** On
  2026-10-30 at 10:18 the new `queue` request reached the socket, which did not
  list `queue` among its controls, so `{"action": "queue"}` fell through to the
  legacy text wire and was spoken aloud (as `{"command":"status"}` was on
  10-18). `queue` is now a control, and a test reads `dispatch_json` and fails
  for any action the daemon handles that the socket would speak instead.
- **The speech control's stop is a playback act, and it stops a play-from
  run (ADR-024, #m1030-0948).** His 2026-10-30 09:48: "the stop button in
  the speech app kills the server. its just supposed to be a playback
  controller, not the server controller". With a play-from run waiting, his
  stop never reached the narrator, and a stop that did would not have
  cleared the waiting replays. Now the control's transport presses (play,
  hold, stop, skip) are handled at once on the event thread, never behind a
  play-from or a sync; a stop drops the plays not yet handled, cancels a run
  being queued, ends the line playing, and takes every waiting replay out
  (`stopped: cleared <n> queued replays`). Live lines waiting go on the
  missed list as before. The narrator process is never touched.
  The 09:47 press itself was most likely lost before it left the UI
  Utility's window (T32, #m1030-1008-fac1): the process record shows the
  replays playing on uncut, and the narrator logged no stop and no failed
  request. Since 0.6.0 the control is a normal window in a menu-bar app,
  and on macOS a first click on an inactive app's window activates it
  without reaching a SwiftUI button. The fix is the UI Utility's; here,
  `tests/test_stop_over_the_wire.py` proves the narrator's half end to end
  over a real socket (it fails on a2308e3, before #16), and
  `tests/test_live_lines_survive.py` that live lines waiting behind replays
  play on the play after his stop (T27).
- **A second "Play from" replaces the first run's waiting replays instead
  of stacking the day again (ADR-027, #m1030-0939-c4f9).** His 2026-10-30
  09:37 and 09:41 presses left 139 lines queued: the second press's 82
  replays went behind the 57 still waiting. A play-from or play-all from the
  speech control is now a run: a new run takes the replays still waiting
  from an earlier run out of the queue, and the narrator's log says
  `control: replaced <n> queued replays`. The line playing now plays to its
  end; a fresh line, a single play-item and a missed line are never taken
  out. A play-item still queues behind whatever is waiting.
- **A replay stopped part way no longer lands on the missed list
  (ADR-027).** His stop during a play-all or play-from set each queued
  replay aside as a new missed line, although it was heard and in the
  history; a replay is now dropped with a log line instead.
- **One line, one play across his stop (ADR-026).** His 2026-10-27 16:27:
  "Why am I hearing duplication when you say things?" A missed-list entry now
  keeps its line's id (one entry per id) and its replay carries the id, the
  sender and the file. The narrator refuses an id it has played for as long as
  it keeps it (a day; at most 2,000 ids, beside the missed list so it outlives
  a reboot), and a line heard by any path leaves the missed list.
  `missed add --line-id/--origin-file` does not add a line already heard. A
  narrator starting up stops an mpv left orphaned by a narrator killed
  outright (only auto-speech's own player, only with parent pid 1).
- **One hung `say` can never hold the narrator (#m1023-1717-fd7b).** On
  2026-10-22 22:49 a `say` hung for 18 h on one line. Each `say` now runs in
  its own process group under a timeout scaled to the line (10 s plus 0.15 s
  a character, at most 120 s). Past it the whole group is killed and the line
  tried once more; a second timeout sets the line aside as timed out and the
  queue moves on. A line the executor times out is queued again at most once
  (`timeout_retries` default 3 → 1). A daemon whose worker is still stuck at
  its exit no longer lingers: it waits five seconds and leaves.
- **The doctor reads the launchd job (#m1023-1717-fd7b).** It reported the
  narrator "not running" while the launchd job's pid was 19 hours old: the
  pid file had been removed by another daemon's shutdown, which unlinked it
  without checking whose it was. The doctor now reports running whenever
  `dev.auto-speech.narrator` has a live pid, and a daemon removes the pid file
  only when it names itself.
- **The doctor shows a held stop with its waiting lines**: "stopped since
  HH:MM, N lines waiting". The stop's log line and `auto-speech-stopped.json`
  now name what sent it (a socket interrupt or the speech control's stop).
- **A line played four times under heavy load (ADR-025).** On 2026-10-22 a
  pegged Mac took 2.5 minutes to synthesize one line. desk-speaker and the
  daemon client's own retry sent it again, and every copy played. Copies of
  one id are now acknowledged, not queued. The client's retries carry one id.
- **A stop stops; a restart drains first; only live sessions are heard
  (ADR-024).** His 2026-10-21 23:38: "you just interrupted yourself during the
  10 m thing. bug. fix." / "i think im hearing things from other
  conversations". A stop now holds every later line, from any caller, on the
  missed list until a play or resume (`stopped` in the status reply and
  `narrate status`; kept across a restart). On SIGTERM the line in flight
  finishes and the queue goes on the missed list. `auto-speech narrate
  restart` waits for the drain (and desk-speaker's pending) before
  `launchctl kickstart`, and refuses on timeout. Enrolment markers whose
  session is not alive (no transcript written in 24 h, marker older than
  that) are ignored and listed by `doctor`.
- **The speech control lists every missed and held line.** The newest-50 cap
  was cut after the missed lines were merged in, so when the 50 newest heard
  lines were all newer than the missed ones (live on 2026-10-21: 50 lines
  from 19:13, 20 missed from 17:11), the control showed none unplayed. Only
  the history is capped now; every missed or held line is listed, by time.
- **The missed summary is spoken once per meeting, with its own count.**
  "You missed 4 lines during the meeting" was said again at every daemon
  start (ten times on 2026-10-21 after an 11:00 meeting): the cutoff for
  what a summary had counted lived in memory. Each meeting line now carries
  `announced` in `missed.json`, set in the same locked write that takes it
  for a summary, so a line is counted once, ever, and the next meeting is
  counted alone. Missed lines older than a day leave the list by
  themselves (held lines never do); the daemon logs how many at start
  (#m1021-1615-4497).
- **A desk-say line's sidecar names its file and its session.** None of the
  113 live sidecars carried `origin_file` or `sender.session_id`, which
  Spoken Transcript threads on (its ADR-003, ADR-006): desk-speaker
  (the desk repo) called `speak(text, priority)` alone. desk-speaker now records
  the writing session when desk-say runs, and sends both fields (the desk repo
  c89779488). auto-speech already carried them from the socket to the
  sidecar; `test_a_desk_say_request_reaches_the_sidecar_with_its_file_and_session`
  now holds that whole path. With a session, `sender.name` is filled too.
- **The history's text is the line as heard, without `say` markup.** The
  desk's lines carry `say` commands (`[[rate 180]] … [[slnc 600]] …`), which
  went into the sidecar's `text` and were counted as words in the timing
  estimate. The sidecar now keeps the text with every `[[…]]` command removed
  (`strip_say_markup`; text without one is kept exactly), and the estimate
  drops them as words and places each `[[slnc N]]` as N ms of silence where
  it stands (ignored if the silences would fill the clip).
- **A slow mpv no longer ends a line.** 2026-10-21 06:14:50Z, under load:
  `speak error: TimeoutError('timed out')`. The stall watch's progress read
  (ADR-019) got no reply from mpv in 5 s, and `MpvIpc.send` let the bare
  socket timeout out, past the probe's `MpvIpcError` catch, so the line
  failed. Now every failure in `MpvIpc.send` (a timeout, a socket error,
  bytes that are not UTF-8) is an `MpvIpcError`; a missed read counts as no
  progress for the stall window and never ends the line on its own; each
  progress read waits at most 1 s (`timeout=` on `send`), so a slow reply
  no longer holds the wait loop for up to 10 s. A failed connect closes its
  socket. `tests/test_mpv_ipc.py`.

- **Each line no longer lists the whole system temp dir.** The narrator
  synthesized into the system temp dir and, after every line, globbed it
  for fragments: 56,785 entries on 2026-10-20, seconds per line under load
  (and the cause of `test_playback_cannot_hang`'s timing failures under
  load). Lines are now synthesized in `auto-speech-synth/` under the state
  dir, which holds only the line in hand.

- **A test daemon took the live narrator's launchd label, and the narrator
  could not find mpv** (the Master Desk #m1020-2230-a808, his 22:28: "i
  haven't heard anything yet"). From 2026-10-21 03:02Z every line ended in
  `MpvNotInstalledError`: a niced suite run (desk-heavy) started its daemon
  through the ADR-019 launchd path under `dev.auto-speech.narrator`, which
  removed his narrator, and launchd gave the test daemon a bare PATH and none
  of the test's `AUTO_SPEECH_*` settings, so it took the live socket. Now:
  mpv is found on PATH, then at `/opt/homebrew/bin/mpv` or
  `/usr/local/bin/mpv`; a daemon on a private state dir never goes through
  launchd unless it names a label of its own, and `tests/run_all.sh` sets
  `AUTO_SPEECH_START_VIA_LAUNCHD=never`; a launchd job gets PATH with
  Homebrew's bin and every `AUTO_SPEECH_*` setting through `/usr/bin/env`.
  The nice value is read with `getpriority`: at nice 20 macOS's `nice(0)`
  fails, which the start script read as 0 (not niced) and the daemon as
  nothing to restore. Tests: `test_narrator_start_label.py`, the mpv
  fallback in `test_native_audio_sink.py`.
- **Playback cannot hang on one line.** On 2026-10-19 the narrator sat in
  one synthesis from 09:37 to 14:49 (the log's last line was that line's
  `speak:`), the queue stood at 47/32 dropping the oldest, and the doctor
  still said HEALTHY. Now every synthesis runs under a budget sized to the
  line (`synthesis_timeout_factor`, default 3× its spoken length, floor
  30 s) and every play under the clip's length plus
  `play_timeout_margin_seconds` (default 15): a line past its budget is
  set aside on the missed list as "timed out" and the next plays. A stuck
  synthesis worker is abandoned and a fresh one serves the next call
  (`TTSExecutor.submit(timeout=)`, `SynthesisTimeout`). The worker stamps
  each step (`taken`, `synthesizing`, `playing`, `done`, `idle`, with the
  step's budget) to `/tmp/auto-speech-narration-progress`, and the doctor's
  new `progress` check WARNs "stalled" when the queue is non-empty and no
  step has moved past its budget plus 120 s: a reading, not a gate. Tests:
  `tests/test_playback_cannot_hang.py` (8), five new in `test_doctor.py`.
- **auto-speech's mpv no longer claims the media keys.** mpv defaults to
  `--input-media-keys=yes`, so while a line played it could take the macOS
  play/pause key, and an AirPods Digital Crown press meant for Crown Talk's
  push-to-talk paused the speech instead. The sink now starts mpv with
  `--input-media-keys=no` (`native_audio_sink.py`; test
  `test_mpv_never_takes_the_media_keys`).
- **The doctor no longer warns on `[autoplay] bypass_llm`.** The key is
  read by `autoplay_config` (as is its older name `bypass_rewrite`), but
  the config validator did not list it, so a valid `autoplay.toml` showed
  "unknown key bypass_llm (ignored)". Both names are now known booleans
  (`config_validation.py`).

## [0.6.0] - 2026-10-18

Sound holds speech only when a player app makes it. Baseline tag `v0.5.0`;
commits `3632f1a` (tests first), `44161b4` (gate, CLI, MCP, config),
403bd3b (tests, version, docs) plus merge 1d48c78, landed on `main`
by a `--no-ff` merge of `feat/players-list`; `tests/run_all.sh`: 55
test files ran, 0 failed, under the isolated runner. Release notes:
[docs/releases/v0.6.0.md](docs/releases/v0.6.0.md).

### Changed
- **An unknown app's open stream never holds speech** (ADR-017). Core
  Audio's running-output flag is true for a stream that carries silence as
  much as for music, and on 2026-10-18 an editor's helper with a silent
  open stream held every line for an afternoon (fourteen lines to the
  missed list, none heard). Now a running app holds speech only when it is
  on the **players list**: Music, TV, Podcasts, QuickTime Player, Safari
  and its WebKit GPU process, FaceTime, Spotify, VLC, IINA, mpv, afplay,
  ffplay, Chrome, Arc, Edge, Firefox and its media process, Brave, Zoom,
  Teams, the ChatGPT app, the Claude app, plus whatever is added. A bundle
  id covers its helpers (`com.google.Chrome` covers
  `com.google.Chrome.helper`); the exception list still subtracts; the
  device fallback still holds for anything and says the lists cannot
  apply there. The output level was not used: reading it needs a Core
  Audio process tap, which captures audio and asks for the System Audio
  Recording permission, both outside the standing limits.

### Added
- `auto-speech yield hold-for players|any`, `player-add <apps…>`,
  `player-remove <apps…>` (`Chrome` removes `com.google.Chrome`),
  `player-reset`; MCP `sound_yield` with the same actions; `[sound_yield]
  hold_for` (`players`, the default, or `any`, the 0.3.0–0.5.0 rule) and
  `players` (the full list; absent means the built-in defaults). `yield
  status` shows the rule and the list; `yield check` names every running
  app with the reason it does or does not hold ("not on the players
  list"). Config validation knows both keys (`config_validation.py`).

## [0.5.0] - 2026-10-18

The desk is named only when the speaker changes. Baseline tag `v0.4.0`;
commits `e0973ff` (tests first), `b4658a0` (speaker module and daemon),
`23218d8` (CLI, MCP, config), `787ace9` (runner), `5cb95ad` (release notes) plus merge `6be53c2`, landed on
`main` by a `--no-ff` merge of `feat/speaker-change`; `tests/run_all.sh`:
55 test files ran, 0 failed, under the isolated runner with the caller's
Claude Code session cleared. Release notes:
[docs/releases/v0.5.0.md](docs/releases/v0.5.0.md).

### Added
- **Name the desk only when the speaker changes** (ADR-016). A line opens
  with "<desk> here," only when the session speaking differs from the last
  one heard, or when the last line was heard more than the quiet gap ago
  (15 minutes by default). Names come from the desk agents' notes
  (`session:` → `name:`, else the note's file name); a personal note is
  never read into the map; `[speaker.names]` names a session by hand and
  wins; a session no note names is announced as "Another desk". A line
  that already opens with its own name is not doubled. Only a line that
  was heard moves the speaker: a line held and set aside (ADR-015) does
  not. Cached audio (a cache hit, a `play_cache` replay) gets the name as
  a short "<name> here." clip, synthesized once per name under the state
  dir, played just before it. `auto-speech speaker status | on | off |
  gap <seconds> | name <session> <name> | forget <session> | who
  [session]`, MCP tool `speaker` (same actions), slash command
  `/auto-speech-speaker` (extras), `~/.config/auto-speech/speaker.toml`
  (`config/speaker.toml.example`), re-read when it changes. The daemon
  `status` reply carries `speaker` (`speaker.py`).
- **Every speak path carries its session.** The CLI `speak` and the
  standalone `speak.py` default `--session-id` from the shell's
  `CLAUDE_CODE_SESSION_ID`; the MCP `speak` tool takes an optional
  `session_id` and otherwise uses the session that launched the server;
  `playback_control` replays carry it; narration lines carry the session
  of their hook events.
- `config_validation` knows `[speaker]` (`names` is a table of string =
  string); `auto-speech doctor` reports its problems.

### Fixed

- A JSON line on the daemon socket whose `command` key names a known control
  (`status`, `speak`, `play_cache`, `interrupt`) is answered the same as
  `action`. Before, `{"command":"status"}` fell through to the legacy text
  wire and was spoken aloud (2026-10-18 17:51). `unix_ipc_server.control_payload()`
  reads either key; `tests/test_ipc_command_key.py` replays the line through a
  real server on a private socket.

## [0.4.0] - 2026-10-18

Nothing held is ever dropped: a missed list you can read, replay and clear
from the CLI and the MCP. Baseline tag `v0.3.0`; commits `2617431` (feature) plus this release-notes commit
landed on `main` by a `--no-ff` merge of `worktree/missed-list`;
`tests/run_all.sh`: 53 test files ran, 0 failed, under the isolated
runner with the caller's Claude Code session cleared. Release notes:
[docs/releases/v0.4.0.md](docs/releases/v0.4.0.md).

### Added
- **The missed list** (ADR-015, amended). A line held for another app's
  sound goes on the list as *held* the moment the hold starts and leaves
  it only once it has played. It stays as *missed* when the longest wait
  passes, when it turns out to be stale backlog once the sound stops, when
  a user interrupt releases its hold, or when the daemon restarted while
  it was held. `auto-speech missed` lists held and missed lines oldest
  first with when, why and the text; `missed --play` replays the missed
  ones in that order over any other sound, through the daemon, and each
  leaves the list once it has played; `missed --clear` forgets them. MCP
  tool `missed(action = list | play | clear)` prints the same text; slash
  command `/auto-speech-missed` (extras). One file:
  `~/.local/state/auto-speech/missed.json` (`AUTO_SPEECH_MISSED_FILE`
  overrides it; the test runner isolates it). The daemon `status` reply
  carries `missed` counts.
- `NativeAudioSink.play(hold=False)` plays one file over other sound (a
  replay); `already_waited` and `on_hold` carry the queue age and the hold
  callback to the gate; `last_hold` exposes the outcome.
  `DaemonClient.speak`/`play_cache` take `missed_id` and `hold`.

### Changed
- **Past the longest wait a held line is set aside, never dropped**
  (`EXPIRED` replaces `expired_drop`/`expired_play`). The longest wait
  (`max_wait_seconds`, 180 s) is now counted from when the line was asked
  for, so a line that waited behind an earlier hold is held only for the
  remainder; and once the sound stops, lines that sat behind a hold and
  are older than it go to the missed list instead of playing late, line
  by line. A line that is merely old because the queue was busy still
  plays.
- `yield status` and `yield check` say "then set aside as missed" where
  they said "then drop it".

### Removed
- `after_max_wait` (`drop` | `play`) from `[sound_yield]`: the loader
  names it in a warning and ignores it; `yield on/off/add` rewrite the
  file without it.

## [0.3.0] - 2026-10-18

Speech yields to other apps' sound, and the CLI and MCP surfaces reach
parity. Baseline tag `v0.2.0`; commits `e91a3c4..e91ea72 (plus this release-notes commit)` landed on `main`
by a `--no-ff` merge of `worktree/sound-yield`; `tests/run_all.sh`: 52 test files ran, 0 failed (630 counted unit tests plus the shell suites), under the isolated runner; live check 2026-10-18 16:06 (held 7.1 s behind an afplay tone, then spoke). Release notes:
[docs/releases/v0.3.0.md](docs/releases/v0.3.0.md).

### Added
- **Speech holds while another app plays sound** (ADR-015). By default a
  playback does not start while music, a video or a call is coming out of
  the speakers; it keeps its turn in the queue and plays when the sound
  stops. Past the longest hold (180 s) it is dropped and logged
  (`after_max_wait = "play"` plays it anyway). Detection reads Core
  Audio's process list and each process's running-output flag through
  ctypes, with the default output device's running-somewhere as fallback:
  no permission, no audio captured. auto-speech's own playback (its pid,
  its mpv, anything with `auto-speech` on its command line) never counts.
  `interrupt()` releases a hold like it stops a playback.
- **Exception list and off switch, the same in three places.**
  `auto-speech yield status | on | off | add <apps…> | remove <apps…> |
  clear | check` (alias `sound-yield`), the MCP tool `sound_yield(action,
  apps)` and `~/.config/auto-speech/sound-yield.toml` (`[sound_yield]`:
  `enabled`, `exceptions`, `max_wait_seconds`, `after_max_wait`,
  `poll_seconds`) share one action runner and one file. The daemon
  re-reads the file on every hold poll, so `yield off` or `yield add`
  releases a hold already in progress. `/auto-speech-yield` slash command
  (extras). `/auto-speech-doctor` validates the file. The daemon `status`
  reply reports `sound_yield.holding` and the last hold.
- `FEATURES.md` (feature catalog) and `docs/releases/` (per-version
  release notes with an index).
- **Unified `auto-speech` CLI dispatcher** (`bin/auto-speech`): speak,
  replay, pause, resume, restart, stop, seek, autoplay, narrate, yield,
  hook, doctor, update.
- **Expanded MCP server**: `speak`, `autoplay_turn`, `narrate_event`,
  `playback_control`, `session_configure`, `sound_yield`, `doctor`.
- **`speak` MCP server.** A stdio MCP server
  (`plugin/scripts/shell/run_mcp.sh`) with one tool, `speak(text)`, that
  says the words it gets aloud, verbatim. It returns as soon as the words
  are queued. A detached worker waits in the cross-session playback FIFO,
  honors the global mute, and never cuts off another playback. Register
  it with `bash setup/install-mcp.sh`.

### Fixed

- Leftover 0.1.0 opt-OUT copy on current surfaces now matches 0.2.0
  opt-IN: `/auto-speech-autoplay-status`, `/auto-speech-doctor`,
  `/auto-speech-scope`, and `docs/OPERATIONS.md`. Doctor reports `jq`.

### Fixed
- **Tests and development daemons can no longer reach the live speech
  service.** Every runtime path (`/tmp/auto-speech-daemon.sock`, the pid
  files, logs, markers, the mpv pid) now resolves through
  `AUTO_SPEECH_TMP_ROOT` (`state_paths.py` in Python, the same variable in
  the shell scripts; default `/tmp`, so the live daemon and hooks are
  unchanged). `tests/run_all.sh` exports a private per-run directory and
  socket, prints them, and stops any daemon a test started there.
  `tests/test_state_paths.py` proves it. Before this, a suite run could
  auto-start a worktree daemon on the live socket and send it an
  interrupt, cutting live speech.

### Changed
- `NativeAudioSink` takes a `sound_yield` gate (default on) and raises
  `PlaybackYielded` when a held playback is dropped; tests that drive a
  real sink against a mocked mpv rebind `DEFAULT_SOUND_YIELD_FACTORY`.
- Version strings: `auto-speech --version` and the MCP `serverInfo` report
  0.3.0.

## [0.2.0] - 2026-08-12

Autoplay actually works now — and it no longer speaks unless asked.

### Changed

- **BREAKING — autoplay is opt-IN per session.** It previously played in
  every session by default, with a marker to silence one. Enable a session
  with `/auto-speech-autoplay-on`; every other session stays silent.
  Enrollment markers live in a NEW directory
  (`~/.claude/auto-speech-autoplay-enabled/<session_id>`); the old
  `auto-speech-autoplay-sessions/` held opt-OUT markers and is never read
  as enrollment, so sessions that had asked for silence are not flipped on.
  `/auto-speech-scope solo` now enrolls the soloed session.
- A session whose id cannot be resolved (e.g. `jq` missing) no longer
  plays. Under the opt-out default it was deliberately let through to
  avoid total silence; under opt-in the safe direction is the opposite.
  `/auto-speech-doctor` reports `jq`.

### Fixed

- **Autoplay never played at all.** The Stop hook captured the beacon
  mtime with `stat -f %m` (whole seconds) and the worker compared it
  against Python's float `st_mtime`, so every worker read its own beacon
  as newer, declared itself superseded, and bailed during the coalesce
  window — silently, with no error surfaced. Captured at full precision,
  with a tolerance for float round-trip.
- **Every web playback after the first returned HTTP 500.** The web server
  holds one `MpvController` for the process lifetime and never calls
  `stop()`, leaving its FSM at `READY`; the next `start()` raised
  `IllegalTransition`, uncaught in both the speak and replay handlers.
- **A single bad phrase silenced a whole message on the CLI path.** The
  retry-split recovery for mlx-audio's content-dependent generate fault
  existed only in the web server, so `/auto-speech-speak` exited 5 with no
  audio. Extracted into shared `SpanSplitter` + `ResilientSynthesizer`
  collaborators used by every path; a chunk with nothing speakable now
  degrades to a gap instead of failing the message.
- The narrator dropped events that straddled a poll boundary: the tail
  advanced its offset past a partially-written line, losing both the
  fragment and its remainder. It now consumes only complete lines.
- A malformed `AUTO_SPEECH_AUTOPLAY_COALESCE` /
  `AUTO_SPEECH_NARRATION_WAIT_MAX` killed the autoplay worker with a
  traceback and no log line, violating its always-exit-0 contract.
- Type-confused JSON (`{"text": 123}`, non-string `voice`/`hash`/`target`,
  non-numeric `rewrite_timeout_s`) returned 500 instead of 400 across
  `/api/speak`, `/api/synthesize`, `/api/replay` and `/api/seek`.

### Added

- `SessionEnrollment` — testable model + writer for autoplay opt-in,
  mirroring `SoloScope`'s shape.
- Regression tests for each fix above, including the hook→worker mtime
  handoff the prior suite bypassed entirely, and the three-state hook gate
  (unenrolled bails / enrolled proceeds / global mute overrides).

## [0.1.0] - 2026-07-22

First public release.

### Added

- Local Kokoro TTS on Apple Silicon (mlx-audio) with Fibonacci-scaled
  buffered playback via mpv — sub-second time-to-first-audio on long texts —
  and a source-hash replay cache.
- End-of-turn autoplay via a Claude Code Stop hook: `verbatim` / `small` /
  `medium` / `large` modes, on by default with per-session opt-out, all/solo
  session scope, cross-session FIFO queue with coalescing and dedup.
- Optional real-time narrator subsystem: hook event stream → phase
  classifier → local MLX LLM → spoken one-liners while Claude works.
- Localhost web app (`127.0.0.1:7860`): paste-to-speak with Claude-CLI
  rewrite, playback transport, replay-cache browser, `/api/synthesize` +
  `/api/voices` for the browser extension, multi-voice with per-voice
  language codes, resilient chunk-splitting around an mlx-audio
  long-input bug.
- Chrome extension "AutoSpeech" (v0.4.0, independently versioned):
  right-click speak-selection backed by the local Kokoro server, browser-
  voice fallback, live voice picker, minimal host permissions.
- 8 curated Claude Code slash commands (speak, replay, app, autoplay-on/
  off/mode, scope, doctor) + 13 extra commands installable with
  `setup/install-plugin.sh --with-extras`. Commands resolve the clone
  location at runtime — no hardcoded paths.
- `setup/` scripts: locked-dependency install (uv), audible verify,
  plugin/hook installers with uninstall counterparts, optional
  SessionStart self-update bootstrap (lockfile-driven `uv sync`, never a
  network pull).
- `/auto-speech-doctor` health check (binaries, disk, logs, daemon,
  queue, scope; `--json` mode).
- CI on macOS: ruff, shellcheck, lockfile drift, hermetic test subset on
  a bare Python 3.12, and a Flask+numpy web-test lane.

### Security

- Web server binds loopback only and reflects CORS solely for
  Chrome-extension origins — arbitrary web pages cannot drive the API.
- No telemetry; all synthesis and narration run locally.

[Unreleased]: https://github.com/JoshuaRamirez/auto-speech/compare/v0.2.0...HEAD
[0.2.0]: https://github.com/JoshuaRamirez/auto-speech/compare/v0.1.0...v0.2.0
[0.1.0]: https://github.com/JoshuaRamirez/auto-speech/releases/tag/v0.1.0

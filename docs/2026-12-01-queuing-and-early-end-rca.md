# Root cause analysis: lines interrupting instead of queuing, and audio ending early

- Date: 2026-12-01
- Task: `task:auto-speech-queuing-and-early-end-fix`
- His report, 11:52: "your audio things via autospeech aren't queuing, they're interrupting - autospeech was specifically setup to handle that. also the audio is ending early. autospeech has been plagued with bugs. i need you to find out why. i need the problems underlying resolved today."

## Summary

The two symptoms share one main cause. Five other faults made the queue less dependable or hid what happened.

| # | Fault | Effect he heard | Fix |
|---|-------|-----------------|-----|
| 1 | No drain at the end of a line (`edge_padding.py` `DEFAULT_TAIL_MS = 0`, since fe2daf1, 10:21 today), and every line starts its own mpv 30 to 160 ms after the last one exits (next line rendered while one plays, ae30bd2) | **The end of each line was cut off, and the next line seemed to start over it** | A 500 ms tail of digital silence by default: the stream stays open until the last syllable has reached the headphones |
| 2 | A line at P2 jumped ahead of the remaining clips of a reply at P3 (`priority_arbiter._pop_highest_locked`) | Another desk's line, or a replay, landed **in the middle of** a reply said in several clips | A reply's next clip is always taken before anything else except a P1 barge-in |
| 3 | A new prompt in any narrated session stopped **every** session's playback, purged everyone's P3/P4 lines, and sent SIGTERM to whatever mpv `auto-speech-mpv.pid` named (`narrator_service.py`, UserPromptSubmit branch) | A line from one desk cut off when he typed in another | Only that session's own tool narration is dropped or ended. No pid kill at all |
| 4 | The narrator exited after 10 idle minutes, and launchd (keep-alive) started it again at once: 60+ restarts a day (`narrator_service.py` idle shutdown) | A window every 10 minutes in which a line found no socket (see 5). "meeting: began" logged again on every restart | No idle exit when the narrator is the launchd job |
| 5 | The client gave up after two retries 20 and 40 ms apart (`daemon_client._send_request`). It then fell back to the raw-text socket path, which drops the line's id, band and session (`speak.send_speech_request`) | A line sent during a restart could play as tool narration (purged by a barge-in), or twice | The client waits up to 8 s for a starting narrator (only while nothing was sent, so it can never queue twice). A line with an id never takes the raw path |
| 6 | An mpv killed by another process exited by signal and was treated as a clean play: the ledger said `done` and the history said heard (`native_audio_sink.play`) | A line cut from outside was recorded as heard in full, so nothing showed it | The sink tells an outside kill from its own interrupt. The narrator puts the line on the missed list and logs it |

## Evidence

### What was ruled out

- **The narrator's own queue never overlapped or cut a line.** Every `playing audio (N bytes)` in `/tmp/auto-speech-narrator-daemon.log` since 2026-11-19 was checked: 2,498 plays. No line started before the one before it could have finished (WAV length from N at 24 kHz 16-bit mono). Zero cases.
- **Synthesis does not truncate.** `apple_say_engine.synthesize` writes to `.partial` and renames only on success. A timeout raises and is retried, never kept half-made. Today's history WAVs end with 50 to 80 ms of quiet after the last word, which is a whole render. A new test renders a text and four times that text and checks the clip lengths scale and end in quiet.
- **mpv was not ended early by the narrator.** Today's ledger (`~/.local/state/auto-speech/lines.json`) shows each line's `playing_at` to `done_at` 0.3 to 0.6 s longer than its WAV, for example `turn-6a49a231db9a-c2`: 41.59 s for a 41.22 s clip. mpv played every sample it was given.
- **The desk's speech follow-up does not re-say queued lines.** `SpeechProof.Follow` restarts its deadline whenever a clip moves on or the queue ahead shortens. The desk sends every clip at `--priority 3` with its own line id (`RunToolAsync`). Nothing there interrupts.

### Cause 1: the end of each line is cut, and the next line seems to cut in

- On 2026-11-20 the history was measured: `say` leaves about 55 ms (25 to 180 ms) of quiet after the last word. His output is a USB Bluetooth adapter (Sennheiser BTD 700). The Mac sees 7 ms of latency and nothing of the radio hop behind it. mpv closes the output as soon as the last sample leaves the Mac. A 500 ms tail of silence covered this (`edge_padding.py`).
- At 09:58 today he asked for the headphone-lag workarounds to go. fe2daf1 (merged 10:26) set all three defaults to 0, including the tail.
- Since ae30bd2 (2026-11-27) the next line is rendered while one plays, so its mpv starts as soon as the last one exits. Today's ledger, from 10:26 on: the next line's `playing_at` comes **33 to 160 ms** after the last line's `done_at` (for example `turn-6a49a231db9a` to `-c2` 0.033 s; `turn-a27cec1747b2` to `-c2` 0.063 s; 30+ more pairs the same).
- So the last syllable (50 to 80 ms of clip after it, then the radio hop) was still on its way when the stream closed. A new stream opened within about 0.1 s and its first word arrived where the last one should have been. One cause, both of his reports: "ending early", and "interrupting" rather than one line waiting for the other.
- Fix: `DEFAULT_TAIL_MS = 500`, digital silence. Nothing audible is added and nothing is waited for before a line; the lead-in and the wake tone stay off, as he asked. The stream stays open until the end of the speech has drained to the headphones, and queued lines get a short breath between them. Proven by `test_edge_padding.PaddingReachesTheDeviceTest`, which runs real mpv into a file: the clip's samples come first, untouched, cold or warm, then 500 ms of zeros.

### Cause 2: a reply in clips was split by other lines

The desk says a reply as one clip per topic (`turn-<id>`, `turn-<id>-c2`, ...) at P3, sent one `auto-speech speak` call at a time. The arbiter always took P2 before P3. So `auto-speech speak` (P2 by default), the MCP speak tool, or a missed-line replay arriving mid-reply played between two clips of that reply. Another session's P3 line arriving between two of the desk's speak calls did the same. Fix: `reply_group(item)` = session + line id without `-cN`. Once a clip of a reply is taken, its next waiting clip is taken first, from any band; only P1 comes before it. `waiting()` and `play_order()` show the same order, so the next-line render and the control's queue tab agree with what plays.

### Cause 3: one session's prompt stopped everyone's speech

The `UserPromptSubmit` branch of `_process_chunk` (for a session with a `narrate-sessions` marker and no autoplay marker) called `_handle_p1_interrupt()`. That ended the line playing whatever its session, purged every session's P3 and P4 lines, and then sent `os.kill(pid, SIGTERM)` to the pid in `auto-speech-mpv.pid`. That pid is the narrator's own current player, or any process that has reused the number. Fix: `_barge_in_for_session(session_id)` drops only that session's own P4 narration still waiting, and ends only its own narration if it is the line in flight. No pid file is read and nothing is killed. `_pid_is_mpv`, now unused, is removed.

### Cause 4: the idle restart every 10 minutes

`auto-speech doctor` reports the narrator as launchd job `dev.auto-speech.narrator`, submitted keep-alive by `narrator_service_start.sh`. Today's log shows `idle for >600.0s → shutting down` followed in the same second by `started pid=…`, every 10 minutes (for example 18:08:19, 18:18:19, 18:28:19). Fix: `_kept_alive_by_launchd()` (launchd's `XPC_SERVICE_NAME` equals the label). The idle exit no longer applies to the launchd narrator. One started by hand still idles out as before.

### Cause 5: lines lost their id during a restart

`DaemonClient._send_request` made at most three attempts, 20 and 40 ms apart. After that, `cli.handle_speak` called `speak.send_speech_request`, whose last resort writes the bare text to the socket: no line id (so no dedup), no priority (so P4 narration, purgeable), no session. Fix: `CONNECT_WAIT_S = 8` (env `AUTO_SPEECH_CONNECT_WAIT_S`). The client waits and backs off (50 ms up to 400 ms) while the socket is missing or refusing. Nothing has been sent in that state, so a wait can never queue a line twice. A probe (`max_retries=0`, `is_alive`) still answers at once. The line id is passed through the fallback. A line with an id is reported failed rather than sent as bare text. `AUTO_SPEECH_AUTOSTART=never` lets a test or an operator hold the narrator down without the client starting one.

### Cause 6: a line cut from outside was recorded as heard

`NativeAudioSink.play` returned quietly for any mpv exit by SIGTERM or SIGKILL. A player killed by another process (the old cause 3, a kill by name, a stop sent around the narrator) was then marked `done` in the ledger and exported to the history as heard. Fix: `last_cut_from_outside` is true only when mpv died by a signal the sink did not send. `_play_and_record` then sets the line aside on the missed list (reason interrupted), logs `missed: the player was killed from outside the narrator`, and does not record it heard.

## Also fixed (the test suite)

`uv run pytest` had 15 failures on main before this work. All 15 passed under `tests/run_all.sh`, which runs one process per file. Under pytest they failed for these reasons:

- `conftest.py` did not clear the shell's Claude session id. `run_all.sh` does.
- Test files set `AUTO_SPEECH_TMP_ROOT` or `HOME` as they were imported, and pytest imports them all first. `conftest.py` now gives each file its own environment as its import left it.
- The stress test counted every mpv on the Mac, the live narrator's included. It now counts only its own children.
- Some e2e expectations predated the Homebrew mpv fallback, the auto-start, and the `clean_spawn` move.
- One interrupt test raced the player's start.

None of these changes weakens what a test checks. Result: pytest 1251 passed, 0 failed. `run_all.sh` 79 files, 0 failed. `ruff check` clean.

## Tests added

`tests/test_queue_not_interrupt.py` (also in `run_all.sh`), plus updated `test_edge_padding.py` and `test_narrator_service.py`:

- A P2 line waits until the reply in hand is said in full. Clips queued after another session's line still follow their reply. A barge-in still comes first. Lines without clips keep priority, then first in, first out.
- Six threads in three bands: never two plays at once, none dropped, each reply's clips in order.
- A prompt in a narrated session leaves other sessions' playing and queued lines alone and never kills by pid. It ends only its own narration.
- The launchd narrator never exits for being idle.
- A speak sent while the narrator restarts waits for it and is sent once, with its id and band. A probe does not wait. A line with an id never takes the raw path.
- An mpv killed from outside is marked cut. The sink's own interrupt is not.
- Real mpv: the whole clip, untouched, then 500 ms of silence, cold or warm.
- Real `say`: four times the text makes a clip more than 3.2 times as long, ending in quiet.

## Proof on the live narrator

See the pull request and the desk task's evidence: the narrator reloaded on the merged main, `auto-speech doctor`, and a live run of lines queued back to back across bands and sessions. Each line is checked in `lines.json`, its history sidecar and the narrator log: played after the one before it ended, for its full length.

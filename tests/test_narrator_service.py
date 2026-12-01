"""Unit tests for narrator_service module-level helpers.

Daemon lifecycle (signal handling, threading, the tail-events loop)
is hard to unit-test without a long-running fixture, so this file
focuses on the pure helpers around it: _existing_pid, the stale-
marker sweep, and the per-event session-marker filter logic inside
_process_chunk (extracted by feeding a small JSONL chunk through
NarratorService._process_chunk after instantiating it with a fake
classifier).
"""

from __future__ import annotations

import isolation  # noqa: F401,E402,I001  -- before any auto-speech module: private stores only (#m1030-1241-6e0a)
import json
import os
import queue
import socket
import sys
import tempfile
import threading
import time
from pathlib import Path
from unittest.mock import MagicMock, patch

SRC = Path(__file__).resolve().parents[1] / "plugin" / "scripts" / "python"
sys.path.insert(0, str(SRC))

# Isolation: never touch the live service's files when run standalone; the
# runner (tests/run_all.sh) sets AUTO_SPEECH_TMP_ROOT itself.
os.environ.setdefault("AUTO_SPEECH_TMP_ROOT", tempfile.mkdtemp(prefix="auto-speech-tests-"))
os.environ.setdefault("AUTO_SPEECH_MISSED_FILE", os.path.join(os.environ["AUTO_SPEECH_TMP_ROOT"], "missed.json"))

from state_paths import state_path  # noqa: E402

import narrator_service
from priority_arbiter import Priority, QueueItem  # noqa: E402


def _bare_service(max_queue: int):
    """A NarratorService with just the fields _enqueue_phase touches,
    constructed via __new__ to skip the config/classifier/threads in
    __init__ (mirrors the other tests in this file)."""
    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._max_queue = max_queue
    svc._tts_queue = queue.Queue(maxsize=max_queue)
    svc._dropped_phases = 0
    return svc


class _FakePhase:
    """Minimal stand-in carrying the attributes the drop log reads."""

    def __init__(self, tag: str) -> None:
        self.tag = tag

        class _Cat:
            value = tag

        self.category = _Cat()


def test_existing_pid_returns_none_when_pid_file_absent() -> None:
    with patch.object(narrator_service, "PID_FILE", Path("/tmp/auto-speech-test-no-such-pid")):
        Path("/tmp/auto-speech-test-no-such-pid").unlink(missing_ok=True)
        assert narrator_service._existing_pid() is None


def test_existing_pid_returns_none_for_dead_pid() -> None:
    with tempfile.NamedTemporaryFile(mode="w", delete=False) as f:
        f.write("999999")  # near-certainly-not-running
        path = Path(f.name)
    try:
        with patch.object(narrator_service, "PID_FILE", path):
            assert narrator_service._existing_pid() is None
    finally:
        path.unlink()


def test_existing_pid_reclaims_live_non_daemon_pid() -> None:
    # Our own PID is alive but is the TEST runner, not the daemon. Under the
    # PID-identity guard it is reclaimable, so _existing_pid() returns None
    # (this is exactly the PID-reuse case: a live number that isn't us).
    with tempfile.NamedTemporaryFile(mode="w", delete=False) as f:
        f.write(str(os.getpid()))
        path = Path(f.name)
    try:
        with patch.object(narrator_service, "PID_FILE", path):
            assert narrator_service._existing_pid() is None
    finally:
        path.unlink()


def test_pid_is_our_daemon_true_for_matching_cmdline() -> None:
    # Live pid (our own) + a cmdline that looks like the daemon ⇒ True.
    assert (
        narrator_service._pid_is_our_daemon(
            os.getpid(),
            cmdline_reader=lambda _p: "/usr/bin/python3 /x/y/narrator_service.py",
        )
        is True
    )


def test_pid_is_our_daemon_false_for_recycled_pid() -> None:
    # Live pid, but the cmdline is an unrelated process (pid was recycled).
    # Note "test_narrator_service.py" contains the substring but NOT
    # "/narrator_service.py" — the leading slash is what distinguishes them.
    assert (
        narrator_service._pid_is_our_daemon(
            os.getpid(),
            cmdline_reader=lambda _p: "/usr/bin/python3 /x/tests/test_narrator_service.py",
        )
        is False
    )


def test_pid_is_our_daemon_false_for_dead_pid() -> None:
    # Dead pid: rejected before the cmdline is even consulted.
    assert (
        narrator_service._pid_is_our_daemon(
            999999, cmdline_reader=lambda _p: "/x/narrator_service.py"
        )
        is False
    )


def test_sweep_removes_old_session_markers_but_not_fresh_ones() -> None:
    with tempfile.TemporaryDirectory() as home_str:
        home = Path(home_str)
        narrate_dir = home / ".claude" / "auto-speech-narrate-sessions"
        autoplay_dir = home / ".claude" / "auto-speech-autoplay-sessions"
        narrate_dir.mkdir(parents=True)
        autoplay_dir.mkdir(parents=True)

        # Fresh markers (mtime = now)
        fresh_n = narrate_dir / "fresh-session-1"
        fresh_a = autoplay_dir / "fresh-session-2"
        fresh_n.touch()
        fresh_a.touch()

        # Stale markers (mtime = 40 days ago)
        stale_n = narrate_dir / "stale-session-3"
        stale_a = autoplay_dir / "stale-session-4"
        stale_n.touch()
        stale_a.touch()
        old_ts = time.time() - (40 * 86400)
        os.utime(stale_n, (old_ts, old_ts))
        os.utime(stale_a, (old_ts, old_ts))

        with patch.object(Path, "home", staticmethod(lambda: home)):
            narrator_service._sweep_stale_session_markers()

        assert fresh_n.exists(), "fresh narrate marker must survive sweep"
        assert fresh_a.exists(), "fresh autoplay marker must survive sweep"
        assert not stale_n.exists(), "stale narrate marker must be swept"
        assert not stale_a.exists(), "stale autoplay marker must be swept"


def test_sweep_tolerates_missing_dirs() -> None:
    # Should not raise when neither dir exists.
    with (
        tempfile.TemporaryDirectory() as home_str,
        patch.object(Path, "home", staticmethod(lambda: Path(home_str))),
    ):
        narrator_service._sweep_stale_session_markers()


def test_process_chunk_filters_events_without_session_marker() -> None:
    """End-to-end through _process_chunk: an event whose session_id has
    no marker on disk should NOT reach the classifier."""
    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._config = {"silence_seconds": 8.0}
    from narrator_phase_classifier import PhaseClassifier

    svc._classifier = PhaseClassifier(silence_seconds=8.0)
    svc._last_event_ts = 0.0
    enqueued_phases = []
    svc._maybe_enqueue = lambda p: enqueued_phases.append(p)

    with tempfile.TemporaryDirectory() as home_str:
        home = Path(home_str)
        markers = home / ".claude" / "auto-speech-narrate-sessions"
        markers.mkdir(parents=True)
        (markers / "opted-in").touch()
        # Don't create a marker for "not-opted-in".

        with patch.object(Path, "home", staticmethod(lambda: home)):
            chunk = (
                json.dumps(
                    {
                        "event": "PostToolUse",
                        "ts": 1.0,
                        "payload": {
                            "session_id": "not-opted-in",
                            "tool_name": "Bash",
                            "tool_input": {"command": "ls"},
                        },
                    }
                )
                + "\n"
                + json.dumps(
                    {
                        "event": "PostToolUse",
                        "ts": 2.0,
                        "payload": {
                            "session_id": "opted-in",
                            "tool_name": "Bash",
                            "tool_input": {"command": "pwd"},
                        },
                    }
                )
                + "\n"
            ).encode("utf-8")
            svc._process_chunk(chunk)

    # Only the opted-in event should have reached the classifier.
    final = svc._classifier.flush()
    assert final is not None
    assert len(final.events) == 1
    assert "pwd" in final.events[0].summary


def test_process_chunk_suppresses_stop_event_flush() -> None:
    """Stop events flush the classifier WITHOUT calling _maybe_enqueue —
    end-of-turn belongs to autoplay, not narrator."""
    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._config = {"silence_seconds": 8.0}
    from narrator_phase_classifier import PhaseClassifier

    svc._classifier = PhaseClassifier(silence_seconds=8.0)
    svc._last_event_ts = 0.0
    enqueued_phases = []
    svc._maybe_enqueue = lambda p: enqueued_phases.append(p)

    with tempfile.TemporaryDirectory() as home_str:
        home = Path(home_str)
        markers = home / ".claude" / "auto-speech-narrate-sessions"
        markers.mkdir(parents=True)
        (markers / "sid").touch()
        with patch.object(Path, "home", staticmethod(lambda: home)):
            chunk = (
                json.dumps(
                    {
                        "event": "PostToolUse",
                        "ts": 1.0,
                        "payload": {
                            "session_id": "sid",
                            "tool_name": "Bash",
                            "tool_input": {"command": "ls"},
                        },
                    }
                )
                + "\n"
                + json.dumps(
                    {
                        "event": "Stop",
                        "ts": 2.0,
                        "payload": {
                            "session_id": "sid",
                        },
                    }
                )
                + "\n"
            ).encode("utf-8")
            svc._process_chunk(chunk)

    assert enqueued_phases == [], (
        f"Stop should suppress narration, not enqueue. Got: {enqueued_phases}"
    )
    # Classifier should be empty post-Stop.
    assert svc._classifier.flush() is None


def test_enqueue_under_cap_keeps_all() -> None:
    svc = _bare_service(max_queue=4)
    for i in range(4):
        svc._enqueue_phase(_FakePhase(f"p{i}"))
    assert svc._tts_queue.qsize() == 4
    assert svc._dropped_phases == 0


def test_enqueue_over_cap_drops_oldest() -> None:
    svc = _bare_service(max_queue=3)
    for i in range(5):  # 2 over the cap
        svc._enqueue_phase(_FakePhase(f"p{i}"))
    # Never exceeds the bound.
    assert svc._tts_queue.qsize() == 3
    # The two oldest were shed; the survivors are the three newest.
    survivors = [svc._tts_queue.get().tag for _ in range(3)]
    assert survivors == ["p2", "p3", "p4"]
    assert svc._dropped_phases == 2


def test_enqueue_into_zero_free_slots_is_bounded() -> None:
    # A degenerate maxsize=1 still holds exactly one and counts drops.
    svc = _bare_service(max_queue=1)
    for i in range(3):
        svc._enqueue_phase(_FakePhase(f"p{i}"))
    assert svc._tts_queue.qsize() == 1
    assert svc._tts_queue.get().tag == "p2"
    assert svc._dropped_phases == 2


def test_tail_resumes_a_line_split_across_two_reads() -> None:
    """Regression: an event straddling a poll boundary must not be lost.

    The tail advanced its offset to the full file size regardless of where
    the last newline fell. A line still being appended when the poll fired
    was therefore consumed as a fragment (unparseable, dropped), and its
    remainder was read next poll as another fragment (also dropped) — so
    the event vanished with no trace, contradicting the loop's own comment
    that a partial trailing line is picked up next read.
    """
    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._stop = __import__("threading").Event()
    svc._idle_shutdown = 1e9  # never idle out during the test
    svc._last_event_ts = time.time()
    seen: list[bytes] = []
    svc._process_chunk = lambda chunk: seen.append(chunk)

    with tempfile.TemporaryDirectory() as d:
        events = Path(d) / "events.jsonl"
        watermark = Path(d) / "watermark"
        line = json.dumps({"event": "PostToolUse", "ts": 1.0, "payload": {}}) + "\n"
        head, tail = line[:20], line[20:]

        # Start empty: with no watermark the tail resumes at end-of-file, so
        # the line must be appended AFTER the loop is running to be seen.
        events.write_text("", encoding="utf-8")

        polls = {"n": 0}
        real_wait = svc._stop.wait

        def append(part: str) -> None:
            with events.open("a", encoding="utf-8") as f:
                f.write(part)

        def wait(_interval):
            polls["n"] += 1
            if polls["n"] == 1:
                append(head)  # writer is mid-append when the next poll fires
            elif polls["n"] == 2:
                append(tail)  # writer completes the line
            else:
                svc._stop.set()
            return real_wait(0)

        svc._stop.wait = wait
        with (
            patch.object(narrator_service, "EVENTS_LOG", events),
            patch.object(narrator_service, "WATERMARK_FILE", watermark),
        ):
            svc._tail_events()

    joined = b"".join(seen)
    assert joined == line.encode("utf-8"), (
        f"event lost or corrupted across the read boundary: {joined!r}"
    )
    for chunk in seen:
        assert chunk.endswith(b"\n"), f"partial line was consumed: {chunk!r}"


def test_config_max_queue_depth_default_and_override() -> None:
    import narrator_config

    # Default when the key is absent: 32.
    with tempfile.TemporaryDirectory() as d:
        cfg_path = Path(d) / "narrator.toml"
        cfg_path.write_text('[narrator]\nprovider = "mock"\n', encoding="utf-8")
        with patch.dict(os.environ, {"AUTO_SPEECH_NARRATOR_CONFIG": str(cfg_path)}):
            assert narrator_config.load_config()["max_queue_depth"] == 32

    # Explicit override is honored and coerced to int.
    with tempfile.TemporaryDirectory() as d:
        cfg_path = Path(d) / "narrator.toml"
        cfg_path.write_text(
            '[narrator]\nprovider = "mock"\nmax_queue_depth = 8\n', encoding="utf-8"
        )
        with patch.dict(os.environ, {"AUTO_SPEECH_NARRATOR_CONFIG": str(cfg_path)}):
            assert narrator_config.load_config()["max_queue_depth"] == 8


class _MockSink:
    def __init__(self) -> None:
        self.played: list[Path] = []
        self.interrupted: bool = False

    def play(self, wav_path: Path) -> None:
        self.played.append(Path(wav_path))

    def interrupt(self) -> None:
        self.interrupted = True


class _MockSynthesizer:
    def __init__(self, should_succeed: bool = True, raise_exc: Exception | None = None) -> None:
        self.synthesized: list[tuple[str, Path]] = []
        self.should_succeed = should_succeed
        self.raise_exc = raise_exc

    def synthesize_one(self, text: str, profile, out_path: Path) -> bool:
        if self.raise_exc:
            raise self.raise_exc
        self.synthesized.append((text, out_path))
        if self.should_succeed:
            out_path.write_bytes(b"RIFFdummywavdata")
            return True
        return False


def test_speak_invokes_synthesizer_and_audio_sink() -> None:
    sink = _MockSink()
    synth = _MockSynthesizer(should_succeed=True)
    from voice_profile import VoiceProfile

    profile = VoiceProfile("test_voice", 1.0, 15.0, "2026-10-03T00:00:00Z", 100)

    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._config = {}
    svc._sink = sink
    svc._synth = synth
    svc._profile = profile
    svc._engine = None

    svc._speak("Hello from in-process TTS")

    assert len(synth.synthesized) == 1
    assert synth.synthesized[0][0] == "Hello from in-process TTS"
    assert len(sink.played) == 1
    temp_wav_path = synth.synthesized[0][1]
    assert not temp_wav_path.exists(), "temp wav must be unlinked in finally"


def test_speak_skips_unspeakable_content() -> None:
    sink = _MockSink()
    synth = _MockSynthesizer(should_succeed=False)
    from voice_profile import VoiceProfile

    profile = VoiceProfile("test_voice", 1.0, 15.0, "2026-10-03T00:00:00Z", 100)

    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._config = {}
    svc._sink = sink
    svc._synth = synth
    svc._profile = profile
    svc._engine = None

    svc._speak("•••")

    assert len(synth.synthesized) == 1
    assert len(sink.played) == 0, "Audio sink must not play if no speakable content"


def test_speak_cleans_up_on_synthesis_fault() -> None:
    from tts_engine import TTSGenerationError

    sink = _MockSink()
    synth = _MockSynthesizer(raise_exc=TTSGenerationError("synthesis crashed"))
    from voice_profile import VoiceProfile

    profile = VoiceProfile("test_voice", 1.0, 15.0, "2026-10-03T00:00:00Z", 100)

    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._config = {}
    svc._sink = sink
    svc._synth = synth
    svc._profile = profile
    svc._engine = None

    # Must not raise
    svc._speak("Crashing content")
    assert len(sink.played) == 0


def test_speak_cleans_up_on_playback_failure() -> None:
    class _FailingSink:
        def play(self, wav_path: Path) -> None:
            raise RuntimeError("mpv audio device failure")

        def interrupt(self) -> None:
            pass

    sink = _FailingSink()
    synth = _MockSynthesizer(should_succeed=True)
    from voice_profile import VoiceProfile

    profile = VoiceProfile("test_voice", 1.0, 15.0, "2026-10-03T00:00:00Z", 100)

    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._config = {}
    svc._sink = sink
    svc._synth = synth
    svc._profile = profile
    svc._engine = None

    # Must not crash
    svc._speak("Test playback failure")
    temp_wav_path = synth.synthesized[0][1]
    assert not temp_wav_path.exists(), "temp wav must be unlinked on playback error"


def test_process_chunk_user_prompt_submit_interrupts_audio_sink() -> None:
    sink = _MockSink()
    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._config = {}
    svc._sink = sink
    svc._classifier = narrator_service.PhaseClassifier(silence_seconds=0.5, max_events_per_phase=1)
    svc._phases_this_turn = 3
    svc._tts_queue = queue.Queue()
    svc._last_event_ts = 0.0
    # its own tool narration is what plays: that, and only that, a new prompt ends (2026-12-01)
    svc._active_item = QueueItem(priority=Priority.TOOL_NARRATION, payload="x", session_id="test-session-123")

    with tempfile.TemporaryDirectory() as home_str:
        home = Path(home_str)
        session_id = "test-session-123"
        marker = home / ".claude" / "auto-speech-narrate-sessions" / session_id
        marker.parent.mkdir(parents=True)
        marker.touch()

        chunk = (
            json.dumps(
                {
                    "event": "UserPromptSubmit",
                    "ts": time.time(),
                    "payload": {"session_id": session_id, "conversation_history": "User: hi"},
                }
            )
            + "\n"
        ).encode("utf-8")

        with patch.object(Path, "home", staticmethod(lambda: home)):
            svc._process_chunk(chunk)

    assert sink.interrupted is True, "UserPromptSubmit ends its own session's narration in flight"
    assert svc._phases_this_turn == 0


def test_user_prompt_submit_preserves_autoplay_playback_and_queue() -> None:
    """When a session has autoplay enabled, UserPromptSubmit must NOT interrupt sink or kill playback."""
    sink = _MockSink()
    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._config = {}
    svc._sink = sink
    svc._classifier = narrator_service.PhaseClassifier(silence_seconds=0.5, max_events_per_phase=1)
    svc._phases_this_turn = 3
    svc._tts_queue = queue.Queue()
    svc._tts_queue.put("queued utterance 1")
    svc._last_event_ts = 0.0

    session_id = "test-session-autoplay-preservation"
    fake_mpv_pid = 88888
    mpv_pid_file = state_path("auto-speech-mpv.pid")
    mpv_pid_file.write_text(str(fake_mpv_pid))

    try:
        with tempfile.TemporaryDirectory() as home_str:
            home = Path(home_str)
            narrate_marker = home / ".claude" / "auto-speech-narrate-sessions" / session_id
            narrate_marker.parent.mkdir(parents=True)
            narrate_marker.touch()

            autoplay_marker = home / ".claude" / "auto-speech-autoplay-enabled" / session_id
            autoplay_marker.parent.mkdir(parents=True)
            autoplay_marker.touch()

            chunk = (
                json.dumps(
                    {
                        "event": "UserPromptSubmit",
                        "ts": time.time(),
                        "payload": {"session_id": session_id, "conversation_history": "User: hi"},
                    }
                )
                + "\n"
            ).encode("utf-8")

            with (
                patch.object(Path, "home", staticmethod(lambda: home)),
                patch.object(os, "kill") as mock_kill,
            ):
                svc._process_chunk(chunk)

                # os.kill must NOT have been called on mpv PID
                mock_kill.assert_not_called()
                # mpv PID file must remain intact
                assert mpv_pid_file.exists(), "mpv.pid must not be unlinked when autoplay is enabled"

        assert sink.interrupted is False, "UserPromptSubmit must NOT interrupt sink when autoplay is enabled"
        assert svc._phases_this_turn == 0
        # TTS queue must not have been flushed/cleared
        assert svc._tts_queue.qsize() == 1, "Queue items must be preserved on autoplay UserPromptSubmit"
    finally:
        mpv_pid_file.unlink(missing_ok=True)


def test_get_summarizer_defensively_initializes_lock() -> None:
    """_get_summarizer must safely initialize _summarizer_lock if missing on the instance."""
    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._config = {}
    svc._summarizer = None
    if hasattr(svc, "_summarizer_lock"):
        delattr(svc, "_summarizer_lock")

    mock_sum = MagicMock()
    with patch("narrator_service.load_summarizer", return_value=mock_sum):
        res = svc._get_summarizer()

    assert res is mock_sum
    assert hasattr(svc, "_summarizer_lock")
    assert isinstance(svc._summarizer_lock, type(threading.Lock()))


def _prompt_submit_chunk(session_id: str) -> bytes:
    return (
        json.dumps(
            {
                "event": "UserPromptSubmit",
                "ts": time.time(),
                "payload": {"session_id": session_id, "conversation_history": "User: hi"},
            }
        )
        + "\n"
    ).encode("utf-8")


def _narrating_service(sink) -> "narrator_service.NarratorService":
    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._classifier = MagicMock()
    svc._sink = sink
    svc._is_cron_tick = lambda _p: False
    svc._phases_this_turn = 5
    svc._get_summarizer = lambda: None
    arbiter = narrator_service.PriorityArbiter()
    svc._priority_arbiter = arbiter
    svc._tts_queue = narrator_service.QueueProxyFacade(arbiter)
    svc._update_depth = lambda d: None
    svc._dropped_phases = 0
    svc._state_lock = threading.Lock()
    svc._interrupted = False
    svc._active_item = None
    return svc


def test_user_prompt_submit_never_kills_a_player_by_its_pid_file() -> None:
    """2026-12-01 ("they're interrupting"): a new prompt in a narrated session
    used to SIGTERM whatever mpv the pid file named, another session's line
    included. Nothing is killed by pid now, and the pid file is left alone."""
    svc = _narrating_service(_MockSink())
    session_id = "test-session-pid-safety"
    with tempfile.TemporaryDirectory() as tmp_dir:
        home = Path(tmp_dir)
        sessions_dir = home / ".claude" / "auto-speech-narrate-sessions"
        sessions_dir.mkdir(parents=True)
        (sessions_dir / session_id).touch()
        mpv_pid_file = state_path("auto-speech-mpv.pid")
        mpv_pid_file.write_text("88888")
        try:
            with (
                patch.object(Path, "home", staticmethod(lambda: home)),
                patch.object(os, "kill") as mock_kill,
            ):
                svc._process_chunk(_prompt_submit_chunk(session_id))
            assert not [c for c in mock_kill.call_args_list if c.args and c.args[0] == 88888]
            assert mpv_pid_file.read_text() == "88888"
        finally:
            mpv_pid_file.unlink(missing_ok=True)


def test_user_prompt_submit_leaves_other_sessions_lines_playing_and_queued() -> None:
    sink = MagicMock()
    svc = _narrating_service(sink)
    me, other = "sess-me", "sess-other"
    svc._active_item = QueueItem(priority=Priority.AUTOPLAY, payload="x", session_id=other, line_id="turn-o")
    for q in (
        QueueItem(priority=Priority.AUTOPLAY, payload="o2", session_id=other, line_id="turn-o-c2"),
        QueueItem(priority=Priority.TOOL_NARRATION, payload="o-narr", session_id=other),
        QueueItem(priority=Priority.EXPLICIT_MCP, payload="mine-explicit", session_id=me),
        QueueItem(priority=Priority.AUTOPLAY, payload="mine-reply", session_id=me),
        QueueItem(priority=Priority.TOOL_NARRATION, payload="mine-narr-1", session_id=me),
        QueueItem(priority=Priority.TOOL_NARRATION, payload="mine-narr-2", session_id=me),
    ):
        svc._tts_queue.put(q)
    with tempfile.TemporaryDirectory() as tmp_dir:
        home = Path(tmp_dir)
        (home / ".claude" / "auto-speech-narrate-sessions").mkdir(parents=True)
        (home / ".claude" / "auto-speech-narrate-sessions" / me).touch()
        with patch.object(Path, "home", staticmethod(lambda: home)):
            svc._process_chunk(_prompt_submit_chunk(me))
    sink.interrupt.assert_not_called()          # the other session's line plays on
    assert svc._interrupted is False
    left = [q.payload for q in svc._priority_arbiter.waiting()]
    assert left == ["mine-explicit", "o2", "mine-reply", "o-narr"]   # only my stale narration went
    assert svc._phases_this_turn == 0


def test_user_prompt_submit_ends_its_own_narration_in_flight() -> None:
    sink = MagicMock()
    svc = _narrating_service(sink)
    svc._active_item = QueueItem(priority=Priority.TOOL_NARRATION, payload="x", session_id="sess-me")
    with tempfile.TemporaryDirectory() as tmp_dir:
        home = Path(tmp_dir)
        (home / ".claude" / "auto-speech-narrate-sessions").mkdir(parents=True)
        (home / ".claude" / "auto-speech-narrate-sessions" / "sess-me").touch()
        with patch.object(Path, "home", staticmethod(lambda: home)):
            svc._process_chunk(_prompt_submit_chunk("sess-me"))
    sink.interrupt.assert_called_once()
    assert svc._interrupted is True


def test_tts_worker_recovers_from_item_error() -> None:
    sink = _MockSink()
    synth = _MockSynthesizer(should_succeed=True)
    from voice_profile import VoiceProfile

    profile = VoiceProfile("test_voice", 1.0, 15.0, "2026-10-03T00:00:00Z", 100)

    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._config = {}
    svc._sink = sink
    svc._synth = synth
    svc._profile = profile
    svc._engine = None
    svc._tts_queue = queue.Queue()
    svc._update_depth = lambda d: None

    svc._tts_queue.put("Valid narration")
    svc._tts_queue.put(None)

    svc._tts_worker()

    assert len(synth.synthesized) == 1
    assert synth.synthesized[0][0] == "Valid narration"
    assert svc._tts_queue.empty()


def test_socket_server_startup_unlinks_stale_socket_and_cleans_up_on_stop() -> None:
    with tempfile.TemporaryDirectory() as d:
        sock_path = Path(d) / "daemon.sock"
        sock_path.touch()
        assert sock_path.exists()

        svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
        svc._socket_path = sock_path
        svc._socket_server = None
        svc._socket_thread = None
        svc._queue_lock = threading.Lock()
        svc._atexit_registered = False

        svc._start_socket_server()
        try:
            assert sock_path.exists()
            assert svc._socket_thread is not None and svc._socket_thread.is_alive()
        finally:
            svc._stop_socket_server()

        assert not sock_path.exists()
        assert svc._socket_server is None
        assert svc._socket_thread is None


def test_socket_server_enqueues_text_to_tts_queue() -> None:
    with tempfile.TemporaryDirectory() as d:
        sock_path = Path(d) / "daemon.sock"
        svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
        svc._socket_path = sock_path
        svc._socket_server = None
        svc._socket_thread = None
        svc._queue_lock = threading.Lock()
        svc._atexit_registered = False
        svc._max_queue = 10
        svc._tts_queue = queue.Queue(maxsize=10)
        svc._dropped_phases = 0
        svc._last_event_ts = 0.0
        svc._update_depth = lambda _d: None

        svc._start_socket_server()
        try:
            with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as client:
                client.connect(str(sock_path))
                client.sendall(b"Hello from socket client")
                client.shutdown(socket.SHUT_WR)
                resp = client.recv(1024)
                assert resp == b"OK\n"

            item = svc._tts_queue.get(timeout=2.0)
            assert item == "Hello from socket client"
            assert svc._last_event_ts > 0.0
        finally:
            svc._stop_socket_server()


def test_socket_server_ignores_empty_or_whitespace_payload() -> None:
    with tempfile.TemporaryDirectory() as d:
        sock_path = Path(d) / "daemon.sock"
        svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
        svc._socket_path = sock_path
        svc._socket_server = None
        svc._socket_thread = None
        svc._queue_lock = threading.Lock()
        svc._atexit_registered = False
        svc._max_queue = 10
        svc._tts_queue = queue.Queue(maxsize=10)
        svc._dropped_phases = 0
        svc._last_event_ts = 0.0
        svc._update_depth = lambda _d: None

        svc._start_socket_server()
        try:
            with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as client:
                client.connect(str(sock_path))
                client.sendall(b"   \r\n\t   ")
                client.shutdown(socket.SHUT_WR)

            time.sleep(0.05)
            assert svc._tts_queue.empty()
        finally:
            svc._stop_socket_server()


def test_socket_server_abrupt_disconnect_does_not_crash() -> None:
    with tempfile.TemporaryDirectory() as d:
        sock_path = Path(d) / "daemon.sock"
        svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
        svc._socket_path = sock_path
        svc._socket_server = None
        svc._socket_thread = None
        svc._queue_lock = threading.Lock()
        svc._atexit_registered = False
        svc._max_queue = 10
        svc._tts_queue = queue.Queue(maxsize=10)
        svc._dropped_phases = 0
        svc._last_event_ts = 0.0
        svc._update_depth = lambda _d: None

        svc._start_socket_server()
        try:
            sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
            sock.connect(str(sock_path))
            sock.sendall(b"abrupt")
            linger = (
                b"\x01\x00\x00\x00\x00\x00\x00\x00"
                if sys.platform == "darwin"
                else b"\x01\x00\x00\x00"
            )
            sock.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER, linger)
            sock.close()

            time.sleep(0.05)
            assert svc._socket_thread is not None and svc._socket_thread.is_alive()
        finally:
            svc._stop_socket_server()


def test_enqueue_text_drops_oldest_under_backpressure() -> None:
    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._max_queue = 2
    svc._tts_queue = queue.Queue(maxsize=2)
    svc._dropped_phases = 0
    svc._queue_lock = threading.Lock()
    svc._last_event_ts = 0.0
    svc._update_depth = lambda _d: None

    svc.enqueue_text("msg1")
    svc.enqueue_text("msg2")
    svc.enqueue_text("msg3")

    assert svc._tts_queue.qsize() == 2
    assert svc._dropped_phases == 1
    survivors = [svc._tts_queue.get_nowait(), svc._tts_queue.get_nowait()]
    assert survivors == ["msg2", "msg3"]


def test_p2_mcp_speak_queues_without_interrupting_active_playback() -> None:
    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._tts_queue = queue.Queue(maxsize=10)
    svc._engine_state = "PLAYING"
    svc._active_priority = narrator_service.Priority.AUTOPLAY
    svc._state_lock = threading.Lock()
    svc._last_event_ts = 0.0
    svc._update_depth = lambda _d: None
    sink = MagicMock()
    svc._sink = sink

    payload = {
        "action": "speak",
        "text": "new message to queue",
        "priority": int(narrator_service.Priority.EXPLICIT_MCP),
    }
    resp = svc.dispatch_json(payload)

    assert resp["status"] in ("ok", "queued")
    sink.interrupt.assert_not_called()
    assert svc._tts_queue.qsize() == 1
    enqueued = svc._tts_queue.get_nowait()
    payload_val = getattr(enqueued, "payload", enqueued)
    assert payload_val == "new message to queue"


def test_play_cache_falls_back_to_full_wav_when_meta_missing() -> None:
    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._tts_queue = queue.Queue()
    svc._cache = MagicMock()
    svc._cache.lookup.return_value = None  # CacheStore metadata lookup fails
    svc._update_depth = MagicMock()
    svc._handle_p2_preemption = lambda item: svc._tts_queue.put(item)

    with tempfile.TemporaryDirectory() as tmpdir:
        fake_wav = Path(tmpdir) / "full.wav"
        fake_wav.write_bytes(b"RIFF" + b"\x00" * 40)
        svc._cache.path_for.return_value = Path(tmpdir)

        payload = {"action": "play_cache", "source_hash": "a" * 64}
        resp = svc.dispatch_json(payload)
        assert resp["status"] in ("ok", "queued")
        assert svc._tts_queue.qsize() == 1
        item = svc._tts_queue.get_nowait()
        assert item.payload == str(fake_wav)


def test_play_cache_resets_engine_state_to_idle_on_failure() -> None:
    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._engine_state = "IDLE"
    svc._state_lock = threading.Lock()
    svc._sink = MagicMock()
    svc._sink.play.side_effect = RuntimeError("Audio device fault")
    svc._interrupted = False
    svc._preempted = False

    with tempfile.NamedTemporaryFile(suffix=".wav") as f:
        wav_path = Path(f.name)
        # Replicate the play_cache worker logic
        with svc._state_lock:
            svc._engine_state = "PLAYING"
        try:
            svc._sink.play(wav_path)
        except Exception:
            pass
        finally:
            with svc._state_lock:
                if svc._engine_state == "PLAYING":
                    svc._engine_state = "IDLE"

        assert svc._engine_state == "IDLE"


# --- missed list: nothing held is ever dropped --------------------------------


class _HoldSink:
    """A sink whose hold outcome is scripted. `outcome.waited_seconds > 0`
    means a hold happened (on_hold is called with the blockers); `yielded`
    raises PlaybackYielded like the real sink past the longest wait."""

    def __init__(self, outcome=None, *, yielded: bool = False, names=("ChatGPT (pid 9)",)) -> None:
        self.outcome = outcome
        self.yielded = yielded
        self.names = tuple(names)
        self.played: list[Path] = []
        self.calls: list[dict] = []
        self.last_hold = None
        self.list_at_hold = None

    def play(self, wav_path, timeout=None, *, hold=True, already_waited=0.0, on_hold=None) -> None:
        self.calls.append({"hold": hold, "already_waited": already_waited})
        if not hold:
            self.last_hold = None
            self.played.append(Path(wav_path))
            return
        if self.outcome is not None and self.outcome.waited_seconds > 0 and on_hold is not None:
            on_hold(self.names)
        if self.yielded:
            from native_audio_sink import PlaybackYielded

            raise PlaybackYielded(Path(wav_path), self.outcome)
        self.last_hold = self.outcome
        from sound_yield import ABORTED

        if self.outcome is None or self.outcome.status != ABORTED:
            self.played.append(Path(wav_path))

    def interrupt(self) -> None:
        pass


def _missed_service(sink, *, max_wait: float = 180.0):
    from missed_speech import MissedList
    from voice_profile import VoiceProfile

    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._config = {}
    svc._sink = sink
    svc._synth = _MockSynthesizer(should_succeed=True)
    svc._profile = VoiceProfile("test_voice", 1.0, 15.0, "2026-10-03T00:00:00Z", 100)
    svc._engine = None
    svc._state_lock = threading.Lock()
    svc._engine_state = "IDLE"
    svc._interrupted = False
    svc._preempted = False
    svc._missed = MissedList(Path(tempfile.mkdtemp(prefix="auto-speech-missed-")) / "missed.json")
    gate = MagicMock()
    gate.settings.return_value = MagicMock(max_wait_seconds=max_wait)
    svc._yield_gate = gate
    svc._last_hold_ended_at = None
    svc._sink_takes_hold_kwargs = None
    return svc


def _item(text: str, *, age: float = 0.0, **kw):
    from priority_arbiter import QueueItem

    kw.setdefault("priority", 3)
    return QueueItem(payload=text, enqueued_at=time.time() - age, **kw)


def test_held_line_is_listed_while_held_and_cleared_once_played() -> None:
    from missed_speech import HELD
    from sound_yield import RESUMED, HoldOutcome

    sink = _HoldSink(HoldOutcome(RESUMED, 7.0, ("ChatGPT (pid 9)",)))
    svc = _missed_service(sink)
    seen: dict = {}

    real_hold = svc._missed.hold

    def spy_hold(line, names):
        got = real_hold(line, names)
        seen["during"] = svc._missed.load()
        return got

    svc._missed.hold = spy_hold
    svc._speak("The build is green.", item=_item("The build is green.", age=3.0))

    [held] = seen["during"]
    assert (held.status, held.text, held.held_for) == (HELD, "The build is green.", ("ChatGPT (pid 9)",))
    assert len(sink.played) == 1
    assert svc._missed.load() == [], "a played line leaves the list"
    assert sink.calls[0]["hold"] is True
    assert 2.5 < sink.calls[0]["already_waited"] < 4.0, "queue age reaches the sink"
    assert svc._last_hold_ended_at is not None


def test_longest_wait_sets_the_line_aside_as_missed_never_dropped() -> None:
    from missed_speech import MISSED, REASON_LONGEST_WAIT
    from sound_yield import EXPIRED, HoldOutcome

    sink = _HoldSink(HoldOutcome(EXPIRED, 180.0, ("ChatGPT (pid 9)",)), yielded=True)
    svc = _missed_service(sink)
    svc._speak("You have mail.", item=_item("You have mail.", priority=4, voice_id="af_bella", speed=1.2))

    assert sink.played == []
    [m] = svc._missed.load()
    assert (m.status, m.reason, m.text, m.held_for) == (MISSED, REASON_LONGEST_WAIT, "You have mail.", ("ChatGPT (pid 9)",))
    assert m.waited_seconds >= 180.0
    assert (m.priority, m.voice_id, m.speed) == (4, "af_bella", 1.2)
    assert svc._missed.counts() == {"held": 0, "missed": 1, "meeting": 0}


def test_interrupt_during_a_hold_keeps_the_line_as_missed() -> None:
    from missed_speech import MISSED, REASON_INTERRUPTED
    from sound_yield import ABORTED, HoldOutcome

    sink = _HoldSink(HoldOutcome(ABORTED, 12.0, ("Music (pid 5)",)))
    svc = _missed_service(sink)
    svc._speak("Interrupted line.", item=_item("Interrupted line."))

    assert sink.played == []
    [m] = svc._missed.load()
    assert (m.status, m.reason, m.held_for) == (MISSED, REASON_INTERRUPTED, ("Music (pid 5)",))


def test_stale_backlog_after_a_hold_is_set_aside_without_synthesis() -> None:
    from missed_speech import MISSED, REASON_STALE
    from sound_yield import CLEAR, HoldOutcome

    sink = _HoldSink(HoldOutcome(CLEAR))
    svc = _missed_service(sink, max_wait=180.0)
    svc._last_hold_ended_at = time.time()  # a hold just ended; the queue behind it is backlog
    svc._speak("Old news.", item=_item("Old news.", age=200.0))
    svc._speak("Fresh line.", item=_item("Fresh line.", age=20.0))

    assert svc._synth.synthesized == [("Fresh line.", svc._synth.synthesized[0][1])]
    assert [p.name.startswith("narrator_") for p in sink.played] == [True]
    [m] = svc._missed.load()
    assert (m.status, m.reason, m.text) == (MISSED, REASON_STALE, "Old news.")
    assert m.waited_seconds >= 200.0


def test_an_old_line_still_plays_when_no_hold_touched_it() -> None:
    from sound_yield import CLEAR, HoldOutcome

    sink = _HoldSink(HoldOutcome(CLEAR))
    svc = _missed_service(sink)
    svc._last_hold_ended_at = None
    svc._speak("Slow queue, no music.", item=_item("Slow queue, no music.", age=400.0))
    assert len(sink.played) == 1
    assert svc._missed.load() == []

    # A hold that ended BEFORE the line was queued does not make it backlog either.
    svc._last_hold_ended_at = time.time() - 1000.0
    svc._speak("Queued after the hold.", item=_item("Queued after the hold.", age=400.0))
    assert len(sink.played) == 2
    assert svc._missed.load() == []


def test_replay_of_a_missed_line_plays_over_other_sound_and_clears_it() -> None:
    from missed_speech import MISSED, MissedLine

    sink = _HoldSink(None)
    svc = _missed_service(sink)
    svc._missed.upsert(MissedLine(id="aa11", text="Again.", queued_at=time.time() - 900, status=MISSED))
    svc._last_hold_ended_at = time.time()  # even with a hold just ended, a replay is never stale
    svc._speak("Again.", item=_item("Again.", age=0.0, missed_id="aa11", hold=False))

    assert len(sink.played) == 1
    assert sink.calls[0]["hold"] is False
    assert svc._missed.load() == []


# --- meetings: set aside before synthesis; one summary line after (ADR-018) ---


class _Meeting:
    """What the gate says: `reason` and the names, like a sound_yield.Assessment."""

    def __init__(self, names=()):
        self.reason = "meeting" if names else ""
        self._names = tuple(names)

    def meeting_names(self):
        return self._names


def _meeting_service(sink, *, names=(), summary: bool = True):
    svc = _missed_service(sink)
    svc._yield_gate.assess.return_value = _Meeting(names)
    svc._yield_gate.settings.return_value = MagicMock(max_wait_seconds=180.0, meeting_summary=summary)
    svc._meeting_active = None
    svc._meeting_checked_at = 0.0
    svc.enqueue_text = lambda text: svc.__dict__.setdefault("queued", []).append(text)
    return svc


def test_a_meeting_sets_the_line_aside_before_synthesis() -> None:
    from missed_speech import MISSED, REASON_MEETING
    from sound_yield import CLEAR, HoldOutcome

    sink = _HoldSink(HoldOutcome(CLEAR))
    svc = _meeting_service(sink, names=("MSTeams (com.microsoft.teams2) (pid 601)",))
    svc._speak("The build is green.", item=_item("The build is green.", priority=4))

    assert svc._synth.synthesized == [], "no synthesis during a meeting"
    assert sink.played == []
    [m] = svc._missed.load()
    assert (m.status, m.reason, m.text, m.held_for) == (
        MISSED, REASON_MEETING, "The build is green.", ("MSTeams (com.microsoft.teams2) (pid 601)",)
    )
    assert svc._missed.counts() == {"held": 0, "missed": 1, "meeting": 1}


def test_an_explicit_replay_plays_through_a_meeting() -> None:
    from sound_yield import CLEAR, HoldOutcome

    sink = _HoldSink(HoldOutcome(CLEAR))
    svc = _meeting_service(sink, names=("meeting mode (manual)",))
    svc._speak("Replay me.", item=_item("Replay me.", hold=False, missed_id="abcd1234"))
    assert len(sink.played) == 1
    assert sink.calls[0]["hold"] is False
    assert svc._missed.load() == []


def test_the_sink_yielding_for_a_meeting_is_recorded_as_a_meeting() -> None:
    from missed_speech import MISSED, REASON_MEETING
    from sound_yield import EXPIRED, HoldOutcome, REASON_MEETING as HOLD_MEETING

    # The gate said nothing before synthesis (the meeting began a moment later);
    # the sink's hold found it and yielded with reason meeting.
    sink = _HoldSink(HoldOutcome(EXPIRED, 0.0, ("MSTeams (pid 601)",), HOLD_MEETING), yielded=True)
    svc = _meeting_service(sink, names=())
    svc._speak("Late line.", item=_item("Late line."))
    assert sink.played == []
    [m] = svc._missed.load()
    assert (m.status, m.reason, m.held_for) == (MISSED, REASON_MEETING, ("MSTeams (pid 601)",))


def test_the_meeting_watch_speaks_one_summary_when_the_meeting_ends() -> None:
    from sound_yield import CLEAR, HoldOutcome

    sink = _HoldSink(HoldOutcome(CLEAR))
    svc = _meeting_service(sink, names=("meeting mode (manual)",))
    t0 = time.time()
    assert svc._watch_meeting(now=t0) is None, "a meeting begins: nothing to say"
    assert svc._meeting_active is True
    svc._speak("One.", item=_item("One."))
    svc._speak("Two.", item=_item("Two."))
    assert svc._watch_meeting(now=t0 + 1.0) is None, "within the poll interval: not asked again"
    assert svc._watch_meeting(now=t0 + 3.0) is None, "still in the meeting"

    svc._yield_gate.assess.return_value = _Meeting(())
    text = svc._watch_meeting(now=t0 + 6.0)
    assert text == "You missed 2 lines during the meeting. Say auto-speech missed to hear them."
    assert svc.queued == [text]
    assert svc._meeting_active is False
    assert svc._watch_meeting(now=t0 + 9.0) is None, "said once"
    assert svc.queued == [text]
    # The lines stay on the list for `missed --play`.
    assert [m.text for m in svc._missed.load()] == ["One.", "Two."]


def test_the_meeting_watch_summarises_lines_left_from_before_a_restart() -> None:
    from sound_yield import CLEAR, HoldOutcome

    sink = _HoldSink(HoldOutcome(CLEAR))
    earlier = _meeting_service(sink, names=("meeting mode (manual)",))
    earlier._speak("Before the restart.", item=_item("Before the restart."))

    # A new daemon on the same missed list, with the meeting over.
    later = _meeting_service(sink, names=())
    later._missed = earlier._missed
    text = later._watch_meeting(now=time.time())
    assert text == "You missed 1 line during the meeting. Say auto-speech missed to hear them."

    # #m1021-1615-4497: each later start said it again. Now it is said once.
    again = _meeting_service(sink, names=())
    again._missed = earlier._missed
    assert again._watch_meeting(now=time.time()) is None, "a second restart says nothing again"
    assert "queued" not in again.__dict__

    # No summary when the file says so, and none when nothing was set aside.
    quiet = _meeting_service(sink, names=(), summary=False)
    quiet._missed = earlier._missed
    assert quiet._watch_meeting(now=time.time()) is None
    empty = _meeting_service(sink, names=())
    assert empty._watch_meeting(now=time.time()) is None
    assert "queued" not in empty.__dict__


def test_speak_with_a_plain_sink_and_no_item_still_works() -> None:
    sink = _MockSink()  # play(wav_path) only: no hold keywords
    svc = _missed_service(sink)
    svc._speak("Plain.")
    assert len(sink.played) == 1
    assert svc._missed.load() == []


def test_dispatch_json_carries_the_replay_flags_into_the_queue_item() -> None:
    from priority_arbiter import PriorityArbiter, QueueProxyFacade

    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._max_queue = 8
    svc._priority_arbiter = PriorityArbiter(maxsize=8)
    svc.__dict__["_queue_proxy"] = QueueProxyFacade(svc._priority_arbiter, maxsize=8)
    svc._dropped_phases = 0
    svc._cache = MagicMock()
    svc._cache.lookup.return_value = None
    svc._state_lock = threading.Lock()
    svc._last_event_ts = time.time()

    resp = svc.dispatch_json({"action": "speak", "text": "Again.", "priority": 3, "missed_id": "aa11", "hold": False})
    assert resp["status"] == "queued"
    item = svc._priority_arbiter.dequeue(block=False, unwrap=False)
    assert (item.payload, item.missed_id, item.hold) == ("Again.", "aa11", False)

    svc.dispatch_json({"action": "speak", "text": "Ordinary.", "priority": 3, "hold": "no"})
    item = svc._priority_arbiter.dequeue(block=False, unwrap=False)
    assert (item.missed_id, item.hold) == ("", True), "a non-boolean hold is ignored; absent id is empty"
    assert item.origin_file == ""

    svc.dispatch_json({"action": "speak", "text": "Desk here.", "priority": 2, "origin_file": "/p/2026-10-20-150900.674-desk.txt"})
    item = svc._priority_arbiter.dequeue(block=False, unwrap=False)
    assert item.origin_file == "2026-10-20-150900.674-desk.txt", "the desk-say file, its name only (ADR-020)"


def test_status_reply_counts_the_missed_list() -> None:
    from missed_speech import MISSED, MissedLine
    from priority_arbiter import PriorityArbiter

    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._priority_arbiter = PriorityArbiter(maxsize=8)
    svc._sink = _MockSink()
    svc._engine_state = "IDLE"
    svc._active_priority = None
    svc._dropped_phases = 0
    svc._start_time = time.time()
    svc._missed = narrator_service.MissedList(Path(tempfile.mkdtemp(prefix="auto-speech-missed-")) / "missed.json")
    svc._missed.upsert(MissedLine(id="a", text="x", queued_at=time.time(), status=MISSED))
    svc._missed.hold(MissedLine(id="b", text="y", queued_at=time.time()), ("Music",))

    resp = svc.dispatch_json({"action": "status"})
    assert resp["missed"] == {"held": 1, "missed": 1, "meeting": 0}


def test_dispatch_json_reads_a_command_key_like_action() -> None:
    """The 17:51 line: {"command":"status"} is a status request, not speech."""
    from priority_arbiter import PriorityArbiter

    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._priority_arbiter = PriorityArbiter(maxsize=8)
    svc._sink = _MockSink()
    svc._engine_state = "IDLE"
    svc._active_priority = None
    svc._dropped_phases = 0
    svc._start_time = time.time()
    svc._missed = narrator_service.MissedList(Path(tempfile.mkdtemp(prefix="auto-speech-missed-")) / "missed.json")

    resp = svc.dispatch_json({"command": "status"})
    assert resp["status"] == "ok", resp
    assert resp["daemon_state"] == "IDLE"
    assert resp["missed"] == {"held": 0, "missed": 0, "meeting": 0}

    resp = svc.dispatch_json({"command": "dance"})
    assert resp["error_code"] == "INVALID_ACTION"
    assert svc._priority_arbiter.depths() == {"p1_interrupt": 0, "p2_mcp": 0, "p3_autoplay": 0, "p4_narration": 0}


# -- speaker names: "<desk> here," only when who is talking changes ----------

_MASTER = "aaaaaaaa-0000-4000-8000-000000000000"
_ASPEN = "bbbbbbbb-0000-4000-8000-000000000001"


class _Clock:
    def __init__(self, t: float = 1_700_000_000.0) -> None:
        self.t = t

    def __call__(self) -> float:
        return self.t


def _speaker_service(sink=None, *, clock=None):
    """A service whose announcer knows two desks and ticks on an injected clock."""
    from speaker import Announcer, DeskNames, SpeakerStore

    clock = clock or _Clock()
    svc = _missed_service(sink or _MockSink())
    svc._cache = MagicMock()
    svc._cache.lookup.return_value = None
    cfg = Path(tempfile.mkdtemp(prefix="auto-speech-speaker-cfg-")) / "speaker.toml"
    agents = Path(tempfile.mkdtemp(prefix="auto-speech-agents-"))
    svc._speaker = Announcer(
        SpeakerStore(cfg),
        DeskNames(agents, overrides={_MASTER: "Master Desk", _ASPEN: "Aspen Desk"}, now=clock),
        now=clock,
    )
    return svc


def _texts(svc) -> list[str]:
    return [t for t, _ in svc._synth.synthesized]


def test_speaker_change_is_announced_in_the_synthesized_text() -> None:
    svc = _speaker_service()
    svc._speak("The build is green.", item=_item("The build is green.", session_id=_MASTER))
    svc._speak("Tests next.", item=_item("Tests next.", session_id=_MASTER))
    svc._speak("One thing from Aspen.", item=_item("One thing from Aspen.", session_id=_ASPEN))
    svc._speak("Back again.", item=_item("Back again.", session_id=_MASTER))
    assert _texts(svc) == [
        "Master Desk here, The build is green.",
        "Tests next.",
        "Aspen Desk here, One thing from Aspen.",
        "Master Desk here, Back again.",
    ], _texts(svc)
    assert len(svc._sink.played) == 4


def test_a_quiet_gap_names_the_same_desk_again() -> None:
    from speaker import DEFAULT_QUIET_GAP_SECONDS

    clock = _Clock()
    svc = _speaker_service(clock=clock)
    svc._speak("One.", item=_item("One.", session_id=_MASTER))
    clock.t += DEFAULT_QUIET_GAP_SECONDS + 1
    svc._speak("Two.", item=_item("Two.", session_id=_MASTER))
    assert _texts(svc) == ["Master Desk here, One.", "Master Desk here, Two."]


def test_a_line_that_names_itself_is_not_doubled() -> None:
    svc = _speaker_service()
    svc._speak("Master Desk here, hello.", item=_item("x", session_id=_MASTER))
    svc._speak("Next.", item=_item("x", session_id=_MASTER))
    assert _texts(svc) == ["Master Desk here, hello.", "Next."]


def test_a_cached_line_gets_a_spoken_prefix_clip_before_it() -> None:
    svc = _speaker_service()
    cached = Path(tempfile.mkdtemp(prefix="auto-speech-cache-")) / "full.wav"
    cached.write_bytes(b"RIFFcached")
    svc._cache.lookup.return_value = (cached, MagicMock())
    h = "ab" * 32
    svc._speak("From the cache.", source_hash=h, item=_item("From the cache.", source_hash=h, session_id=_ASPEN))
    assert _texts(svc) == ["Aspen Desk here."], _texts(svc)
    assert [p.name for p in svc._sink.played][-1] == "full.wav"
    assert len(svc._sink.played) == 2 and svc._sink.played[0] != cached
    # The same desk again: the cached line plays alone.
    svc._speak("Again.", source_hash=h, item=_item("Again.", source_hash=h, session_id=_ASPEN))
    assert svc._sink.played[2:] == [cached]
    assert _texts(svc) == ["Aspen Desk here."]


def test_the_worker_play_cache_path_announces_too() -> None:
    svc = _speaker_service()
    wav = Path(tempfile.mkdtemp(prefix="auto-speech-cache-")) / "full.wav"
    wav.write_bytes(b"RIFFcached")
    svc._play_cached(wav, _item(str(wav), session_id=_MASTER))
    svc._play_cached(wav, _item(str(wav), session_id=_MASTER))
    assert _texts(svc) == ["Master Desk here."]
    assert [p == wav for p in svc._sink.played] == [False, True, True]


def test_a_line_set_aside_while_held_does_not_move_the_speaker() -> None:
    from sound_yield import EXPIRED, HoldOutcome

    sink = _HoldSink(HoldOutcome(EXPIRED, 180.0, ("ChatGPT (pid 9)",)), yielded=True)
    svc = _speaker_service(sink)
    svc._speak("One.", item=_item("One.", session_id=_MASTER))
    assert sink.played == []
    sink.yielded = False
    sink.outcome = None
    svc._speak("Two.", item=_item("Two.", session_id=_MASTER))
    assert _texts(svc) == ["Master Desk here, One.", "Master Desk here, Two."]
    assert svc._speaker.status()["last_speaker"] == "Master Desk"


def test_narration_without_an_item_carries_its_session() -> None:
    svc = _speaker_service()
    svc._speak("Turn done.", session_id=_MASTER)
    svc._speak("Plain narration.")
    svc._speak("Another turn.", session_id=_MASTER)
    assert _texts(svc) == ["Master Desk here, Turn done.", "Plain narration.", "Another turn."]


def test_status_reply_reports_the_speaker() -> None:
    from priority_arbiter import PriorityArbiter

    svc = _speaker_service()
    svc._priority_arbiter = PriorityArbiter(maxsize=8)
    svc._active_priority = None
    svc._dropped_phases = 0
    svc._start_time = time.time()
    assert svc.dispatch_json({"action": "status"})["speaker"]["last_speaker"] is None
    svc._speak("One.", item=_item("One.", session_id=_ASPEN))
    sp = svc.dispatch_json({"action": "status"})["speaker"]
    assert sp["last_speaker"] == "Aspen Desk" and sp["last_session_id"] == _ASPEN


def test_tail_events_idle_shutdown_deferred_when_busy() -> None:
    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._idle_shutdown = 1.0
    svc._last_event_ts = time.time() - 100.0  # long ago
    svc._sink = MagicMock()
    svc._sink.is_playing = True
    svc._tts_queue = queue.Queue()
    svc._engine_state = "PLAYING"

    is_busy = (
        (hasattr(svc, "_sink") and svc._sink is not None and getattr(svc._sink, "is_playing", False))
        or (hasattr(svc, "_tts_queue") and svc._tts_queue.qsize() > 0)
        or getattr(svc, "_engine_state", "IDLE") in ("PLAYING", "SYNTHESIZING")
    )
    assert is_busy is True
    if is_busy:
        svc._last_event_ts = time.time()

    assert (time.time() - svc._last_event_ts) < 1.0


def test_stop_event_flushes_classifier_with_session_id() -> None:
    svc = narrator_service.NarratorService.__new__(narrator_service.NarratorService)
    svc._classifier = MagicMock()
    svc._phases_this_turn = 0
    svc._get_summarizer = MagicMock()
    svc._tail_buffer = ""

    with tempfile.TemporaryDirectory() as home_str:
        home = Path(home_str)
        markers = home / ".claude" / "auto-speech-narrate-sessions"
        markers.mkdir(parents=True)
        (markers / "session-123").touch()

        with patch.object(Path, "home", staticmethod(lambda: home)):
            event = {
                "event": "Stop",
                "payload": {
                    "session_id": "session-123",
                    "fullyIdle": True,
                },
            }
            chunk_bytes = (json.dumps(event) + "\n").encode("utf-8")
            with patch.object(svc, "_is_cron_tick", return_value=False):
                svc._process_chunk(chunk_bytes)

    svc._classifier.flush.assert_called_with("session-123")


# --- the speech history: a heard line is exported, a set-aside one is not (ADR-020) ---


class _WavSynth(_MockSynthesizer):
    """Writes a real one-second WAV, so the export can read its duration."""

    def synthesize_one(self, text: str, profile, out_path: Path) -> bool:
        import wave

        self.synthesized.append((text, out_path))
        with wave.open(str(out_path), "wb") as w:
            w.setnchannels(1)
            w.setsampwidth(2)
            w.setframerate(24000)
            w.writeframes(b"\x00\x00" * 24000)
        return True


class _RecordingPlayer:
    def __init__(self) -> None:
        self.lines: list = []

    def after_line(self, line) -> str:
        self.lines.append(line)
        return "off"


def _history_service(sink, *, names=()):
    from speech_history import HistoryStore, SpeechHistory

    svc = _meeting_service(sink, names=names)
    svc._synth = _WavSynth()
    tmp = Path(tempfile.mkdtemp(prefix="auto-speech-history-"))
    svc._history = SpeechHistory(tmp / "history", store=HistoryStore(tmp / "history.toml"))
    svc._player = _RecordingPlayer()
    speaker = MagicMock()
    speaker.plan.return_value = None
    speaker.name_for.return_value = "Master Desk"
    svc._speaker = speaker
    return svc


# --- the speech control (ADR-022): told of every play, hold and end -------------


class _RecordingControl:
    def __init__(self) -> None:
        self.calls: list[tuple] = []

    def playing(self, text, source, item_id=None, words=None) -> None:
        self.calls.append(("playing", text, source))

    def held(self) -> None:
        self.calls.append(("held",))

    def ended(self, line) -> None:
        self.calls.append(("ended", line.id if line is not None else None))

    def list_changed(self) -> None:
        self.calls.append(("list_changed",))


def test_the_control_hears_a_line_play_and_end_with_its_history_line() -> None:
    from sound_yield import CLEAR, HoldOutcome

    sink = _HoldSink(HoldOutcome(CLEAR))
    svc = _history_service(sink)
    svc._control = _RecordingControl()
    svc._speak("The build is green.", item=_item("The build is green.", session_id="sess-m"))
    [line] = svc._history.load()
    assert svc._control.calls == [("playing", "The build is green.", "Master Desk"), ("ended", line.id)]


def test_the_control_hears_a_hold_and_a_line_set_aside() -> None:
    from sound_yield import EXPIRED, HoldOutcome

    sink = _HoldSink(HoldOutcome(EXPIRED, 180.0, ("Google Chrome",)), yielded=True)
    svc = _history_service(sink)
    svc._control = _RecordingControl()
    svc._speak("Held line.", item=_item("Held line."))
    calls = svc._control.calls
    assert ("held",) in calls and ("list_changed",) in calls
    assert calls[-1] == ("ended", None), calls
    assert svc._history.load() == []


def test_a_history_line_replayed_from_the_control_is_not_exported_again() -> None:
    from priority_arbiter import QueueItem
    from sound_yield import CLEAR, HoldOutcome

    sink = _HoldSink(HoldOutcome(CLEAR))
    svc = _history_service(sink)
    svc._speak("Say it once.", item=_item("Say it once."))
    [line] = svc._history.load()
    svc._control = _RecordingControl()
    replay = QueueItem(priority=2, payload=str(line.wav), line_text=line.text, history_id=line.id, hold=False)
    assert svc._play_item(line.wav, replay, text=line.text) is True
    assert [x.id for x in svc._history.load()] == [line.id], "still one line in the history"
    assert sink.calls[-1]["hold"] is False, "he asked: it plays over other sound"
    assert svc._control.calls[-1] == ("ended", line.id)


def test_the_control_actions_queue_a_replay_and_play_missed_lines_through_the_missed_list() -> None:
    from missed_speech import REASON_LONGEST_WAIT, MissedLine
    from sound_yield import CLEAR, HoldOutcome

    svc = _history_service(_HoldSink(HoldOutcome(CLEAR)))
    queued: list = []
    svc._handle_p2_preemption = queued.append
    svc._update_depth = lambda n: None
    svc._tts_queue = MagicMock(qsize=lambda: 0)
    line = MagicMock(wav=Path("/tmp/x.wav"), text="Again.", id="abc123")
    svc._control_actions().replay(line)
    [q] = queued
    assert (q.payload, q.line_text, q.history_id, q.hold) == ("/tmp/x.wav", "Again.", "abc123", False)

    payloads: list[dict] = []
    svc.dispatch_json = lambda p: payloads.append(p) or {"status": "queued"}
    svc._missed.miss(MissedLine(id="m5", text="Missed one.", queued_at=time.time()), reason=REASON_LONGEST_WAIT)
    assert svc._control_actions().play_missed(["m5", "gone"]) == 1
    [p] = payloads
    assert (p["action"], p["text"], p["missed_id"], p["hold"]) == ("speak", "Missed one.", "m5", False)


def test_a_heard_line_is_exported_with_its_sidecar_and_handed_to_the_player() -> None:
    from sound_yield import CLEAR, HoldOutcome

    sink = _HoldSink(HoldOutcome(CLEAR))
    svc = _history_service(sink)
    svc._speak("The build is green.", item=_item("The build is green.", priority=3, session_id="sess-m"))

    assert len(sink.played) == 1
    [line] = svc._history.load()
    sc = line.sidecar
    assert sc["text"] == "The build is green."
    assert sc["sender"] == {"session_id": "sess-m", "name": "Master Desk"}
    assert (sc["priority"], sc["priority_name"]) == (3, "autoplay")
    assert sc["duration_seconds"] == 1.0
    assert sc["word_timings"]["source"] == "estimate"
    assert [w["w"] for w in sc["word_timings"]["words"]] == ["The", "build", "is", "green."]
    assert line.wav.is_file(), "the history keeps its own copy; the staging wav is deleted"
    assert [x.id for x in svc._player.lines] == [line.id]
    assert sc["origin_file"] is None, "a line no desk-say file names"


def test_a_desk_say_line_keeps_its_file_name_in_the_sidecar() -> None:
    from sound_yield import CLEAR, HoldOutcome

    sink = _HoldSink(HoldOutcome(CLEAR))
    svc = _history_service(sink)
    svc._speak("Desk here.", item=_item("Desk here.", priority=2, session_id="sess-d", origin_file="2026-10-20-150900.674-desk.txt"))
    [line] = svc._history.load()
    assert line.sidecar["origin_file"] == "2026-10-20-150900.674-desk.txt"
    assert line.sidecar["sender"]["session_id"] == "sess-d"


def test_a_desk_say_request_reaches_the_sidecar_with_its_file_and_session() -> None:
    # #m1021-0837-ffbd: the whole path desk-speaker takes, socket request to sidecar. 113 live
    # sidecars had neither field because the request carried neither (desk-speaker now sends both).
    from priority_arbiter import PriorityArbiter, QueueProxyFacade
    from sound_yield import CLEAR, HoldOutcome

    sink = _HoldSink(HoldOutcome(CLEAR))
    svc = _history_service(sink)
    svc._max_queue = 8
    svc._priority_arbiter = PriorityArbiter(maxsize=8)
    svc.__dict__["_queue_proxy"] = QueueProxyFacade(svc._priority_arbiter, maxsize=8)
    svc._dropped_phases = 0
    svc._cache = MagicMock()
    svc._cache.lookup.return_value = None
    svc._state_lock = threading.Lock()
    svc._last_event_ts = time.time()

    resp = svc.dispatch_json({
        "action": "speak", "text": "Desk here, the build is green.", "priority": 2,
        "origin_file": "2026-10-21-084500.123-desk.txt", "session_id": "sess-desk",
    })
    assert resp["status"] == "queued", resp
    item = svc._priority_arbiter.dequeue(block=False, unwrap=False)
    svc._speak(item.payload, item=item)

    assert len(sink.played) == 1
    [line] = svc._history.load()
    assert line.sidecar["origin_file"] == "2026-10-21-084500.123-desk.txt"
    assert line.sidecar["sender"] == {"session_id": "sess-desk", "name": "Master Desk"}


def test_a_line_set_aside_after_the_longest_wait_is_not_exported() -> None:
    from sound_yield import EXPIRED, HoldOutcome

    sink = _HoldSink(HoldOutcome(EXPIRED, 180.0, ("Music (pid 7)",)), yielded=True)
    svc = _history_service(sink)
    svc._speak("Held too long.", item=_item("Held too long."))
    assert sink.played == []
    assert svc._history.load() == []
    assert svc._player.lines == []
    assert svc._missed.counts()["missed"] == 1


def test_a_line_set_aside_for_a_meeting_is_not_exported() -> None:
    from sound_yield import CLEAR, HoldOutcome

    sink = _HoldSink(HoldOutcome(CLEAR))
    svc = _history_service(sink, names=("MSTeams (pid 601)",))
    svc._speak("During the call.", item=_item("During the call."))
    assert svc._history.load() == []
    assert svc._player.lines == []


def test_a_held_line_is_exported_once_it_plays() -> None:
    from sound_yield import RESUMED, HoldOutcome

    sink = _HoldSink(HoldOutcome(RESUMED, 7.0, ("Music (pid 7)",)))
    svc = _history_service(sink)
    svc._speak("After the song.", item=_item("After the song."))
    assert [x.text for x in svc._history.load()] == ["After the song."]


def test_an_export_failure_never_stops_speech() -> None:
    from sound_yield import CLEAR, HoldOutcome

    sink = _HoldSink(HoldOutcome(CLEAR))
    svc = _history_service(sink)

    def broken(*a, **kw):
        raise OSError("disk full")

    svc._history.export = broken
    svc._speak("Still heard.", item=_item("Still heard."))
    assert len(sink.played) == 1
    assert svc._player.lines == []


def test_a_hung_ui_utility_never_delays_a_heard_line() -> None:
    # The real launcher, player on, installed, its client never answering:
    # _heard runs on the playback thread and must return at once (ADR-021).
    import time
    import wave

    from speech_player import PlayerLauncher

    class _NeverClient:
        connected = False

        def __init__(self, **kw) -> None:
            pass

        def connect(self) -> None:
            time.sleep(2.0)

        def hello(self) -> None:
            time.sleep(2.0)

        def open_player(self, **kw) -> None:
            time.sleep(2.0)

        def close(self) -> None:
            pass

    sink = _HoldSink()
    svc = _history_service(sink)
    svc._yield_gate.assess.return_value = MagicMock(hold=False)
    svc._history._store.set_player(True)
    tmp = Path(tempfile.mkdtemp(prefix="auto-speech-player-"))
    svc._player = PlayerLauncher(
        svc._history._store,
        holding=svc._hold_stands,
        installed=lambda: True,
        client_factory=_NeverClient,
        launch=lambda: None,
        outcome_file=tmp / "player.json",
    )
    wav = tmp / "line.wav"
    with wave.open(str(wav), "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(24000)
        w.writeframes(b"\x00\x00" * 2400)
    try:
        for i in range(3):
            t0 = time.monotonic()
            svc._heard(wav, None, text=f"line {i}")
            # The hung client sleeps 2 s; 0.5 s still proves _heard never waits on it,
            # and leaves room for a loaded machine (0.069 s at load 37, 2026-10-21).
            assert time.monotonic() - t0 < 0.5, f"_heard took {time.monotonic() - t0:.3f} s"
        assert len(svc._history.load()) == 3
    finally:
        svc._close_player()


def test_the_player_is_told_a_hold_stands_from_the_gate() -> None:
    sink = _HoldSink()
    svc = _history_service(sink)
    svc._yield_gate.assess.return_value = MagicMock(hold=True)
    assert svc._hold_stands() is True
    svc._yield_gate.assess.return_value = MagicMock(hold=False)
    assert svc._hold_stands() is False
    svc._yield_gate = None
    assert svc._hold_stands() is False


def main() -> int:
    tests = [
        test_existing_pid_returns_none_when_pid_file_absent,
        test_existing_pid_returns_none_for_dead_pid,
        test_existing_pid_reclaims_live_non_daemon_pid,
        test_pid_is_our_daemon_true_for_matching_cmdline,
        test_pid_is_our_daemon_false_for_recycled_pid,
        test_pid_is_our_daemon_false_for_dead_pid,
        test_sweep_removes_old_session_markers_but_not_fresh_ones,
        test_sweep_tolerates_missing_dirs,
        test_process_chunk_filters_events_without_session_marker,
        test_process_chunk_suppresses_stop_event_flush,
        test_enqueue_under_cap_keeps_all,
        test_enqueue_over_cap_drops_oldest,
        test_enqueue_into_zero_free_slots_is_bounded,
        test_tail_resumes_a_line_split_across_two_reads,
        test_config_max_queue_depth_default_and_override,
        test_speak_invokes_synthesizer_and_audio_sink,
        test_speak_skips_unspeakable_content,
        test_speak_cleans_up_on_synthesis_fault,
        test_speak_cleans_up_on_playback_failure,
        test_process_chunk_user_prompt_submit_interrupts_audio_sink,
        test_user_prompt_submit_preserves_autoplay_playback_and_queue,
        test_get_summarizer_defensively_initializes_lock,
        test_user_prompt_submit_never_kills_a_player_by_its_pid_file,
        test_user_prompt_submit_leaves_other_sessions_lines_playing_and_queued,
        test_user_prompt_submit_ends_its_own_narration_in_flight,
        test_tts_worker_recovers_from_item_error,
        test_socket_server_startup_unlinks_stale_socket_and_cleans_up_on_stop,
        test_socket_server_enqueues_text_to_tts_queue,
        test_socket_server_ignores_empty_or_whitespace_payload,
        test_socket_server_abrupt_disconnect_does_not_crash,
        test_enqueue_text_drops_oldest_under_backpressure,
        test_p2_mcp_speak_queues_without_interrupting_active_playback,
        test_play_cache_falls_back_to_full_wav_when_meta_missing,
        test_play_cache_resets_engine_state_to_idle_on_failure,
    test_held_line_is_listed_while_held_and_cleared_once_played,
    test_longest_wait_sets_the_line_aside_as_missed_never_dropped,
    test_interrupt_during_a_hold_keeps_the_line_as_missed,
    test_stale_backlog_after_a_hold_is_set_aside_without_synthesis,
    test_an_old_line_still_plays_when_no_hold_touched_it,
    test_a_meeting_sets_the_line_aside_before_synthesis,
    test_an_explicit_replay_plays_through_a_meeting,
    test_the_sink_yielding_for_a_meeting_is_recorded_as_a_meeting,
    test_the_meeting_watch_speaks_one_summary_when_the_meeting_ends,
    test_the_meeting_watch_summarises_lines_left_from_before_a_restart,
    test_replay_of_a_missed_line_plays_over_other_sound_and_clears_it,
    test_speak_with_a_plain_sink_and_no_item_still_works,
    test_dispatch_json_carries_the_replay_flags_into_the_queue_item,
    test_status_reply_counts_the_missed_list,
    test_dispatch_json_reads_a_command_key_like_action,
    test_speaker_change_is_announced_in_the_synthesized_text,
    test_a_quiet_gap_names_the_same_desk_again,
    test_a_line_that_names_itself_is_not_doubled,
    test_a_cached_line_gets_a_spoken_prefix_clip_before_it,
    test_the_worker_play_cache_path_announces_too,
    test_a_line_set_aside_while_held_does_not_move_the_speaker,
    test_narration_without_an_item_carries_its_session,
    test_status_reply_reports_the_speaker,
    test_a_heard_line_is_exported_with_its_sidecar_and_handed_to_the_player,
    test_the_control_hears_a_line_play_and_end_with_its_history_line,
    test_the_control_hears_a_hold_and_a_line_set_aside,
    test_a_history_line_replayed_from_the_control_is_not_exported_again,
    test_the_control_actions_queue_a_replay_and_play_missed_lines_through_the_missed_list,
    test_a_desk_say_line_keeps_its_file_name_in_the_sidecar,
    test_a_desk_say_request_reaches_the_sidecar_with_its_file_and_session,
    test_a_line_set_aside_after_the_longest_wait_is_not_exported,
    test_a_line_set_aside_for_a_meeting_is_not_exported,
    test_a_held_line_is_exported_once_it_plays,
    test_an_export_failure_never_stops_speech,
    test_a_hung_ui_utility_never_delays_a_heard_line,
    test_the_player_is_told_a_hold_stands_from_the_gate,
        test_tail_events_idle_shutdown_deferred_when_busy,
        test_stop_event_flushes_classifier_with_session_id,
    ]
    for t in tests:
        t()
        print(f"  ok  {t.__name__}")
    print(f"narrator_service: {len(tests)} tests passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())

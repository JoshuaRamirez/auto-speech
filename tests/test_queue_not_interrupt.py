"""2026-12-01 11:52, his words: "your audio things via autospeech aren't
queuing, they're interrupting ... also the audio is ending early".

Regression tests for every cause found (docs/2026-12-01-queuing-and-early-end-rca.md):

  1. A reply said in several clips is never split by another line, whatever
     its band (a P2 line used to land between clip 2 and clip 3 of another
     session's P3 reply).
  2. Lines from many callers and bands play one after another, never two
     at once, none dropped, each reply's clips in their own order.
"""

from __future__ import annotations

import isolation  # noqa: F401,E402,I001  -- before any auto-speech module: private stores only (#m1030-1241-6e0a)
import sys
import threading
import time
from pathlib import Path

SRC = Path(__file__).resolve().parents[1] / "plugin" / "scripts" / "python"
if str(SRC) not in sys.path:
    sys.path.insert(0, str(SRC))

from quiet_audio import ensure_quiet  # noqa: E402

ensure_quiet()

from priority_arbiter import Priority, PriorityArbiter, QueueItem, reply_group  # noqa: E402


def _line(line_id: str, session: str, priority: int = Priority.AUTOPLAY) -> QueueItem:
    return QueueItem(priority=priority, payload=f"words of {line_id}", session_id=session, line_id=line_id)


def _drain(arb: PriorityArbiter) -> list[str]:
    out = []
    while arb.total_depth():
        out.append(arb.dequeue(block=False, unwrap=False).line_id)
    return out


# -- 1. a reply in clips is never split -------------------------------------


def test_reply_group_strips_only_the_clip_suffix_and_keeps_the_session() -> None:
    assert reply_group(_line("turn-abc", "s1")) == reply_group(_line("turn-abc-c2", "s1"))
    assert reply_group(_line("turn-abc-c12", "s1")) == reply_group(_line("turn-abc", "s1"))
    assert reply_group(_line("turn-abc", "s1")) != reply_group(_line("turn-abc", "s2"))
    assert reply_group(_line("turn-abc", "s1")) != reply_group(_line("turn-abd", "s1"))
    assert reply_group(QueueItem(payload="no id")) == ""
    assert reply_group("raw text") == ""


def test_a_p2_line_waits_until_the_reply_in_hand_is_said_in_full() -> None:
    arb = PriorityArbiter()
    for i in range(1, 5):
        arb.enqueue(_line("turn-a" if i == 1 else f"turn-a-c{i}", "s1"))
    assert arb.dequeue(block=False, unwrap=False).line_id == "turn-a"   # clip 1 is playing
    arb.enqueue(_line("client-x", "s2", Priority.EXPLICIT_MCP))         # another desk speaks now
    assert _drain(arb) == ["turn-a-c2", "turn-a-c3", "turn-a-c4", "client-x"]


def test_clips_queued_after_another_sessions_line_still_follow_their_reply() -> None:
    """The desk queues a reply's clips one speak call at a time; another
    session's line can arrive between two of those calls."""
    arb = PriorityArbiter()
    arb.enqueue(_line("turn-a", "s1"))
    arb.enqueue(_line("turn-b", "s2"))       # arrived between the desk's two calls
    arb.enqueue(_line("turn-a-c2", "s1"))
    assert _drain(arb) == ["turn-a", "turn-a-c2", "turn-b"]


def test_waiting_shows_the_order_dequeue_will_use() -> None:
    arb = PriorityArbiter()
    arb.enqueue(_line("turn-a", "s1"))
    arb.enqueue(_line("turn-a-c2", "s1"))
    arb.dequeue(block=False)
    arb.enqueue(_line("client-x", "s2", Priority.EXPLICIT_MCP))
    assert [q.line_id for q in arb.waiting()] == ["turn-a-c2", "client-x"]
    assert [q.line_id for q in arb.play_order()] == ["turn-a-c2", "client-x"]


def test_a_barge_in_still_comes_first() -> None:
    arb = PriorityArbiter()
    arb.enqueue(_line("turn-a", "s1"))
    arb.enqueue(_line("turn-a-c2", "s1"))
    arb.dequeue(block=False)
    arb.enqueue(_line("stop-now", "s9", Priority.USER_INTERRUPT))
    assert _drain(arb) == ["stop-now", "turn-a-c2"]


def test_lines_without_clips_keep_priority_then_first_in_first_out() -> None:
    arb = PriorityArbiter()
    arb.enqueue(_line("p3-one", "s1"))
    arb.enqueue(_line("p3-two", "s2"))
    arb.dequeue(block=False)
    arb.enqueue(_line("p2-one", "s3", Priority.EXPLICIT_MCP))
    arb.enqueue(_line("p4-one", "s4", Priority.TOOL_NARRATION))
    arb.enqueue(_line("p3-three", "s1"))
    assert _drain(arb) == ["p2-one", "p3-two", "p3-three", "p4-one"]


# -- 2. many callers at once: one after another, each in whole ---------------


def test_concurrent_p2_p3_p4_submissions_play_one_at_a_time_each_whole() -> None:
    """Six threads queue lines in three bands while a worker plays them; a
    play is never started while another is in flight, and every line ends
    by itself (nothing cuts it)."""
    arb = PriorityArbiter()
    playing = threading.Lock()
    overlaps: list[str] = []
    played: list[str] = []
    total = 6 * 5

    def caller(n: int, priority: int) -> None:
        for i in range(5):
            line_id = f"s{n}-l{i}" if i == 0 else f"s{n}-l0-c{i + 1}"
            arb.enqueue(_line(line_id, f"s{n}", priority))
            time.sleep(0.001)

    def worker() -> None:
        while len(played) < total:
            item = arb.dequeue(timeout=5, unwrap=False)
            if not playing.acquire(blocking=False):
                overlaps.append(item.line_id)
                continue
            try:
                time.sleep(0.002)   # the play: nothing else may start meanwhile
                played.append(item.line_id)
            finally:
                playing.release()

    w = threading.Thread(target=worker)
    w.start()
    callers = [threading.Thread(target=caller, args=(n, (Priority.EXPLICIT_MCP, Priority.AUTOPLAY, Priority.TOOL_NARRATION)[n % 3]))
               for n in range(6)]
    for t in callers:
        t.start()
    for t in callers:
        t.join()
    w.join(timeout=10)
    assert not overlaps
    assert len(played) == total and len(set(played)) == total   # every line once, none dropped
    # every reply's clips play in their own order
    for n in range(6):
        mine = [p for p in played if p.startswith(f"s{n}-")]
        assert mine == [f"s{n}-l0"] + [f"s{n}-l0-c{i}" for i in range(2, 6)]


# -- 3. the narrator stays up under launchd -----------------------------------


def test_the_launchd_narrator_never_exits_for_being_idle() -> None:
    import os
    from unittest import mock

    import narrator_service

    with mock.patch.dict(os.environ, {"XPC_SERVICE_NAME": "dev.auto-speech.narrator", "AUTO_SPEECH_LAUNCHD_LABEL": ""}):
        os.environ.pop("AUTO_SPEECH_LAUNCHD_LABEL")
        assert narrator_service._kept_alive_by_launchd() is True
    with mock.patch.dict(os.environ, {"XPC_SERVICE_NAME": "application.com.googlecode.iterm2.1"}):
        assert narrator_service._kept_alive_by_launchd() is False
    with mock.patch.dict(os.environ, {"XPC_SERVICE_NAME": "dev.test.narrator", "AUTO_SPEECH_LAUNCHD_LABEL": "dev.test.narrator"}):
        assert narrator_service._kept_alive_by_launchd() is True


# -- 4. a line sent while the narrator restarts waits for it, once -------------


def test_a_speak_sent_during_a_restart_waits_for_the_narrator_and_is_sent_once() -> None:
    import json
    import socket as socketmod
    import tempfile

    from daemon_client import DaemonClient

    short_dir = tempfile.mkdtemp(prefix="as-", dir="/tmp")   # AF_UNIX paths are short
    sock_path = Path(short_dir) / "d.sock"
    received: list[dict] = []

    def narrator_comes_up_late() -> None:
        time.sleep(0.6)   # launchd's restart: no socket for a while
        srv = socketmod.socket(socketmod.AF_UNIX, socketmod.SOCK_STREAM)
        srv.bind(str(sock_path))
        srv.listen(4)
        srv.settimeout(5)
        conn, _ = srv.accept()
        data = b""
        while b"\n" not in data:
            data += conn.recv(4096)
        received.append(json.loads(data.split(b"\n")[0]))
        conn.sendall(b'{"status": "queued", "queue_depth": 1}\n')
        conn.close()
        srv.close()

    t = threading.Thread(target=narrator_comes_up_late)
    t.start()
    client = DaemonClient(socket_path=sock_path, connect_wait=5.0)
    client.ensure_daemon_running = lambda: False   # the test's narrator starts itself
    resp = client.speak("A line.", line_id="turn-r", session_id="s1", priority=Priority.AUTOPLAY)
    t.join(timeout=5)
    sock_path.unlink(missing_ok=True)
    Path(short_dir).rmdir()
    assert resp.status == "queued"
    assert len(received) == 1
    assert received[0]["line_id"] == "turn-r" and received[0]["priority"] == int(Priority.AUTOPLAY)


def test_a_probe_does_not_wait(tmp_path) -> None:
    from daemon_client import DaemonClient

    client = DaemonClient(socket_path=tmp_path / "none.sock", max_retries=0)
    client.ensure_daemon_running = lambda: False
    start = time.monotonic()
    try:
        client.status()
    except ConnectionError:
        pass
    assert time.monotonic() - start < 1.0


def test_a_line_with_an_id_never_falls_back_to_the_raw_text_path(tmp_path) -> None:
    from unittest import mock

    import speak

    with mock.patch.object(speak.DaemonClient, "speak", side_effect=ConnectionError("down")), \
            mock.patch("socket.socket") as raw:
        rc = speak.send_speech_request("Words.", socket_path=tmp_path / "x.sock", line_id="turn-z", priority=3)
    assert rc == 1
    raw.assert_not_called()


# -- 5. a player killed from outside is a cut line, not a heard one ------------


def test_a_player_killed_by_an_outside_signal_is_marked_cut(tmp_path) -> None:
    import signal
    import wave
    from unittest import mock

    from native_audio_sink import NativeAudioSink

    wav = tmp_path / "a.wav"
    with wave.open(str(wav), "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(24000)
        w.writeframes(b"\x00\x00" * 2400)
    for code, outside in ((-signal.SIGTERM, True), (0, False)):
        proc = mock.MagicMock()
        proc.communicate.return_value = (b"", b"")
        proc.returncode = code
        proc.poll.return_value = code
        sink = NativeAudioSink(sound_yield=False, mpv_path=sys.executable)  # any real program: Popen is mocked
        sink.stall_seconds = 0
        with mock.patch("subprocess.Popen", return_value=proc):
            sink.play(wav)
        assert sink.last_cut_from_outside is outside


def test_our_own_interrupt_is_not_an_outside_cut(tmp_path) -> None:
    import signal
    import wave
    from unittest import mock

    from native_audio_sink import NativeAudioSink

    wav = tmp_path / "a.wav"
    with wave.open(str(wav), "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(24000)
        w.writeframes(b"\x00\x00" * 2400)
    sink = NativeAudioSink(sound_yield=False, mpv_path=sys.executable)  # any real program: Popen is mocked
    sink.stall_seconds = 0
    proc = mock.MagicMock()
    proc.returncode = -signal.SIGTERM
    proc.poll.return_value = None

    def communicate(timeout=None):
        sink._interrupted = True   # interrupt() set this before it signalled mpv
        return (b"", b"")

    proc.communicate.side_effect = communicate
    with mock.patch("subprocess.Popen", return_value=proc):
        sink.play(wav)
    assert sink.last_cut_from_outside is False


# -- 6. synthesis is whole: a longer text makes a longer clip, ending in quiet --


def test_say_renders_the_whole_text_and_ends_in_quiet(tmp_path) -> None:
    import array
    import shutil
    import wave

    import unittest

    if sys.platform != "darwin" or shutil.which("say") is None:
        raise unittest.SkipTest("macOS say not available")
    from apple_say_engine import AppleSayEngine

    eng = AppleSayEngine()
    short = "One two three four five six."
    long = " ".join([short] * 4)

    def render(text: str, name: str) -> tuple[float, float]:
        out = tmp_path / name
        eng.synthesize(text, None, out)
        with wave.open(str(out)) as w:
            rate = w.getframerate()
            samples = array.array("h", w.readframes(w.getnframes()))
        end = len(samples)
        win = rate // 100
        quiet = 0
        while end - win > 0 and max(abs(x) for x in samples[end - win:end]) < 300:
            end -= win
            quiet += 10
        return len(samples) / rate, quiet

    short_s, short_quiet = render(short, "short.wav")
    long_s, long_quiet = render(long, "long.wav")
    assert long_s > 3.2 * short_s, (short_s, long_s)   # every word of the long text is in its clip
    assert short_quiet >= 10 and long_quiet >= 10       # the clip ends after the speech does, not inside a word


def main() -> int:
    """tests/run_all.sh runs each file as a script: every test here, each with
    a private folder where it asks for one (pytest's tmp_path)."""
    import inspect
    import tempfile
    import unittest

    tests = [f for name, f in sorted(globals().items()) if name.startswith("test_") and callable(f)]
    for t in tests:
        try:
            if "tmp_path" in inspect.signature(t).parameters:
                with tempfile.TemporaryDirectory() as d:
                    t(Path(d))
            else:
                t()
            print(f"  ok  {t.__name__}")
        except unittest.SkipTest as why:
            print(f"  skip {t.__name__}: {why}")
    print(f"queue_not_interrupt: {len(tests)} tests passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())

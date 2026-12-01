"""CLI entry for auto-speech (Thin Client).

Reads audio-friendly text from stdin and forwards it to the auto-speech daemon
via UNIX domain socket (/tmp/auto-speech-daemon.sock).
"""

from __future__ import annotations

import argparse
import os
import socket
import sys
import time
from pathlib import Path
from typing import Any

from daemon_client import DEFAULT_SOCKET_PATH, DaemonClient, DaemonResponse, Priority, autostart_allowed  # noqa: F401


def get_socket_path() -> Path:
    """Resolve UNIX domain socket path with environment variable override."""
    return Path(os.environ.get("AUTO_SPEECH_DAEMON_SOCK", str(DEFAULT_SOCKET_PATH)))


def send_speech_request(
    text: str,
    socket_path: Path | str | None = None,
    timeout: float = 5.0,
    source_hash: str | None = None,
    session_id: str | None = None,
    priority: int = Priority.EXPLICIT_MCP,
    line_id: str | None = None,
) -> int:
    """Transmit text payload to the daemon socket.

    Returns:
        0 on success or if input is empty/whitespace-only.
        1 on socket connection/communication failure.
    """
    if not text.strip():
        return 0

    if socket_path is None:
        socket_path = get_socket_path()

    # If source_hash or session_id is specified, attempt structured Wire 1 JSON via DaemonClient
    if source_hash is not None or session_id is not None or priority != Priority.EXPLICIT_MCP or line_id:
        try:
            client = DaemonClient(socket_path=socket_path, timeout=timeout)
            client_kwargs: dict[str, Any] = {
                "source_hash": source_hash,
                "priority": priority,
            }
            if session_id is not None:
                client_kwargs["session_id"] = session_id
            if line_id:
                client_kwargs["line_id"] = line_id   # one id, one play: a retry never queues it twice (ADR-025)
            resp = client.speak(text, **client_kwargs)
            if resp.status in ("ok", "queued"):
                return 0
        except Exception:
            pass
        if line_id:
            # The raw-text path below has no id, band or session: the line would
            # play as tool narration, and twice if the first try reached the
            # narrator. A line with an id is reported failed instead.
            print(f"Error: auto-speech daemon at {socket_path} did not take line {line_id}", file=sys.stderr)
            return 1

    if not Path(socket_path).is_socket():
        start_script = Path(__file__).resolve().parents[1] / "shell" / "narrator_service_start.sh"
        if autostart_allowed() and start_script.is_file():
            try:
                import subprocess

                subprocess.run(
                    ["bash", str(start_script)],
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.DEVNULL,
                    check=False,
                )
                for _ in range(25):
                    if Path(socket_path).is_socket():
                        break
                    time.sleep(0.04)
            except Exception:
                pass

    max_attempts = 5
    retry_delay = 0.02

    for attempt in range(max_attempts):
        sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        try:
            sock.settimeout(timeout)
            sock.connect(str(socket_path))
            sock.sendall(text.encode("utf-8"))
            try:
                sock.shutdown(socket.SHUT_WR)
            except OSError:
                pass
            return 0
        except FileNotFoundError:
            print(f"Error: cannot connect to auto-speech daemon at {socket_path}", file=sys.stderr)
            return 1
        except (ConnectionRefusedError, ConnectionResetError):
            if attempt < max_attempts - 1:
                time.sleep(retry_delay * (attempt + 1))
                continue
            print(f"Error: cannot connect to auto-speech daemon at {socket_path}", file=sys.stderr)
            return 1
        except (socket.timeout, OSError) as exc:
            print(
                f"Error: cannot connect to auto-speech daemon at {socket_path}: {exc}", file=sys.stderr
            )
            return 1
        finally:
            sock.close()

    return 1


def main(
    argv: list[str] | None = None,
    *,
    client: DaemonClient | None = None,
    sink: Any | None = None,
) -> int:
    p = argparse.ArgumentParser(description="Speak an audio-friendly transcript via daemon.")
    p.add_argument("--ordinal", type=int, default=1, help="1-indexed N-from-end (logging only)")
    p.add_argument(
        "--keep-artifacts", action="store_true", help="preserve tmpdir (compatibility flag)"
    )
    p.add_argument(
        "--source-hash",
        type=str,
        default=None,
        help="64-hex-char SHA-256 hash (compatibility flag)",
    )
    p.add_argument(
        "--socket-path",
        type=str,
        default=None,
        help="override UNIX domain socket path to auto-speech daemon",
    )
    p.add_argument(
        "--session-id",
        type=str,
        default=None,
        help="session ID for tracking speech events",
    )
    p.add_argument(
        "--priority",
        type=int,
        default=int(Priority.EXPLICIT_MCP),
        help="queue priority (1=DIRECT_OVERRIDE, 2=EXPLICIT_MCP, 3=AUTOPLAY)",
    )
    args = p.parse_args(argv)
    if args.session_id is None:
        # Every line carries its session so the daemon can name the desk
        # only when the speaker changes (ADR-016).
        args.session_id = os.environ.get("CLAUDE_CODE_SESSION_ID") or os.environ.get("CLAUDE_SESSION_ID") or None

    if args.source_hash is not None:
        sh = args.source_hash.strip().lower()
        if len(sh) != 64 or any(c not in "0123456789abcdef" for c in sh):
            print(
                f"speak: --source-hash must be 64 hex chars, got {args.source_hash!r}",
                file=sys.stderr,
            )
            return 2
        args.source_hash = sh

    transcript_text = sys.stdin.read()
    if not transcript_text.strip():
        if args.source_hash:
            cache_root = Path(__file__).resolve().parents[3] / "config" / "cache"
            cache_wav = cache_root / args.source_hash[:16] / "full.wav"
            if cache_wav.is_file():
                if sink is not None:
                    try:
                        sink.play(cache_wav)
                        return 0
                    except Exception as exc:
                        print(f"speak: cached playback failed: {exc}", file=sys.stderr)
                        return 1
                cache_kwargs: dict[str, Any] = {}
                if args.session_id is not None:
                    cache_kwargs["session_id"] = args.session_id
                if args.priority != int(Priority.EXPLICIT_MCP):
                    cache_kwargs["priority"] = args.priority

                if client is not None:
                    try:
                        resp = client.play_cache(args.source_hash, **cache_kwargs)
                        if resp.status in ("ok", "queued"):
                            return 0
                        return 1
                    except Exception as exc:
                        print(f"speak: cached playback failed: {exc}", file=sys.stderr)
                        return 1
                else:
                    # Do not spawn rogue NativeAudioSink bypassing daemon; route through DaemonClient
                    try:
                        c = DaemonClient(socket_path=args.socket_path)
                        c.ensure_daemon_running()
                        resp = c.play_cache(args.source_hash, **cache_kwargs)
                        if resp.status in ("ok", "queued"):
                            return 0
                        return 1
                    except Exception as exc:
                        print(f"speak: cached playback failed: {exc}", file=sys.stderr)
                        return 1
        return 0

    kwargs: dict[str, Any] = {}
    if args.socket_path is not None:
        kwargs["socket_path"] = args.socket_path
    if args.source_hash is not None:
        kwargs["source_hash"] = args.source_hash
    if args.session_id is not None:
        kwargs["session_id"] = args.session_id
    if args.priority != int(Priority.EXPLICIT_MCP):
        kwargs["priority"] = args.priority
    return send_speech_request(transcript_text, **kwargs)


if __name__ == "__main__":
    try:
        sys.exit(main())
    except KeyboardInterrupt:
        sys.exit(130)

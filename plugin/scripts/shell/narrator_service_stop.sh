#!/usr/bin/env bash
# auto-speech daemon: stop it.
#
# Live runtime (/tmp): the daemon is launchd's (dev.auto-speech.narrator, KeepAlive), so a
# plain kill would only be restarted. Stopping is `launchctl bootout`, which unloads the job
# until narrator_service_start.sh loads it again or the next login (RunAtLoad).
# Private runtime (AUTO_SPEECH_TMP_ROOT, tests): identity-checked TERM, then KILL, of the pid
# in that runtime's pid file, so a test-driven uninstall can never signal the live daemon.

set -uo pipefail

STATE_DIR="${AUTO_SPEECH_TMP_ROOT:-/tmp}"
SHELL_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PID_FILE="$STATE_DIR/auto-speech-narrator-daemon.pid"
LABEL="${AUTO_SPEECH_LAUNCHD_LABEL:-dev.auto-speech.narrator}"

# shellcheck source=daemon_pid.sh
source "$SHELL_DIR/daemon_pid.sh"

if [[ "$STATE_DIR" == "/tmp" || -n "${AUTO_SPEECH_LAUNCHD_LABEL:-}" ]]; then
    TARGET="gui/$(id -u)/$LABEL"
    if launchctl print "$TARGET" >/dev/null 2>&1; then
        launchctl bootout "$TARGET" >/dev/null 2>&1 || true
        echo "auto-speech daemon: stopped (launchd job $TARGET unloaded)"
        exit 0
    fi
fi

if [[ ! -f "$PID_FILE" ]]; then
    echo "auto-speech daemon: not running"
    exit 0
fi

PID="$(cat "$PID_FILE" 2>/dev/null || true)"
if [[ -z "${PID:-}" ]]; then
    rm -f "$PID_FILE"
    echo "auto-speech daemon: pid file empty; cleaned up"
    exit 0
fi

# Identity-checked, NOT a bare kill -0: never signal a process that isn't
# our daemon. Under PID reuse a recycled number would otherwise be killed.
if ! narrator_pid_is_ours "$PID"; then
    rm -f "$PID_FILE"
    echo "auto-speech daemon: pid $PID is not our daemon (dead or recycled); cleaned up"
    exit 0
fi

kill -TERM "$PID"
for _ in 1 2 3 4 5 6 7 8 9 10; do
    if ! kill -0 "$PID" 2>/dev/null; then
        rm -f "$PID_FILE"
        echo "auto-speech daemon: stopped (pid=$PID)"
        exit 0
    fi
    sleep 0.3
done

kill -KILL "$PID" 2>/dev/null || true
rm -f "$PID_FILE"
echo "auto-speech daemon: killed (pid=$PID)"

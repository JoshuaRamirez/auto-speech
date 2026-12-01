#!/usr/bin/env bash
# auto-speech daemon: make sure it is running.
#
# The live daemon belongs to launchd (LaunchAgent dev.auto-speech.narrator, KeepAlive,
# installed by setup/install_csharp.sh). Starting it is `launchctl kickstart` of that
# label; this script never starts a second copy by hand under the live runtime.
#
# A daemon on a private state dir (AUTO_SPEECH_TMP_ROOT, the test runner) is started
# directly as `auto-speech daemon`, never under the live label: on 2026-10-20 20:02 a
# niced suite run replaced his narrator with a test daemon that had none of the test's
# environment, so it took the live socket. Such a daemon goes through launchd only when
# a label of its own is named (AUTO_SPEECH_LAUNCHD_LABEL).

set -uo pipefail

# Runtime state directory; the test runner points this at a private dir.
STATE_DIR="${AUTO_SPEECH_TMP_ROOT:-/tmp}"
SHELL_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJECT_ROOT="$(cd "$SHELL_DIR/../../.." && pwd)"
CLI="$PROJECT_ROOT/bin/auto-speech"
PID_FILE="$STATE_DIR/auto-speech-narrator-daemon.pid"
OUT_FILE="$STATE_DIR/auto-speech-narrator-daemon.out"
LABEL="${AUTO_SPEECH_LAUNCHD_LABEL:-dev.auto-speech.narrator}"

# shellcheck source=daemon_pid.sh
source "$SHELL_DIR/daemon_pid.sh"
# shellcheck source=log_rotate.sh
source "$SHELL_DIR/log_rotate.sh"

running_pid() {
    local pid
    pid="$(cat "$PID_FILE" 2>/dev/null || true)"
    if narrator_pid_is_ours "$pid"; then
        echo "$pid"
        return 0
    fi
    return 1
}

wait_for_pid() {
    local pid
    for _ in $(seq 1 "$1"); do
        if pid="$(running_pid)"; then
            echo "auto-speech daemon running (pid=$pid)"
            return 0
        fi
        sleep 0.2
    done
    return 1
}

if PID="$(running_pid)"; then
    echo "auto-speech daemon already running (pid=$PID)"
    exit 0
fi

VIA_LAUNCHD=1
if [[ "$STATE_DIR" != "/tmp" && -z "${AUTO_SPEECH_LAUNCHD_LABEL:-}" ]]; then
    VIA_LAUNCHD=0
fi

if [[ "$VIA_LAUNCHD" -eq 1 ]]; then
    DOMAIN="gui/$(id -u)"
    TARGET="$DOMAIN/$LABEL"
    PLIST="$HOME/Library/LaunchAgents/$LABEL.plist"
    if ! launchctl print "$TARGET" >/dev/null 2>&1; then
        # Unloaded by narrator_service_stop.sh (bootout): load the installed agent again.
        if [[ -f "$PLIST" ]]; then
            launchctl bootstrap "$DOMAIN" "$PLIST" >/dev/null 2>&1 || true
        fi
        if ! launchctl print "$TARGET" >/dev/null 2>&1; then
            echo "error: launchd job $TARGET is not loaded; run setup/install_csharp.sh --go from $PROJECT_ROOT" >&2
            exit 1
        fi
    fi
    # No -k: a running job is left alone; a stopped one (KeepAlive backing off) starts now.
    launchctl kickstart "$TARGET" >/dev/null 2>&1 || true
    if wait_for_pid 25; then
        exit 0
    fi
    echo "error: $TARGET kicked but no live daemon pid in 5 s; see $OUT_FILE" >&2
    exit 1
fi

# Private runtime: start the binary's daemon role directly, detached from this shell.
if [[ ! -x "$CLI" ]]; then
    echo "error: $CLI missing; run setup/install_csharp.sh --go" >&2
    exit 1
fi
as_rotate_log "$OUT_FILE"
nohup "$CLI" daemon </dev/null >>"$OUT_FILE" 2>&1 &
disown 2>/dev/null || true

if wait_for_pid 25; then
    exit 0
fi
echo "auto-speech daemon: no live pid file at $PID_FILE after 5 s; check $OUT_FILE" >&2
exit 1

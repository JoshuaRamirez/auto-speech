#!/usr/bin/env bash
# auto-speech: install the C# binary and hand the daemon to launchd. Idempotent.
#
#   setup/install_csharp.sh               dry run: prints every action, changes nothing
#   setup/install_csharp.sh --go          does it
#   setup/install_csharp.sh --rollback    dry run of the rollback
#   setup/install_csharp.sh --rollback --go
#
# Drain: before step 5 restarts a running daemon, wait until it reports nothing playing and an
# empty queue (its status request), up to 180 s, printing what it waits on, so a restart never
# cuts a line he is hearing. Anything still there at the cap is kept by the daemon's clean stop
# and played by the next one.
#   --no-drain              restart at once
#   --drain-max N           wait at most N seconds (default 180)
#   --drain-playing-only    wait only for the line playing, not the queue
#   --drain-only            only wait (reads the daemon's status; changes nothing) and exit
#   AUTO_SPEECH_SOCKET      the daemon socket to ask (default /tmp/auto-speech-daemon.sock)
#
# Install, in order:
#   1. check the .NET SDK (10.x)
#   2. dotnet publish (NativeAOT, osx-arm64) to a temp dir; keep the current
#      .build/auto-speech as .build/auto-speech.prev; move the new one in atomically
#   3. render setup/launchd/dev.auto-speech.narrator.plist into ~/Library/LaunchAgents
#      (the plist it replaces is kept as .build/dev.auto-speech.narrator.plist.prev)
#   4. stop the old Python narrator: `launchctl remove` of its submitted job, then the pid
#      in /tmp/auto-speech-narrator-daemon.pid, only if that pid really is narrator_service.py
#   5. launchctl bootout (if loaded) + bootstrap gui/<uid> of the new plist
#   6. point ~/.local/bin/auto-speech at bin/auto-speech
#   7. point ~/.gemini/config/plugins/auto-speech at plugins/antigravity
#   8. verify: `auto-speech doctor` exits 0, the socket answers ping, and an MCP
#      initialize + tools/list round trip lists 10 tools
#
# Rollback: restores .build/auto-speech.prev and the previous plist and reloads the job.
# With no previous plist (the first install replaced the Python narrator's submitted job)
# it unloads the C# job and re-submits the Python narrator when .venv is still there.

set -euo pipefail

GO=0
ROLLBACK=0
DRAIN=1
DRAIN_ONLY=0
DRAIN_MAX=180
DRAIN_PLAYING_ONLY=0
while [[ $# -gt 0 ]]; do
    case "$1" in
        --go) GO=1 ;;
        --rollback) ROLLBACK=1 ;;
        --no-drain) DRAIN=0 ;;
        --drain-only) DRAIN_ONLY=1 ;;
        --drain-playing-only) DRAIN_PLAYING_ONLY=1 ;;
        --drain-max)
            [[ $# -ge 2 && "$2" =~ ^[0-9]+$ ]] || { echo "error: --drain-max needs a number of seconds" >&2; exit 2; }
            DRAIN_MAX="$2"
            shift
            ;;
        -h|--help) sed -n '2,35p' "$0"; exit 0 ;;
        *) echo "error: unknown argument $1 (use --go, --rollback, --no-drain, --drain-max N, --drain-playing-only, --drain-only, --help)" >&2; exit 2 ;;
    esac
    shift
done

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
LABEL="dev.auto-speech.narrator"
DOMAIN="gui/$(id -u)"
TARGET="$DOMAIN/$LABEL"
BUILD_DIR="$REPO/.build"
BIN="$BUILD_DIR/auto-speech"
PREV_BIN="$BIN.prev"
PLIST_TEMPLATE="$REPO/setup/launchd/$LABEL.plist"
AGENTS_DIR="$HOME/Library/LaunchAgents"
PLIST="$AGENTS_DIR/$LABEL.plist"
PREV_PLIST="$BUILD_DIR/$LABEL.plist.prev"
CLI_LINK="$HOME/.local/bin/auto-speech"
CLI_SRC="$REPO/bin/auto-speech"
AG_PLUGINS="$HOME/.gemini/config/plugins"
AG_LINK="$AG_PLUGINS/auto-speech"
AG_SRC="$REPO/plugins/antigravity"
OLD_PID_FILE="/tmp/auto-speech-narrator-daemon.pid"
OUT_FILE="/tmp/auto-speech-narrator-daemon.out"
SOCKET="${AUTO_SPEECH_SOCKET:-/tmp/auto-speech-daemon.sock}"
PROJECT="$REPO/src/AutoSpeech/AutoSpeech.csproj"
EXPECTED_TOOLS=10

if [[ "$GO" -eq 1 ]]; then MODE="GO"; else MODE="DRY RUN (nothing changes; add --go)"; fi
step() { printf '\n[install_csharp] %s\n' "$*"; }
note() { printf '    %s\n' "$*"; }
# Print an action; run it only with --go.
act() {
    printf '  + %s\n' "$*"
    if [[ "$GO" -eq 1 ]]; then
        "$@"
    fi
}
die() { echo "error: $*" >&2; exit 1; }

job_loaded() { launchctl print "$TARGET" >/dev/null 2>&1; }

wait_job_gone() {
    for _ in $(seq 1 50); do
        job_loaded || return 0
        sleep 0.1
    done
    return 1
}

# Point a symlink at a target, refusing to replace anything that is not a symlink.
link_to() {
    local src="$1" dst="$2"
    if [[ -L "$dst" && "$(readlink "$dst")" == "$src" ]]; then
        note "already linked: $dst -> $src"
        return 0
    fi
    if [[ -e "$dst" && ! -L "$dst" ]]; then
        die "$dst exists and is not a symlink; move it aside and re-run"
    fi
    if [[ -L "$dst" ]]; then
        note "was: $dst -> $(readlink "$dst")"
    fi
    act mkdir -p "$(dirname "$dst")"
    act ln -sfn "$src" "$dst"
}

# The old Python narrator, from the live pid file, identity-checked before any signal.
stop_python_narrator() {
    if job_loaded && grep -q "narrator_service.py" <<<"$(launchctl print "$TARGET" 2>/dev/null)"; then
        note "loaded job $TARGET is the Python narrator's submitted job"
        act launchctl remove "$LABEL"
        if [[ "$GO" -eq 1 ]]; then wait_job_gone || note "warning: $TARGET still listed after remove"; fi
    else
        note "no Python narrator job loaded under $TARGET"
    fi

    local pid cmd
    pid="$(cat "$OLD_PID_FILE" 2>/dev/null || true)"
    if [[ ! "$pid" =~ ^[0-9]+$ ]]; then
        note "no pid in $OLD_PID_FILE"
        return 0
    fi
    cmd="$(ps -p "$pid" -o command= 2>/dev/null || true)"
    if [[ "$cmd" != *"/plugin/scripts/python/narrator_service.py"* ]]; then
        note "pid $pid in $OLD_PID_FILE is not the Python narrator (${cmd:-not running}); not signalled"
        return 0
    fi
    note "pid $pid is the Python narrator: $cmd"
    act kill -TERM "$pid"
    if [[ "$GO" -eq 1 ]]; then
        for _ in $(seq 1 50); do
            kill -0 "$pid" 2>/dev/null || break
            sleep 0.1
        done
        if kill -0 "$pid" 2>/dev/null; then
            act kill -KILL "$pid"
        fi
    fi
}

daemon_status() {
    printf '{"action":"status"}\n' | nc -U -w 2 "$SOCKET" 2>/dev/null | head -n 1 || true
}

# Wait until the daemon has nothing playing (and, unless --drain-playing-only, nothing queued),
# at most DRAIN_MAX seconds, saying what it waits on every 5 s. Reads status only.
drain() {
    if [[ "$DRAIN" -eq 0 ]]; then
        note "--no-drain: not waiting for speech to finish"
        return 0
    fi
    local what="nothing playing"
    [[ "$DRAIN_PLAYING_ONLY" -eq 1 ]] || what="nothing playing and an empty queue"
    if [[ "$GO" -ne 1 && "$DRAIN_ONLY" -ne 1 ]]; then
        note "would wait (at most ${DRAIN_MAX} s) until $SOCKET reports $what"
        return 0
    fi
    local start=$SECONDS last=-99 st playing depth pos dur paused
    while :; do
        st="$(daemon_status)"
        if [[ -z "$st" ]] || ! jq -e 'type == "object"' >/dev/null 2>&1 <<<"$st"; then
            note "drain: no answer from $SOCKET; nothing to wait for"
            return 0
        fi
        playing="$(jq -r '.playing.line_id // empty' <<<"$st")"
        depth="$(jq -r '.queue_depth // 0' <<<"$st")"
        if [[ -z "$playing" ]] && { [[ "$DRAIN_PLAYING_ONLY" -eq 1 ]] || [[ "$depth" -eq 0 ]]; }; then
            note "drained: nothing playing, $depth queued (waited $((SECONDS - start)) s)"
            return 0
        fi
        if (( SECONDS - start >= DRAIN_MAX )); then
            note "drain gave up after ${DRAIN_MAX} s: ${playing:+playing $playing, }$depth queued; the daemon keeps them and the next one plays them"
            return 0
        fi
        if (( SECONDS - last >= 5 )); then
            last=$SECONDS
            if [[ -n "$playing" ]]; then
                pos="$(jq -r '((.playing.position_ms // 0) / 1000 | floor)' <<<"$st")"
                dur="$(jq -r '((.playing.duration_ms // 0) / 1000 | floor)' <<<"$st")"
                paused="$(jq -r 'if .playing.paused or .paused then " (paused)" else "" end' <<<"$st")"
                note "drain: waiting on $playing, ${pos} s of ${dur} s${paused}, $depth queued behind it"
            else
                note "drain: waiting on $depth queued line(s)"
            fi
        fi
        sleep 0.5
    done
}

load_job() {
    if job_loaded; then
        step "5a. drain: let the daemon finish what it is saying before the restart"
        drain
        act launchctl bootout "$TARGET"
        if [[ "$GO" -eq 1 ]]; then wait_job_gone || die "$TARGET still loaded after bootout"; fi
    fi
    act launchctl bootstrap "$DOMAIN" "$PLIST"
}

ping_socket() {
    local reply
    reply="$(printf '{"action":"ping"}\n' | nc -U -w 2 "$SOCKET" 2>/dev/null | head -n 1 || true)"
    [[ -n "$reply" ]] && printf '%s' "$reply" | jq -e 'type == "object"' >/dev/null 2>&1
}

verify() {
    step "8. verify"
    if [[ "$GO" -ne 1 ]]; then
        note "would run: $CLI_LINK doctor (exit 0 expected)"
        note "would send {\"action\":\"ping\"} to $SOCKET and expect a JSON reply"
        note "would run an MCP initialize + tools/list round trip through '$CLI_LINK mcp' and expect $EXPECTED_TOOLS tools"
        return 0
    fi
    local failed=0

    for _ in $(seq 1 100); do
        ping_socket && break
        sleep 0.1
    done
    if ping_socket; then
        note "socket ping: ok ($SOCKET)"
    else
        note "socket ping: FAILED ($SOCKET); see $OUT_FILE"
        failed=1
    fi

    if "$CLI_LINK" doctor >/dev/null 2>&1; then
        note "doctor: exit 0"
    else
        note "doctor: FAILED (run '$CLI_LINK doctor' to see why)"
        failed=1
    fi

    local tmp req resp pid count
    tmp="$(mktemp -d -t auto-speech-install)"
    req="$tmp/req.jsonl"
    resp="$tmp/resp.jsonl"
    {
        echo '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"install_csharp","version":"1"}}}'
        echo '{"jsonrpc":"2.0","method":"notifications/initialized"}'
        echo '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'
    } > "$req"
    "$CLI_LINK" mcp < "$req" > "$resp" 2>/dev/null &
    pid=$!
    for _ in $(seq 1 100); do
        kill -0 "$pid" 2>/dev/null || break
        grep -q '"id":2' "$resp" 2>/dev/null && break
        sleep 0.1
    done
    kill "$pid" 2>/dev/null || true
    wait "$pid" 2>/dev/null || true
    count="$(jq -s '[.[] | select(.id == 2) | .result.tools | length] | first // 0' "$resp" 2>/dev/null || echo 0)"
    if [[ "$count" == "$EXPECTED_TOOLS" ]]; then
        note "mcp tools/list: $count tools"
    else
        note "mcp tools/list: FAILED ($count tools, expected $EXPECTED_TOOLS; responses in $resp)"
        failed=1
    fi

    if [[ "$failed" -ne 0 ]]; then
        echo "error: verification failed; roll back with: $REPO/setup/install_csharp.sh --rollback --go" >&2
        exit 1
    fi
    echo "[install_csharp] installed and verified"
}

rollback() {
    step "rollback: $MODE"
    if [[ -x "$PREV_BIN" ]]; then
        note "restore previous binary"
        act cp -p "$PREV_BIN" "$BIN.rollback"
        act mv -f "$BIN.rollback" "$BIN"
    else
        note "no $PREV_BIN; binary left as is"
    fi

    if [[ -f "$PREV_PLIST" ]]; then
        note "restore previous plist and reload"
        act cp -p "$PREV_PLIST" "$PLIST"
        load_job
        return 0
    fi

    if [[ ! -f "$PLIST" ]] || { job_loaded && grep -q "narrator_service.py" <<<"$(launchctl print "$TARGET" 2>/dev/null)"; }; then
        note "the C# daemon is not installed here (no $PLIST, or the loaded job is the Python narrator): nothing to roll back"
        return 0
    fi
    note "no previous plist: this was the first install; going back to the Python narrator"
    if job_loaded; then
        act launchctl bootout "$TARGET"
        if [[ "$GO" -eq 1 ]]; then wait_job_gone || true; fi
    fi
    if [[ -f "$PLIST" ]]; then
        act mv -f "$PLIST" "$BUILD_DIR/$LABEL.plist.rolled-back"
    fi
    local py="$REPO/.venv/bin/python" svc="$REPO/plugin/scripts/python/narrator_service.py"
    if [[ -x "$py" && -f "$svc" ]]; then
        act launchctl submit -l "$LABEL" -o "$OUT_FILE" -e "$OUT_FILE" -- /usr/bin/env \
            "PATH=/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin" "$py" "$svc"
        note "bin/auto-speech in this checkout is the C# trampoline: check out the Python one (git) for the CLI to work again"
    else
        note "no $py or $svc: the Python narrator cannot be restarted from this checkout"
    fi
}

if [[ "$DRAIN_ONLY" -eq 1 ]]; then
    echo "[install_csharp] drain only (reads $SOCKET; changes nothing)"
    drain
    exit 0
fi

echo "[install_csharp] $MODE"
echo "[install_csharp] repo: $REPO"

if [[ "$(git -C "$REPO" rev-parse --git-dir 2>/dev/null)" != "$(git -C "$REPO" rev-parse --git-common-dir 2>/dev/null)" ]]; then
    note "warning: $REPO is a linked git worktree; the live install belongs to the main clone"
    if [[ "$GO" -eq 1 && "${AUTO_SPEECH_INSTALL_FROM_WORKTREE:-}" != "1" ]]; then
        die "refusing --go from a worktree (set AUTO_SPEECH_INSTALL_FROM_WORKTREE=1 to override)"
    fi
fi

if [[ "$ROLLBACK" -eq 1 ]]; then
    rollback
    exit 0
fi

step "1. .NET SDK"
command -v dotnet >/dev/null 2>&1 || die "dotnet not on PATH (brew install dotnet)"
if ! grep -q '^10\.' <<<"$(dotnet --list-sdks 2>/dev/null)"; then
    die "no .NET 10 SDK found (dotnet --list-sdks)"
fi
note "dotnet $(dotnet --version)"
command -v jq >/dev/null 2>&1 || die "jq not on PATH (used for verification)"
[[ "$(uname -m)" == "arm64" ]] || die "this installs the osx-arm64 build; this Mac is $(uname -m)"

step "2. publish and install the binary at $BIN"
if [[ "$GO" -eq 1 ]]; then
    PUBLISH_DIR="$(mktemp -d -t auto-speech-publish)"
else
    PUBLISH_DIR="<temp dir>"
fi
act dotnet publish "$PROJECT" -c Release -p:PublishAot=true -o "$PUBLISH_DIR"
if [[ "$GO" -eq 1 ]]; then
    [[ -x "$PUBLISH_DIR/auto-speech" ]] || die "publish left no $PUBLISH_DIR/auto-speech"
    grep -q 'Mach-O 64-bit executable arm64' <<<"$(file "$PUBLISH_DIR/auto-speech")" \
        || die "$PUBLISH_DIR/auto-speech is not an arm64 executable"
    # A framework-dependent publish is also an arm64 Mach-O (an apphost), but needs the .dll beside it.
    [[ ! -e "$PUBLISH_DIR/auto-speech.dll" ]] \
        || die "publish produced a framework-dependent apphost, not NativeAOT (auto-speech.dll beside it)"
fi
act mkdir -p "$BUILD_DIR"
if [[ -x "$BIN" ]]; then
    if [[ "$GO" -eq 1 ]] && cmp -s "$BIN" "$PUBLISH_DIR/auto-speech"; then
        note "binary unchanged; .prev left as is"
    else
        act cp -p "$BIN" "$PREV_BIN"
    fi
fi
act cp -p "$PUBLISH_DIR/auto-speech" "$BIN.new"
act mv -f "$BIN.new" "$BIN"

step "3. LaunchAgent $PLIST"
[[ -f "$PLIST_TEMPLATE" ]] || die "missing template $PLIST_TEMPLATE"
[[ "$BIN" != *[\|\&\\]* ]] || die "binary path $BIN has characters the template render cannot take"
RENDERED="$(sed "s|__AUTO_SPEECH_BIN__|$BIN|g" "$PLIST_TEMPLATE")"
if [[ -f "$PLIST" ]] && [[ "$(cat "$PLIST")" == "$RENDERED" ]]; then
    note "already current"
else
    if [[ -f "$PLIST" ]]; then
        act cp -p "$PLIST" "$PREV_PLIST"
    fi
    act mkdir -p "$AGENTS_DIR"
    printf '  + render %s -> %s (binary %s)\n' "$PLIST_TEMPLATE" "$PLIST" "$BIN"
    if [[ "$GO" -eq 1 ]]; then
        printf '%s\n' "$RENDERED" > "$PLIST.new"
        plutil -lint "$PLIST.new" >/dev/null || die "rendered plist does not lint: $PLIST.new"
        mv -f "$PLIST.new" "$PLIST"
    fi
fi

step "4. stop the old Python narrator"
stop_python_narrator

step "5. load the LaunchAgent ($TARGET)"
load_job

step "6. CLI link"
link_to "$CLI_SRC" "$CLI_LINK"

step "7. Antigravity plugin link"
if [[ -d "$AG_PLUGINS" ]]; then
    link_to "$AG_SRC" "$AG_LINK"
else
    note "no $AG_PLUGINS; skipped"
fi

verify

#!/bin/bash
# auto-speech: Claude Code Stop hook (end-of-turn autoplay). The binary's `hook stop` reads the
# hook payload on stdin and does the gating (mute, solo scope, per-session enrollment) itself.
# Straight to the binary, not through bin/auto-speech: one bash start fewer keeps the hook
# under 10 ms. Fails open: no binary installed means the hook does nothing and exits 0.
d="${BASH_SOURCE[0]%/*}"; [[ "$d" == "${BASH_SOURCE[0]}" ]] && d=.
exe="${AUTO_SPEECH_BIN:-$d/../../../.build/auto-speech}"
[[ -x "$exe" ]] || { cat >/dev/null; exit 0; }
exec "$exe" hook stop "$@"

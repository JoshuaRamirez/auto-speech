#!/bin/bash
# auto-speech: narrator hook (PreToolUse / PostToolUse / Stop / UserPromptSubmit). The binary's
# `hook narrator` reads the payload on stdin and gates on the per-session narrate marker itself.
# Straight to the binary, not through bin/auto-speech: one bash start fewer keeps the hook
# under 10 ms. Fails open: no binary installed means the hook does nothing and exits 0.
d="${BASH_SOURCE[0]%/*}"; [[ "$d" == "${BASH_SOURCE[0]}" ]] && d=.
exe="${AUTO_SPEECH_BIN:-$d/../../../.build/auto-speech}"
[[ -x "$exe" ]] || { cat >/dev/null; exit 0; }
exec "$exe" hook narrator "$@"

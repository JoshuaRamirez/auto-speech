#!/bin/bash
# auto-speech: the stdio MCP server is the binary's `mcp` role. Kept as a one-line exec
# because configs outside the repo (Antigravity's global mcp_config.json, setup/install-mcp.sh's
# `claude mcp add`) name this path. stdout is the protocol channel.
d="${BASH_SOURCE[0]%/*}"; [[ "$d" == "${BASH_SOURCE[0]}" ]] && d=.
exec "$d/../../../bin/auto-speech" mcp "$@"

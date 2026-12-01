---
description: Speak a prior Claude response aloud (local TTS). Arg = N-th most recent (default 1).
argument-hint: "[n]"
allowed-tools: Bash
---

You are executing `/auto-speech-speak` for the auto-speech plugin.

## Argument

Parse `$ARGUMENTS` (case-insensitive, trimmed):
- empty, unset, or whitespace-only → `ORDINAL=1`
- a positive integer → use that value as `ORDINAL`
- anything else → stop and respond with one line:
  `speak: argument must be a positive integer, got <value>`. Do not proceed.

## Speak it

Take the text of your own ORDINAL-th most recent response in this conversation (1 = the last one before this
command), skipping earlier `/auto-speech-speak` status lines. Write it as it should be heard: drop code blocks,
tables, file paths and markdown symbols; keep the words. Then run ONE bash command, passing that text on stdin
(a quoted heredoc, so nothing in it is expanded):

```
auto-speech speak --priority 2 <<'AUTO_SPEECH_TEXT'
<the text to hear>
AUTO_SPEECH_TEXT
```

`auto-speech` is the C# binary (`~/.local/bin/auto-speech`); it hands the line to the always-on daemon and
returns at once, while the line plays in the queue after anything already playing.

## Reporting

- Exit `0`: respond with one line: `spoke message #ORDINAL — N chars` (N = characters you passed).
- Any non-zero exit: respond with one line: `speak failed (exit <code>): <first stderr line>`.

Do not output the text itself. The user already saw it on screen.

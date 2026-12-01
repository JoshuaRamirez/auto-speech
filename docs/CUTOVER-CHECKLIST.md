# Cutover checklist: Python out, C# in

This page lists every step to move auto-speech from the Python version to the all-C# version.
It covers what to remove, what to change, what the machine keeps, the live switch and the way back.

The goal: at the head of the C# branch there is no Python. `git ls-files '*.py'` prints nothing.
There is no `pyproject.toml`, no `uv.lock`, no Python test harness and nothing that makes a venv.

History stays. Removal is plain `git rm` in a normal commit. No history rewriting. No force push.

Counts on this page were taken on 2026-12-01 at `d02b0f0` (branch `agent/auto-speech-csharp-verify`).
Run the count commands again before removing anything; if a count differs, find out why first.

## 1. Preconditions

Do not start the removal until all of these hold.

1. The C# code is complete. On 2026-12-01 the C# in this worktree was a skeleton:
   `Cli.Run`, `Daemon.Run` and `Mcp.Run` print "not built yet", and `Speaker` and `SoundYield` are stubs.
   Removing the Python before the C# does the work leaves nothing that speaks.
2. The C# branch builds: `dotnet build AutoSpeech.slnx` ends with 0 errors.
3. The tests pass, run through the desk queue:
   `desk-live tests run task:auto-speech-csharp-verify-cutover -- dotnet test AutoSpeech.slnx`
4. Roslyn `get_diagnostics` on the solution shows 0 errors.
5. Build output is ignored. On 2026-12-01 `bin/` and `obj/` were not in `.gitignore`;
   136 build files under `src/` and `tests/AutoSpeech.Tests/` would be committed by `git add src tests`.
   Add `bin/` and `obj/` to `.gitignore` before the first `git add` of the C# code.
6. The Python queue fix session is finished, or at least not in the middle of a test run.
   That is task `task:auto-speech-queuing-and-early-end-fix`, worktree `.worktrees/queue-fix`.
   Check with `desk-live tasks out:auto-speech-queuing-and-early-end-fix`.
   Its tests start a private Python daemon; removing Python under it would break its run.
7. The cutover-config lane has landed its files: `bin/auto-speech`, `plugin/.mcp.json`,
   `plugins/antigravity/mcp_config.json`, `plugin/scripts/shell/*`, `setup/install_csharp.sh`
   and the launchd plist. Section 3 lists what those files must no longer do.

## 2. Removal list

Every command below was checked with `git ls-files -- <pathspec>`. The count is the number of files it matches.
Run them from the worktree root. Quote the globs so git, not the shell, expands them.

### 2.1 Python sources: 87 files

```sh
git rm -r -q -- plugin/scripts/python          # 87
```

All 87 are `*.py`. The folder holds nothing else.

### 2.2 Python tests: 95 files

```sh
git rm -q -- 'tests/*.py'                      # 95 (84 in tests/, 11 in tests/e2e/)
```

The git glob crosses folders, so this also takes `tests/e2e/*.py`. It includes `tests/isolation.py`
and `tests/narrator_reaper.py`, the test isolation and reaper helpers.

### 2.3 Python test harness that is not .py: 11 files

```sh
git rm -r -q -- tests/run_all.sh tests/test_autoplay_shim.sh tests/test_compute_hash.sh \
  tests/test_deps_locked.sh tests/test_bootstrap_hook_idempotent.sh \
  tests/manual_test_plan.md tests/outputs tests/reference   # 11
```

Why each goes:

- `tests/run_all.sh`: the Python test runner. It needs `tests/isolation.py` and the venv.
- `tests/test_autoplay_shim.sh`: checks that the worker shim execs `autoplay_worker.py`.
- `tests/test_compute_hash.sh`: checks `compute_hash.sh`, which sources the venv, using `python3`.
- `tests/test_deps_locked.sh`: runs `uv lock --check`.
- `tests/test_bootstrap_hook_idempotent.sh`: tests the venv self-update hook removed in 2.5.
- `tests/manual_test_plan.md` and `tests/outputs/` (4 files): the April Python pipeline's manual run and its logs.
- `tests/reference/calibration_prose.txt`: read only by `calibrator.py`.

### 2.4 Python project files: 2 files

```sh
git rm -q -- pyproject.toml uv.lock            # 2
```

There is no `requirements*.txt`, `.python-version`, `conftest.py`, `pytest.ini`, `setup.cfg` or `tox.ini` in the repository.

### 2.5 Python-only setup scripts: 5 files

```sh
git rm -q -- setup/bootstrap.sh setup/install-bootstrap-hook.sh setup/uninstall-bootstrap-hook.sh \
  setup/install.sh setup/verify.sh             # 5
```

Why each goes:

- `setup/install.sh`: makes `.venv` with `uv sync` and downloads spaCy. `setup/install_csharp.sh` replaces it.
- `setup/bootstrap.sh`: SessionStart self-update; runs `self_update.py` and `uv sync`.
- `setup/install-bootstrap-hook.sh` and `setup/uninstall-bootstrap-hook.sh`: add and remove that hook.
  The live settings files had no bootstrap hook on 2026-12-01, so nothing needs the uninstaller.
- `setup/verify.sh`: loads Kokoro with `mlx_audio` in the venv.

### 2.6 Flask web page: 1 file

```sh
git rm -q -- plugin/web                        # 1 (plugin/web/templates/index.html)
```

The template is served only by `web_server.py`.

### 2.7 Python-only data: 1 file

```sh
git rm -q -- config/voice_calibration.json     # 1
```

Its readers are `calibrator.py`, `mcp_server.py`, `narrator_service.py`, `web_server.py`,
`autoplay_worker.py` and `compute_hash.sh`. The C# code does not read it.
Keep it only if the C# side ports the characters-per-second estimate.

### 2.8 Python-only shell shims: 7 files

Settled with the cutover-config work (commit on this branch). These only start a Python module and have no C# job left, so they go:

```sh
git rm -q -- plugin/scripts/shell/run_control.sh \
  plugin/scripts/shell/run_extract.sh plugin/scripts/shell/run_server.sh \
  plugin/scripts/shell/start_webapp.sh plugin/scripts/shell/compute_hash.sh \
  plugin/scripts/shell/autoplay_worker.sh plugin/scripts/shell/autoplay_status.sh   # 7
```

- `run_control.sh`, `run_extract.sh`, `run_server.sh`: each just execs a `.py` in the venv.
- `start_webapp.sh`: double-forks `web_server.py` with `python3`.
- `compute_hash.sh`: sources the venv and hashes in Python.
- `autoplay_worker.sh`: execs `autoplay_worker.py`.
- `autoplay_status.sh`: reads the Python worker's state; `auto-speech autoplay status` replaces it.

Rewritten onto the C# binary and kept: `run_mcp.sh` (one-line exec; `~/.gemini/config/mcp_config.json` and `setup/install-mcp.sh` still call it),
`narrator_service_start.sh` (launchctl kickstart; direct start only on a private runtime), `narrator_service_stop.sh` (launchctl bootout),
`daemon_pid.sh` (matches `auto-speech daemon`), `autoplay_hook.sh` and `narrator_hook.sh` (straight to `hook stop` / `hook narrator`).

`setup/bootstrap.sh` and the two bootstrap-hook installers stay on the removal list in 2.5: no Claude settings file wires the SessionStart hook today.

`narrator_service_status.sh` and `log_rotate.sh` are plain bash and stay.

### 2.9 Totals

| Group | Files |
|---|---|
| 2.1 Python sources | 87 |
| 2.2 Python tests | 95 |
| 2.3 Test harness, not .py | 11 |
| 2.4 Project files | 2 |
| 2.5 Setup scripts | 5 |
| 2.6 Flask page | 1 |
| 2.7 Calibration data | 1 |
| 2.8 Shell shims | 7 |
| **Total** | **209** |

The 182 `.py` files are all in 2.1 and 2.2. No `.py` file lives anywhere else.

Kept on purpose:

- `plugin/prompts/*.txt` and `config/narrator_prompt_newscaster.txt`: prompt text, not code.
  The autoplay summary and narrator features use them. Their "python" and ".py" hits are words about speaking code.
- `.specify/` and `.claude/skills/speckit-*`: the spec-kit tool. Its bash scripts try `python3` as a JSON fallback after `jq`.
  It is a third-party tool, not part of auto-speech.
- `chrome-extension/`: plain JavaScript. See 3.2.

## 3. Files that still mention Python after the removal

Found with `git grep -I -i -P 'python|\.venv|\buv\b|pytest|\.py\b'` outside the removal list: 94 files on 2026-12-01.
(Plain `-E` misses hits, because macOS git's ERE has no `\b`.)

### 3.1 Must change before merge (runtime)

Owned by the cutover-config lane (do not edit them here):

- `bin/auto-speech`: ran `.venv/bin/python` and pointed at `setup/install.sh`.
- `plugin/.mcp.json`, `plugins/antigravity/mcp_config.json`: started `run_mcp.sh`.
- `plugin/scripts/shell/*`: see 2.8. `autoplay_hook.sh` spawns `autoplay_worker.sh`.
- `setup/install_csharp.sh` and the launchd plist: not in the tree yet on 2026-12-01.

Not owned by any lane yet:

- `.github/workflows/ci.yml`: every step is Python (uv, ruff, `uv lock --check`, `tests/run_all.sh`).
  Replace with `dotnet build` and `dotnet test` on `macos-latest`, keep ShellCheck, and drop `tests/*.sh` from it if those go.
- `.gitignore`: add `bin/` and `obj/` (see precondition 5). Drop the Python block, `.venv/`, `setup/.installed`, `setup/.synced`, `config/calibration_history.jsonl`.
- `setup/uninstall.sh`: kills `.venv/bin/python ... web_server.py`, lists the venv and uv. Point it at the C# daemon and the C# install folder.
- `plugin/commands/auto-speech-speak.md`: runs `.venv/bin/python plugin/scripts/python/cli_rewrite.py`, `compute_hash.sh` and `run_extract.sh`.
- `plugin/commands/auto-speech-app.md`: runs `start_webapp.sh` (the Flask web app). Remove the command or give it a C# web app.
- `plugin/commands/auto-speech-doctor.md`: lists uv as a needed binary and `setup/install.sh` as a fix.
- `plugin/commands-extra/auto-speech-update.md`: the whole command is `uv sync`. Remove it or make it rebuild the C# binary.
- `plugin/commands-extra/auto-speech-narrate-install.md`: installs mlx-lm into the venv with `uv sync --extra narrate`. Remove or rewrite.
- `tests/test_narrator_hook.sh`: calls `tests/narrator_reaper.py` with the venv python. That file goes in 2.2.
- `tests/test_install_plugin.sh`: expects to reach the real `doctor.py`.
- `tests/test_install_idempotent.sh`, `tests/test_narrator_service_status.sh`: no Python, but `tests/run_all.sh` ran them
  and set their private state folder. After 2.3 nothing runs them. Give them a runner (a CI step) or move them into `dotnet test`.
- `.github/PULL_REQUEST_TEMPLATE.md`: its checklist asks for `uvx ruff` and `uv lock --check`.

### 3.2 Should change (documentation people follow)

- `README.md`: install steps (uv, Python 3.12, the bootstrap hook), `speak.py`.
- `docs/OPERATIONS.md`, `docs/CONTRIBUTING.md`, `TEST_INFRA.md`, `FEATURES.md`, `SECURITY.md` (its supply-chain section is the PyPI lock).
- `.github/ISSUE_TEMPLATE/bug_report.yml`: asks for `.venv/bin/python plugin/scripts/python/doctor.py --json` and the uv version.
- `plugins/antigravity/skills/auto-speech/SKILL.md`: "auto-speech update ... uv.lock".
- `chrome-extension/README.md`, `chrome-extension/options.html`: the extension posts to the Flask server on
  `http://127.0.0.1:7860` (`/api/synthesize`, `/api/voices`). After cutover no server listens there.
  The extension falls back to the browser's own voices. Either the C# side serves those two endpoints, or the docs say "browser voices only".

### 3.3 History to keep as written (52 files)

These record the past. Do not edit them for the cutover.

- `CHANGELOG.md` (add a new entry for the cutover; do not rewrite old ones)
- `docs/decisions/` (19 ADRs), `docs/micro-design/` (14), `docs/plan/` (5), `docs/releases/` (3),
  `docs/specification/` (5), `docs/refactoring_methodology.md`
- `specs/001-player-launch/` (4)

## 4. What the Python version leaves on the machine

### 4.1 Read by the C# daemon in the same format (keep)

These are the user's data. The C# `Paths` class points at the same places.

- `~/.local/state/auto-speech/lines.json`: the line ledger. The desk also reads it (`Desk.Facade/SpeechProof.cs`), so its format must not change.
- `~/.local/state/auto-speech/missed.json` and `missed.json.lock`: the missed list. The desk reads it too.
- `~/.local/state/auto-speech/history/`: every played line, WAV and sidecar (5.0 GB on 2026-12-01). The desk reads the sidecars.
- `~/.local/state/auto-speech/meeting.json`: the meeting flag.
- `~/.config/auto-speech/speaker.toml`, `autoplay.toml`, `narrator.toml`, `sound-yield.toml`, `history.toml`.
  The C# `Toml` reader exists but had no callers on 2026-12-01; each peer must wire its file.
- `~/.claude/auto-speech.disabled` (mute), `~/.claude/auto-speech-autoplay-enabled/<session>`,
  `~/.claude/auto-speech-narrate-sessions/<session>`, `~/.claude/auto-speech-autoplay-solo`.

### 4.2 Same name, new owner (stop Python first)

The C# daemon uses the same runtime names under `/tmp` (or `AUTO_SPEECH_TMP_ROOT`):
`auto-speech-daemon.sock`, `auto-speech-narrator-daemon.pid`, `auto-speech-narrator-daemon.log`, `auto-speech-synth/`.
Two daemons cannot share them. The Python daemon must be stopped before the C# daemon starts.
Old Python stop scripts will not see the C# daemon as theirs (`daemon_pid.sh` matches `narrator_service.py`).

### 4.3 Dead after cutover (the C# version ignores them; safe to delete after the soak)

Under `/tmp`:

- `auto-speech-mpv.pid`, `auto-speech-mpv.sock` (the mpv player)
- `auto-speech-narration-depth`, `auto-speech-narration-progress`
- `auto-speech-narrator-daemon.lock`, `auto-speech-narrator-daemon.watermark`, `auto-speech-narrator-daemon.out`
  (`.out` stays live only if the new plist sends stdout there too)
- `auto-speech-narrator-events.jsonl`, `auto-speech-narrator-hook.err`
- `auto-speech-now-playing-hash`, `auto-speech-now-playing.lock`, `auto-speech-retry`
- `auto-speech-say.log`, `auto-speech-speaker`, `auto-speech-stopped.json`, `auto-speech-claude-stderr.log`
- `auto-speech-last-stop*`, `auto-speech-autoplay.log`, `auto-speech-webapp.pid`
- `auto-speech-lines.json` (the old ledger place, already legacy in Python)
- `auto-speech-tests-*` folders left by Python test runs

In the main checkout `~/Developer/auto-speech`:

- `.venv/` (1.0 GB)
- `config/cache/` (2.2 GB, the Python replay cache; the C# version keeps history under `~/.local/state/auto-speech/history`)
- `setup/.installed`, `setup/.synced`, `config/calibration_history.jsonl`

Elsewhere:

- `~/.claude/auto-speech-autoplay-sessions/` (empty, older enrollment folder)
- `~/.config/auto-speech/narrator.toml.bak.*` (old backup)
- `~/.config/auto-speech/root`: written by `setup/install-plugin.sh`. Dead unless the new `bin/auto-speech` still reads it.

Not auto-speech's to clean: `~/.local/run/ui-utility.sock` belongs to the separate UI Utility app.

### 4.4 The launchd job

On 2026-12-01 `dev.auto-speech.narrator` was a submitted job (`launchctl submit`), not a plist on disk.
It runs `/Users/joshua/Developer/auto-speech/.venv/bin/python .../plugin/scripts/python/narrator_service.py`
with keepalive. There is no file in `~/Library/LaunchAgents` for it. The install script must remove the
submitted job (`launchctl remove dev.auto-speech.narrator`) before it loads the C# plist under the same label,
or keepalive brings the Python daemon back.

## 5. Removal and verification

Run on the C# branch, in this worktree, after section 1 holds and section 3.1 is done.

```sh
cd /Users/joshua/Developer/auto-speech/.worktrees/csharp-verify
# 2.1 to 2.7, then 2.8 for any shim the lane left as it was
git rm -r -q -- plugin/scripts/python
git rm -q -- 'tests/*.py'
git rm -r -q -- tests/run_all.sh tests/test_autoplay_shim.sh tests/test_compute_hash.sh \
  tests/test_deps_locked.sh tests/test_bootstrap_hook_idempotent.sh \
  tests/manual_test_plan.md tests/outputs tests/reference
git rm -q -- pyproject.toml uv.lock
git rm -q -- setup/bootstrap.sh setup/install-bootstrap-hook.sh setup/uninstall-bootstrap-hook.sh \
  setup/install.sh setup/verify.sh
git rm -q -- plugin/web
git rm -q -- config/voice_calibration.json
git status --short | grep -c '^D '             # expect 202 (plus any 2.8 shims)
```

Then check:

1. No Python left: `git ls-files '*.py'` prints nothing.
2. No Python project files: `git ls-files pyproject.toml uv.lock 'requirements*.txt' .python-version` prints nothing.
3. Only history mentions Python:
   ```sh
   git grep -l -I -i -P 'python|\.venv|\buv\b|pytest|\.py\b' -- . \
     ':!CHANGELOG.md' ':!docs/decisions' ':!docs/micro-design' ':!docs/plan' ':!docs/releases' \
     ':!docs/specification' ':!docs/refactoring_methodology.md' ':!specs' \
     ':!.specify' ':!.claude/skills' ':!plugin/prompts' ':!config/narrator_prompt_newscaster.txt' \
     ':!docs/CUTOVER-CHECKLIST.md'
   ```
   Expect nothing. Each file it prints is one from 3.1 or 3.2 not yet done.
4. Nothing calls a removed file: `git grep -n -E 'scripts/python|setup/(install|bootstrap|verify)\.sh|run_all\.sh|isolation\.py'` prints only history files.
5. Build: `dotnet build AutoSpeech.slnx` with 0 errors and 0 warnings.
6. Tests: `desk-live tests run task:auto-speech-csharp-verify-cutover -- dotnet test AutoSpeech.slnx`.
7. Roslyn `get_diagnostics` on the solution: 0 errors.
8. ShellCheck on the shell that is left: `shellcheck -S warning plugin/scripts/shell/*.sh setup/*.sh`.

Commit the removal as its own normal commit, for example "Remove the Python implementation (replaced by C#)".
Push the branch. No history rewriting, no force push.

## 6. Live cutover

The live switch is `setup/install_csharp.sh`. It is written by the cutover-config lane; read it before running.

1. Dry run: `setup/install_csharp.sh`. Read what it says it will change.
2. Run it: `setup/install_csharp.sh --go`.

Then check, in this order:

1. `which auto-speech` gives `~/.local/bin/auto-speech`, and it leads to the C# binary, not to a script that runs a venv.
2. `auto-speech doctor` reports every check OK and names the C# daemon.
3. `launchctl print gui/$(id -u)/dev.auto-speech.narrator` shows the C# binary as its program,
   `state = running`, and no `.venv/bin/python` or `narrator_service.py` in its arguments.
4. MCP handshake: open a new Claude session, see the auto-speech tools listed, and call `doctor` through MCP.
5. Two-session queue check: from two sessions, queue a line each, close together.
   Both play in full, one after the other. Neither cuts the other off. Neither ends early.
   `~/.local/state/auto-speech/lines.json` shows both lines `done`.
6. No Python process: `ps -axo pid,command | grep -i auto-speech | grep -i python` prints nothing.

Leave `.venv/` and `config/cache/` in place until the C# version has run for a while. Then delete the files in 4.3.

## 7. Rollback

1. Run `setup/install_csharp.sh --rollback`. It puts back the Python launchd job, the Python MCP entry and the old `bin/auto-speech`.
2. Check that `launchctl print gui/$(id -u)/dev.auto-speech.narrator` shows `narrator_service.py` again, and run `auto-speech doctor`.

Rollback needs the Python files on disk. Until the C# pull request merges, `main` still has the Python
and the main checkout `~/Developer/auto-speech` runs from it. After the merge, rollback means checking out
the last `main` commit that had Python (record its hash before merging; on 2026-12-01 it was `d02b0f0`)
into a worktree and pointing the rollback at it, with its `.venv` still present.

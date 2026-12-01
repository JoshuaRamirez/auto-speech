"""pytest entry: the suite is silent unless AUTO_SPEECH_TEST_REAL_AUDIO=1 (see quiet_audio.py),
and runs as tests/run_all.sh runs it: private stores, and no Claude session of
the shell it was started from (a line would carry that session's id)."""

from __future__ import annotations

import isolation  # noqa: F401,E402,I001  -- before any auto-speech module: private stores only (#m1030-1241-6e0a)
import os
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from quiet_audio import ensure_quiet  # noqa: E402

ensure_quiet()

for _name in ("CLAUDE_CODE_SESSION_ID", "CLAUDE_SESSION_ID"):
    os.environ.pop(_name, None)   # as tests/run_all.sh does


# -- one environment per test file, as tests/run_all.sh gives -----------------
#
# run_all.sh runs each test file in its own process. pytest imports every file
# first, in one process, and several set their private folders in os.environ
# as they are imported (test_playback_cannot_hang, test_mcp_server, ...): the
# last one imported won for every file, and tests that passed alone failed
# together. Each file's environment is taken as its import left it, the
# shared one is put back after the import, and while a file's tests run they
# have their own file's environment again.

import pytest  # noqa: E402

_ENV_AFTER_IMPORT: dict[str, dict[str, str]] = {}


@pytest.hookimpl(hookwrapper=True)
def pytest_make_collect_report(collector):  # noqa: ANN001, ANN201
    if not isinstance(collector, pytest.Module):
        yield
        return
    before = dict(os.environ)
    yield
    _ENV_AFTER_IMPORT[str(collector.path)] = dict(os.environ)
    os.environ.clear()
    os.environ.update(before)


@pytest.fixture(autouse=True, scope="module")
def _the_files_own_environment(request):  # noqa: ANN001, ANN201
    own = _ENV_AFTER_IMPORT.get(str(request.path))
    if own is None:
        yield
        return
    saved = dict(os.environ)
    os.environ.clear()
    os.environ.update(own)
    try:
        yield
    finally:
        os.environ.clear()
        os.environ.update(saved)

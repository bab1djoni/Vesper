"""Run with python3 Checks/cancellation.py Vesper.app to exercise SIGTERM during engine I/O."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import signal
import subprocess
import sys
import tempfile
import time


def alive(pid):
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    return True


def check(helper, op):
    with tempfile.TemporaryDirectory() as td:
        folder = Path(td)
        process = folder / "vesper-sources"
        shutil.copy2(helper, process)
        child = folder / "vesper-engine"
        child.write_text('#!/bin/sh\necho $$ >> "$HOME/pids"\nexec /bin/sleep 8\n')
        child.chmod(0o755)
        url = "https://w140.zona.plus/search/Test"
        raw = folder / "raw"
        raw.mkdir()
        record = dict(url=url, saved=int(time.time() * 1000), body="<html></html>")
        (raw / (hashlib.sha256(url.encode()).hexdigest() + ".json")).write_text(json.dumps(record))
        env = dict(HOME=td, TMPDIR=td, VESPER_CATALOG_CACHE=td)
        film = dict(id="num-movie-12", title="Test", year=2020, series=False, anime=op == "sources",
                    original="", poster="", backdrop="", overview="", rating=1)
        request = dict(op=op, film=film, section="search", query="Test", page=1)
        marker = folder / "pids"
        with subprocess.Popen([process], cwd=td, env=env, stdin=subprocess.PIPE,
                              stdout=subprocess.DEVNULL) as p:
            p.stdin.write(json.dumps(request).encode() + b"\n")
            p.stdin.close()
            for _ in range(250):
                if p.poll() is not None or (marker.exists() and marker.stat().st_size):
                    break
                time.sleep(.01)
            if p.poll() is None:
                p.terminate()
            p.wait(5)
        time.sleep(.25)
        ids = [int(x) for x in marker.read_text().split()] if marker.exists() else []
        stale = [pid for pid in ids if alive(pid)]
        print(op, "children", len(ids), "remaining", len(stale))
        for pid in stale:
            os.kill(pid, signal.SIGTERM)
        return bool(ids) and not stale


if __name__ == "__main__":
    binary = Path(sys.argv[1])
    if binary.is_dir():
        binary = binary / "Contents/MacOS/vesper-sources"
    results = [check(binary, op) for op in ("path", "gallery", "catalog", "sources")]
    sys.exit(0 if all(results) else 1)

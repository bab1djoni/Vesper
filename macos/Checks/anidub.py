"""Run with python3 Checks/anidub.py /path/to/vesper-sources."""
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile


def engine():
    request = json.load(sys.stdin)
    master = "/s11/" + "a" * 32
    rows = []
    if request["provider"] == "anidub":
        for height, name in [(1080, "fhd"), (720, "hd")]:
            if request["mode"] == "refresh" and (
                request["height"] != height or Path(str(height)).exists()
            ):
                continue
            rows.append(dict(provider="anidub", voice="AniDUB", master=master, height=height,
                             url=f"https://cdn1.anivids.link/vod7{master}/{name}.mp4/chunk.m3u8"))
    print(json.dumps(dict(streams=rows)))


def check(helper):
    film = dict(id="film", title="Test", original="", year=2021, series=False, anime=True,
                poster="", backdrop="", overview="", rating=1)
    with tempfile.TemporaryDirectory() as td:
        folder = Path(td)
        process = folder / "vesper-sources"
        shutil.copy2(helper, process)
        child = folder / "vesper-engine"
        child.write_text(f"#!{sys.executable}\n" + Path(__file__).read_text())
        child.chmod(0o755)
        for failed in [(), (1080,), (720,), (720, 1080)]:
            for height in (720, 1080):
                marker = folder / str(height)
                if height in failed:
                    marker.touch()
                else:
                    marker.unlink(missing_ok=True)
            output = subprocess.check_output(
                [process], cwd=td, input=json.dumps(dict(op="sources", film=film)) + "\n",
                env=dict(HOME=td, TMPDIR=td, VESPER_CATALOG_CACHE=td), text=True, timeout=20)
            replies = [json.loads(line) for line in output.splitlines()]
            actual = [s["height"] for r in replies for s in r.get("sources", [])]
            assert actual == [h for h in (1080, 720) if h not in failed], (failed, replies)
            assert any(r.get("error") for r in replies) == (len(failed) == 2), replies
            print("PASS", failed, actual)


if Path(__file__).name == "vesper-engine":
    engine()
else:
    check(sys.argv[1])

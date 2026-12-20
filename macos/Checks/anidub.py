"""Run with python3 Checks/anidub.py /path/to/vesper-sources /path/to/source-checks."""
import base64
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile


def engine():
    folder = Path(__file__).resolve().parent
    line = sys.stdin.buffer.readline()
    request = json.loads(line)
    if request["op"] == "aniliberty":
        document = sys.stdin.buffer.read(request["releaseBytes"])
        result = subprocess.check_output([str(Path.cwd() / "real-engine")], input=line + document, timeout=5)
        sys.stdout.buffer.write(result)
        return
    master = "/s11/" + "a" * 32
    rows = []
    if request["provider"] == "desktop":
        assert request["mode"] == "resolve" and request["query"]["season"] == 0
        assert request["query"]["minutes"] == 150
        rows.append(dict(provider="rutube", voice="voice", key="42", height=720, seconds=5500, rank=2,
                         url="https://cache.rtbcdn.ru/test.m3u8"))
    if request["provider"] == "anidub":
        if request["mode"] == "refresh":
            with (folder / "calls").open("a") as log:
                print(request["height"], request["userAgent"], file=log)
        for height, name in [(1080, "fhd"), (720, "hd")]:
            if request["mode"] == "refresh" and (
                request["height"] != height or (folder / str(height)).exists()
            ):
                continue
            rows.append(dict(provider="anidub", voice="AniDUB", master=master, height=height,
                             url=f"https://cdn1.anivids.link/vod7{master}/{name}.mp4/chunk.m3u8"))
    print(json.dumps(dict(streams=rows)))


def check(helper, driver):
    film = dict(id="film", title="Test", original="", year=2021, series=False, anime=True,
                poster="", backdrop="", overview="", rating=1)
    with tempfile.TemporaryDirectory() as td:
        folder = Path(td) / "bin"
        folder.mkdir()
        swift = folder / "source-checks"
        shutil.copy2(driver, swift)
        process = folder / "vesper-sources"
        shutil.copy2(helper, process)
        child = folder / "vesper-engine"
        child.write_text(f"#!{sys.executable}\n" + Path(__file__).read_text())
        child.chmod(0o755)
        (folder / "real-engine").symlink_to(Path(helper).resolve().with_name("vesper-engine"))
        # No catalog helper is available while resolving a direct film.
        process.rename(folder / "disabled")
        direct = json.loads(subprocess.check_output([swift], input=b"{}", cwd=td, timeout=10,
                                                    env=dict(HOME=td, TMPDIR=td, VESPER_CATALOG_CACHE=td)))
        assert direct["sources"][0]["provider"] == "RUTUBE" and direct["sources"][0]["key"] == "42"
        assert direct["sources"][0]["note"] == "92 мин вместо 150 мин"
        (folder / "disabled").rename(process)
        print("PASS direct provider without vesper-sources")
        for failed in [(), (1080,), (720,), (720, 1080)]:
            for height in (720, 1080):
                marker = folder / str(height)
                if height in failed:
                    marker.touch()
                else:
                    marker.unlink(missing_ok=True)
            def run(**request):
                output = subprocess.check_output(
                    [swift if request["op"] == "prepare" else process], cwd=folder, input=json.dumps(request) + "\n",
                    env=dict(HOME=td, TMPDIR=td, VESPER_CATALOG_CACHE=td), text=True, timeout=20)
                return [json.loads(line) for line in output.splitlines()]

            calls = folder / "calls"
            calls.unlink(missing_ok=True)
            replies = run(op="sources", film=film)
            rows = [s for r in replies for s in r.get("sources", [])]
            assert [s["height"] for s in rows] == [1080, 720], replies
            assert not calls.exists()
            for row in rows:
                height = row["height"]
                results = run(op="prepare", selected=row, download=height == 720)
                if height in failed:
                    assert results[0].get("error"), results
                else:
                    ready = results[0]["sources"][0]
                    assert ready["height"] == height and ready["master"] == row["master"], results
            logged = calls.read_text().splitlines()
            assert [s.split()[0] for s in logged] == ["1080", "720"], logged
            assert logged[1].endswith("Vesper/1.8.6 Windows"), logged
            print("PASS selected only", failed)

        # Send a document larger than the command limit through the real helper and Rust parser.
        film["liberty"] = 42
        release = dict(id=42, year=2021, type=dict(value="MOVIE"), is_blocked_by_geo=False,
                       is_blocked_by_copyrights=False, description="x" * 80000,
                       episodes=[dict(release_id=42, ordinal=1, hls_720="https://cache.libria.fun/test.m3u8")])
        for blocked in (False, True):
            release["is_blocked_by_geo"] = blocked
            encoded = base64.b64encode(json.dumps(release).encode()).decode()
            replies = run(op="sources", film=film, release=encoded)
            heights = [s["height"] for r in replies for s in r.get("sources", []) if s["provider"] == "aniliberty"]
            assert heights == ([] if blocked else [720]), replies
        print("PASS shared release and availability")


if Path(__file__).name == "vesper-engine":
    engine()
else:
    check(sys.argv[1], sys.argv[2])

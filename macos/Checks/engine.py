"""Run the Swift adapters and the engine against local fixtures only."""
import hashlib
import os
import time
import json
from pathlib import Path
import shutil
import subprocess
import struct
import sys
import tempfile


def engine(request):
    folder = Path(__file__).resolve().parent
    if (folder / "delay").exists():
        (folder / "pid").write_text(str(os.getpid()))
        time.sleep(20)
        return
    if request["op"] in ("sources", "gallery"):
        if request["op"] == "sources":
            assert request["film"]["anime"]
            request = dict(provider="anidub", mode="resolve")
        else:
            assert request["op"] == "gallery"
            print(json.dumps(dict(images=["https://img-vibio.imgzona.video/1/1000/frame00001.jpg"])))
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
    if request["mode"] == "resolve" and request["provider"] == "anidub":
        for row in rows:
            row["key"] = row["provider"]
        print(json.dumps(dict(sources=rows)))
    else:
        print(json.dumps(dict(streams=rows)))


def check(binary, driver):
    with tempfile.TemporaryDirectory() as td:
        folder = Path(td) / "bin"
        folder.mkdir()
        swift = folder / "source-checks"
        shutil.copy2(driver, swift)
        child = folder / "vesper-engine"
        shutil.copy2(binary, child)
        env = dict(HOME=td, TMPDIR=td, VESPER_CATALOG_CACHE=td)
        def run(**request):
            output = subprocess.check_output([swift], cwd=td, input=json.dumps(request) + "\n",
                                             env=env, text=True, timeout=8)
            return output.strip()
        fixture = Path(__file__).resolve().parents[2] / "engine/session-v1.json"
        subprocess.run([swift, fixture], cwd=td, env=env, timeout=8, check=True)
        print("PASS shared session fixtures")
        assert run(op="path") == "/movies/test"
        scope = "q=|p=1|f=s0,e0,r0,o0,w0,i,x,y,n"
        key = hashlib.sha256(("movies|" + scope).encode()).hexdigest()
        film = dict(id="zona/movies/test", title="Cached", original="", poster="", backdrop="",
                    overview="", series=False, anime=False, year=2021, episodes=0, season=1,
                    liberty=0, shiki=0, minutes=90, rating=8, genres=[], countries=[])
        record = dict(version=3, section="movies", query=scope, saved=int(time.time()*1000),
                      hasMore=True, items=[film])
        results = Path(td) / "results"
        results.mkdir()
        (results / (key+".json")).write_text(json.dumps(record))
        request = b'{"op":"catalog","section":"movies"}'
        response = subprocess.check_output([child,"session-v1"], input=struct.pack("!II",0,len(request))+request,
                                           env=env, timeout=3).splitlines()
        assert len(response) == 2 and json.loads(response[0])["items"] == [film] and json.loads(response[1]) == {"end": True}
        print("PASS real engine, path and v3 catalog cache")
        child.unlink()
        child.write_text(f"#!{sys.executable}\n" + Path(__file__).read_text())
        child.chmod(0o755)
        assert run(op="gallery") == "1"
        (folder / "delay").touch()
        for op in ("catalog", "gallery", "path", "sources"):
            assert json.loads(run(op=op, cancel=True)).get("error")
            marker = folder / "pid"
            pid = int(marker.read_text())
            marker.unlink()
            for _ in range(100):
                try:
                    os.kill(pid, 0)
                except ProcessLookupError:
                    break
                time.sleep(.01)
            else:
                raise AssertionError(f"child process still running after cancellation of {op}")
        (folder / "delay").unlink()
        print("PASS cancellation of four operations")
        direct = json.loads(subprocess.check_output([swift], input=b"{}", cwd=td, timeout=10,
                                                    env=dict(HOME=td, TMPDIR=td, VESPER_CATALOG_CACHE=td)))
        assert direct["sources"][0]["provider"] == "RUTUBE" and direct["sources"][0]["key"] == "42"
        assert direct["sources"][0]["note"] == "92 мин вместо 150 мин"
        row = dict(direct["sources"][0], expiresAt=0, url="https://cache.rtbcdn.ru/expired.m3u8")
        for download in (False, True):
            renewed = json.loads(run(selected=row, download=download))["sources"][0]
            assert renewed["url"] == direct["sources"][0]["url"] and renewed["expiresAt"] > 0
            assert json.loads(run(selected=dict(row, key="other"), download=download)).get("error")
        print("PASS direct provider and exact expired link refresh for playback and downloads")
        for failed in [(), (1080,), (720,), (720, 1080)]:
            for height in (720, 1080):
                marker = folder / str(height)
                if height in failed:
                    marker.touch()
                else:
                    marker.unlink(missing_ok=True)
            calls = folder / "calls"
            calls.unlink(missing_ok=True)
            rows = json.loads(run(op="sources"))["sources"]
            assert [s["height"] for s in rows] == [1080, 720], rows
            assert not calls.exists()
            for row in rows:
                height = row["height"]
                results = [json.loads(run(op="prepare", selected=row, download=height == 720))]
                if height in failed:
                    assert results[0].get("error"), results
                else:
                    ready = results[0]["sources"][0]
                    assert ready["height"] == height and ready["master"] == row["master"], results
            logged = calls.read_text().splitlines()
            assert [s.split()[0] for s in logged] == ["1080", "720"], logged
            assert logged[1].endswith("Vesper/2.5.10 Windows"), logged
            print("PASS selected only", failed)


if Path(__file__).name == "vesper-engine":
    assert sys.argv[1:] == ["session-v1"]
    while header := sys.stdin.buffer.read(8):
        tag, size = struct.unpack("!II", header)
        assert tag == 0
        engine(json.loads(sys.stdin.buffer.read(size)))
        print('{"end":true}', flush=True)
else:
    check(sys.argv[1], sys.argv[2])

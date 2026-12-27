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
    if request["op"] == "release":
        (folder / "release").touch()
        print(json.dumps(dict(id=7)))
        return
    if request["op"] in ("sources", "gallery"):
        if request["op"] == "sources":
            assert request["film"]["anime"]
            if request.get("studio") == "animego":
                assert request["film"]["id"] == "/anime/7" and request["film"]["liberty"] == 7
                assert request["film"]["season"] == request["season"] == 2 and request["episode"] == 3
                print(json.dumps(dict(sources=[dict(provider="animego", voice="JAM", key="animego", height=720,
                                                    url="https://test.ya-low1.site/ab/Abc12345678/master.m3u8")])))
                return
            request = dict(provider="anidub", mode="resolve")
        else:
            assert request["op"] == "gallery"
            print(json.dumps(dict(images=["https://img-vibio.imgzona.video/1/1000/frame00001.jpg"])))
            return
    master = "/s11/" + "a" * 32
    rows = []
    publication = dict(provider="rutube", key="42", voice="", channel="studio", seconds=5500)
    chosen = dict(provider="rutube", voice="voice", key="42", height=720, seconds=5500, rank=2,
                  url="https://cache.rtbcdn.ru/test.m3u8")
    if request["provider"] == "desktop":
        assert request["mode"] == "resolve" and request["query"]["season"] == 0 and request["progressive"]
        assert request["query"]["minutes"] == 150
        first = dict(chosen, publication=publication)
        print(json.dumps(dict(preview=True, streams=[first])), flush=True)
        if (folder / "incomplete").exists():
            return
        rows = [dict(first, height=1080, url="https://cache.rtbcdn.ru/1080.m3u8"), first]
    if request["provider"] == "rutube":
        assert request["mode"] == "extract" and request["source"] == publication
        assert request["query"]["minutes"] == 150 and "progressive" not in request
        (folder / "extracted").touch()
        rows = [dict(chosen, height=1080, url="https://cache.rtbcdn.ru/1080.m3u8"), chosen]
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


def torrent(cmd):
    folder = Path(__file__).resolve().parent
    if cmd["op"] == "search":
        rows = [dict(id=str(n), title="Test", height=720, codec="", audio="", bytes=10, seeds=40,
                     key=str(n)*40) for n in range(1,10)]
        print(json.dumps(dict(results=rows)))
        return
    if cmd["op"] == "probe":
        number = cmd["id"]
        assert cmd["selection"]["key"] == number*40 and cmd["query"]["title"] == "Test"
        with (folder / "probes").open("a") as log:
            print(number, os.getpid(), file=log)
        if number in ("7","8"):
            time.sleep(20)
            return
        if number == "1":
            time.sleep(.8)
        reply = {"1":True, "2":True, "3":"true", "4":False}
        if number in reply:
            print(json.dumps(dict(verified=reply[number])))
        elif number == "6":
            print('{"error":"metadata"}')
        return
    assert cmd["op"] == "play" and os.environ["VESPER_PROGRESS"] == "1"
    time.sleep(.15)
    print('{"torrent":"search"}\n{"torrent":', end="", file=sys.stderr, flush=True)
    time.sleep(.1)
    print('"metadata"}', file=sys.stderr, flush=True)
    time.sleep(.6)
    print('{"error":"metadata"}', flush=True)


def stopped(pid):
    for _ in range(100):
        try:
            os.kill(pid, 0)
        except ProcessLookupError:
            return
        time.sleep(.01)
    raise AssertionError(f"child process {pid} still running after cancellation")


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
        progress = run(op="torrent-progress")
        assert progress == "search,metadata", repr(progress)
        print("PASS torrent progress while waiting for metadata")
        assert run(op="torrent-probes") == "passed"
        probes = [s.split() for s in (folder / "probes").read_text().splitlines()]
        assert sorted(n for n, _ in probes) == list("12345678"), probes
        for _, pid in probes:
            stopped(int(pid))
        print("PASS verified rows, bounded probes, cancellation and rejected invalid replies")
        assert run(op="gallery") == "1"
        (folder / "delay").touch()
        for op in ("catalog", "gallery", "path", "sources"):
            assert json.loads(run(op=op, cancel=True)).get("error")
            marker = folder / "pid"
            pid = int(marker.read_text())
            marker.unlink()
            stopped(pid)
        (folder / "delay").unlink()
        print("PASS cancellation of four operations")
        direct = json.loads(subprocess.check_output([swift], input=b"{}", cwd=td, timeout=10,
                                                    env=dict(HOME=td, TMPDIR=td, VESPER_CATALOG_CACHE=td)))
        assert [s["height"] for s in direct["sources"]] == [1080, 720]
        first = direct["sources"][1]
        assert direct["previews"] == [[first]]  # the original deadline survives reordering
        assert first["provider"] == "RUTUBE" and first["key"] == "42"
        assert first["rank"] == 2 and first["note"] == "92 мин вместо 150 мин"
        (folder / "incomplete").touch()
        assert json.loads(run()).get("error")
        (folder / "incomplete").unlink()
        row = dict(first, expiresAt=0, url="https://cache.rtbcdn.ru/expired.m3u8")
        for download in (False, True):
            renewed = json.loads(run(selected=row, download=download))["sources"][0]
            (folder / "extracted").unlink()
            assert renewed["url"] == first["url"] and renewed["expiresAt"] > 0
            assert renewed["publication"] == first["publication"]
            assert json.loads(run(selected=dict(row, key="other"), download=download)).get("error")
            assert json.loads(run(selected=dict(row, voice="other"), download=download)).get("error")
        anime = dict(provider="animego", key="animego", voice="JAM", height=720, expiresAt=0,
                     url="https://test.ya-low1.site/ab/Expired12345/master.m3u8")
        assert "Abc12345678" in json.loads(run(selected=anime))["sources"][0]["url"]
        print("PASS progressive snapshots and exact expired link refresh for playback and downloads")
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
            assert not (folder / "release").exists()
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
            assert logged[1].endswith("Vesper/2.5.12 Windows"), logged
            print("PASS selected only", failed)


if Path(__file__).name == "vesper-engine":
    if not sys.argv[1:]:
        torrent(json.loads(sys.stdin.readline()))
        sys.exit()
    assert sys.argv[1:] == ["session-v1"]
    while header := sys.stdin.buffer.read(8):
        tag, size = struct.unpack("!II", header)
        assert tag == 0
        engine(json.loads(sys.stdin.buffer.read(size)))
        print('{"end":true}', flush=True)
else:
    check(sys.argv[1], sys.argv[2])

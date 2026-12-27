"""Generate Vesper engine notices from the local Cargo cache. Run with --check in CI."""
import argparse
import json
import subprocess
from collections import defaultdict
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
ASSETS = ROOT / "app/src/main/assets/licenses"
OUTPUTS = (ROOT / "windows/LICENSE-ENGINE.txt", ASSETS / "engine.txt")
TARGETS = (
    "aarch64-apple-darwin", "x86_64-pc-windows-gnu", "x86_64-pc-windows-gnullvm",
    "aarch64-linux-android", "armv7-linux-androideabi", "i686-linux-android",
    "x86_64-linux-android",
)


def packages():
    crates = {}
    for target in TARGETS:
        output = subprocess.check_output(
            ["cargo", "metadata", "--offline", "--locked", "--format-version", "1",
             "--filter-platform", target], cwd=ROOT / "engine/torrent")
        for pkg in json.loads(output)["packages"]:
            if pkg["source"] is None:
                continue
            if pkg["source"] != "registry+https://github.com/rust-lang/crates.io-index":
                raise ValueError(f"Check source URL for {pkg['id']}")
            crates[pkg["name"], pkg["version"]] = pkg
    return dict(sorted(crates.items()))


def render():
    crates = packages()
    # These archives declare licenses but omit the full texts.
    fallback = {
        ("selectors", "0.31.0"): ("cssparser", "LICENSE"),
        ("mac", "0.1.1"): ("sync_wrapper", "LICENSE"),
        ("match_token", "0.35.0"): ("sync_wrapper", "LICENSE"),
        ("fxhash", "0.2.1"): ("sync_wrapper", "LICENSE"),
        # The target crate references both license files in the winapi-rs root.
        ("winapi-x86_64-pc-windows-gnu", "0.4.0"): ("winapi", "LICENSE-APACHE", "LICENSE-MIT"),
    }
    dirs = {name: Path(pkg["manifest_path"]).parent for (name, _), pkg in crates.items()}
    notices = defaultdict(list)
    index = [
        "Vesper. Лицензии движка и инструментов его сборки",
        "Ссылки ниже ведут на архивы исходного кода указанных версий без изменений.",
        "Набор зависимостей различается в зависимости от платформы.",
        "",
    ]
    rust = (ASSETS / "rust.txt").read_text(encoding="utf-8").split("\n\nbitflags ", 1)[0]
    index.extend([rust.strip(), ""])
    for key, pkg in crates.items():
        name, version = key
        source = f"https://crates.io/api/v1/crates/{name}/{version}/download"
        label = f"{name} {version}"
        index.append(f"{label}   {pkg['license']}   {source}")
        base = Path(pkg["manifest_path"]).parent
        files = sorted(p for p in base.rglob("*") if p.is_file() and p.name.lower().startswith(
            ("license", "licence", "notice", "copyright", "copying", "unlicense")))
        if not files:
            if key not in fallback:
                raise ValueError(f"No notice in {label}. Review its license before distributing.")
            crate, *filenames = fallback[key]
            files = [dirs[crate] / filename for filename in filenames]
            if name == "fxhash":
                index.append((base / "lib.rs").read_text(encoding="utf-8").split("\n\n", 1)[0])
        for path in files:
            text = path.read_text(encoding="utf-8")
            text = "\n".join(line.rstrip().expandtabs() for line in text.splitlines()).strip()
            filename = path.relative_to(base).as_posix() if path.is_relative_to(base) else path.name
            notices[text].append(f"{label}   {filename}")
    for text, labels in notices.items():
        index.extend(["", "=" * 70, *labels, "", text])
    return ("\n".join(index) + "\n").encode("utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="Fail if the packaged notices differ")
    check = parser.parse_args().check
    contents = render()
    for path in OUTPUTS:
        if check:
            if path.read_bytes() != contents:
                raise SystemExit(f"Out of date: {path.relative_to(ROOT)}")
        else:
            path.write_bytes(contents)

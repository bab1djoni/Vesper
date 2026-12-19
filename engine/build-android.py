"""Build the Android executable for each ABI and package it as libvesper.so."""
import argparse
import os
import platform
import shutil
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
ABIS = {
    "arm64-v8a": "aarch64-linux-android",
    "armeabi-v7a": "armv7-linux-androideabi",
    "x86": "i686-linux-android",
    "x86_64": "x86_64-linux-android",
}


def build(ndk, abi):
    system = platform.system().lower()
    tools = ndk / "toolchains/llvm/prebuilt" / (system + "-x86_64") / "bin"
    target = ABIS[abi]
    name = target.replace("-", "_")
    clang = target.replace("armv7-", "armv7a-") + "23-clang"
    cc = tools / (clang + (".cmd" if system == "windows" else ""))
    ar = tools / ("llvm-ar.exe" if system == "windows" else "llvm-ar")
    if not cc.is_file() or not ar.is_file():
        raise SystemExit(f"Проверьте Android NDK. Не найден компилятор {cc} или {ar}")
    project = ROOT / "engine/torrent"
    output = Path(os.environ.get("CARGO_TARGET_DIR", project / "target")).resolve()
    env = os.environ.copy()
    # Rust includes crate paths in panic locations, even in stripped binaries.
    cargo_home = Path(env.get("CARGO_HOME", Path.home() / ".cargo")).resolve()
    rustflags = [
        "-C", "link-arg=-Wl,-z,max-page-size=16384",
        f"--remap-path-prefix={ROOT}=/vesper",
        f"--remap-path-prefix={output}=/target",
        f"--remap-path-prefix={cargo_home}=/cargo",
    ]
    env.update({
        "CC_" + name: str(cc),
        "AR_" + name: str(ar),
        "CARGO_TARGET_" + name.upper() + "_LINKER": str(cc),
        "CARGO_ENCODED_RUSTFLAGS": "\x1f".join(rustflags),
    })
    subprocess.run(["cargo", "build", "--locked", "--release", "--bin", "vesper-engine",
                    "--target-dir", output, "--target", target], cwd=project, env=env, check=True)
    dest = ROOT / "app/src/main/jniLibs" / abi / "libvesper.so"
    dest.parent.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(output / target / "release/vesper-engine", dest)
    print(f"{abi}: {dest.stat().st_size} байт")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ndk", default=os.environ.get("ANDROID_NDK_HOME"))
    parser.add_argument("--abis", nargs="+", choices=ABIS, default=list(ABIS))
    args = parser.parse_args()
    if not args.ndk:
        parser.error("Укажите --ndk или ANDROID_NDK_HOME")
    for abi in args.abis:
        build(Path(args.ndk).resolve(), abi)

"""Link the Rust decisions into JNI, either for local JVM tests or for the APK."""
import argparse
import os
import platform
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
CORE = ROOT / "engine/torrent/src/playback"
ABIS = {
    "arm64-v8a": "aarch64-linux-android",
    "armeabi-v7a": "armv7-linux-androideabi",
    "x86": "i686-linux-android",
    "x86_64": "x86_64-linux-android",
}


def link(dest, java=None, ndk=None, target=None):
    system = platform.system().lower()
    env = os.environ.copy()
    cargo_dir = Path(env.get("CARGO_TARGET_DIR", ROOT / "engine/torrent/target")).resolve()
    cargo = ["cargo", "build", "--release", "--locked", "--manifest-path", CORE / "Cargo.toml",
             "--target-dir", cargo_dir]
    output = "libvesper_playback.so"
    flags = ["-shared", "-fPIC"]
    lib = "libvesper_playback.a"
    if target:
        tools = ndk / "toolchains/llvm/prebuilt" / (system + "-x86_64") / "bin"
        name = target.replace("armv7-", "armv7a-") + "23-clang"
        cc = tools / (name + (".cmd" if system == "windows" else ""))
        if not cc.is_file():
            raise SystemExit(f"Android NDK compiler missing: {cc}")
        cargo.extend(["--target", target])
        env["CARGO_TARGET_" + target.replace("-", "_").upper() + "_LINKER"] = str(cc)
        cargo_home = Path(env.get("CARGO_HOME", Path.home() / ".cargo")).resolve()
        env["CARGO_ENCODED_RUSTFLAGS"] = "\x1f".join([
            f"--remap-path-prefix={ROOT}=/vesper", f"--remap-path-prefix={cargo_dir}=/target",
            f"--remap-path-prefix={cargo_home}=/cargo"])
        cargo_dir = cargo_dir / target
        flags.extend(["-Wl,-z,max-page-size=16384,--exclude-libs,ALL,--gc-sections,-z,defs", "-s"])
    else:
        cc = os.environ.get("CC", "cc")
        include = java / "include"
        flags.extend(["-I", include, "-I", include / ("win32" if system == "windows" else system)])
        if system == "darwin":
            output = "libvesper_playback.dylib"
        if system == "windows":
            output = "vesper_playback.dll"
            lib = "vesper_playback.lib"
            cc = os.environ.get("CC", "clang")
    dest.mkdir(parents=True, exist_ok=True)
    subprocess.run(cargo, env=env, check=True)
    command = [cc, *flags, CORE / "jni.c", cargo_dir / "release" / lib, "-o", dest / output]
    if system == "windows" and not target:
        command.extend(["-ladvapi32", "-lws2_32", "-luserenv", "-lbcrypt", "-lntdll"])
    else:
        command.extend(["-ldl", "-lm"])
    subprocess.run(command, cwd=dest, check=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--java", type=Path)
    source.add_argument("--ndk", type=Path)
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    if args.java:
        link(args.out.resolve(), java=args.java.resolve())
    else:
        for abi, triple in ABIS.items():
            link(args.out.resolve() / abi, ndk=args.ndk.resolve(), target=triple)

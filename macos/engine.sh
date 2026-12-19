#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
w="${VESPER_BUILD:-$PWD/.work}"
export TMPDIR="$w" CARGO_HOME="$w/cargo" CARGO_TARGET_DIR="$w/target"
export PATH="$w/rust/bin:$PATH"
mkdir -p "$w"
if ! command -v cargo >/dev/null || ! rustc -vV | grep 'host: aarch64-apple-darwin' >/dev/null; then
  (
    cd "$w"
    curl -fsSL --retry 2 https://static.rust-lang.org/dist/channel-rust-1.94.0.toml -o rust.toml
    for part in cargo rust-std rustc; do
      info=$(grep -F -A5 "[pkg.$part.target.aarch64-apple-darwin]" rust.toml)
      url=$(echo "$info" | awk -F '"' '/^xz_url/ {print $2}')
      hash=$(echo "$info" | awk -F '"' '/^xz_hash/ {print $2}')
      curl -fsSL --retry 2 "$url" -o pkg.tar.xz
      echo "$hash  pkg.tar.xz" | LC_ALL=en_US.UTF-8 shasum -a 256 -c -
      dir=$(basename "$url" .tar.xz)
      tar xf pkg.tar.xz
      "./$dir/install.sh" --prefix="$w/rust" --disable-ldconfig
      rm -rf "./$dir" pkg.tar.xz
    done
  )
fi
# Keep the local checkout and Cargo cache paths out of panic messages.
export CARGO_ENCODED_RUSTFLAGS="--remap-path-prefix=$(cd .. && pwd)=/vesper"$'\x1f'"--remap-path-prefix=$w=/build"
cargo build -j 3 --manifest-path ../engine/torrent/Cargo.toml --release --locked --bin vesper-engine
cp "$w/target/release/vesper-engine" "$w/vesper-engine"
cargo build -j 3 --manifest-path ../engine/torrent/Cargo.toml --release --locked -p vesper-playback

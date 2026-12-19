#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
w="${VESPER_BUILD:-$PWD/.work}"
export TMPDIR="$w" LC_ALL=en_US.UTF-8
mkdir -p "$w"
archive=VLCKit-3.7.3-319ed2c0-79128878.tar.xz
if [[ ! -f "$w/vlc.tar.xz" ]]; then
    curl -fsSL --retry 2 "https://download.videolan.org/pub/cocoapods/prod/$archive" -o "$w/vlc.tar.xz"
fi
echo "019afdae4e2e2d0f3ac325fac8f7ba0af25dca70b9d157df7d60db88e0be8e5d  $w/vlc.tar.xz" | shasum -a 256 -c -
tar xf "$w/vlc.tar.xz" -C "$w"
sourceKit="$w/VLCKit - binary package"
framework="$sourceKit/VLCKit.xcframework/macos-arm64_x86_64/VLCKit.framework"
dest="$w/Vesper.app/Contents/Frameworks"
mkdir -p "$dest" "$w/Vesper.app/Contents/Resources"
cp "$sourceKit/COPYING.txt" "$w/Vesper.app/Contents/Resources/VLCKit-LICENSE.txt"
# Compile against the SDK, ship only the arm64 runtime.
ln -sfn "$(dirname "$framework")" "$w/Kit"
ditto --arch arm64 "$framework" "$dest/VLCKit.framework"
cd "$dest/VLCKit.framework"
rm -rf Headers Modules PrivateHeaders Versions/A/Headers Versions/A/Modules Versions/A/PrivateHeaders
codesign --force --sign - .

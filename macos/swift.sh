#!/bin/bash
set -eu
cd "$(dirname "$0")"
export TMPDIR="${VESPER_BUILD:-$PWD/.work}"
mkdir -p "$TMPDIR"
: > "$TMPDIR/empty"
printf '{"version":0,"roots":[{"type":"file","name":"%s/usr/include/swift/module.modulemap","external-contents":"%s/empty"}]}' "$(xcode-select -p)" "$TMPDIR" > "$TMPDIR/map.json"
for file in "$@"; do
    if [[ "$file" == Library.swift ]]; then
        set -- EngineSession.swift PlaybackCore.swift -import-objc-header ../engine/torrent/src/playback/PlaybackCore.h \
            "$TMPDIR/target/release/libvesper_playback.a" "$@"
        break
    fi
done
exec swiftc -target arm64-apple-macos15.0 -module-cache-path "$TMPDIR/modules" -vfsoverlay "$TMPDIR/map.json" "$@"

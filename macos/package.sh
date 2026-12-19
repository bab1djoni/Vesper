#!/bin/bash
set -eu
cd "$(dirname "$0")"
w="${VESPER_BUILD:-$PWD/.work}"
export TMPDIR="$w"
app="$w/Vesper.app/Contents"
mkdir -p "$app/MacOS" "$app/Resources/ru.lproj"
cp Info.plist "$app/"
cp Resources/* "$app/Resources/"
cp ../windows/Unbounded.ttf "$app/Resources/unbounded.ttf"
cp ../windows/LICENSE-ENGINE.txt "$app/Resources/engine.txt"
for bin in vesper-engine vesper-sources; do
 cp "$w/$bin" "$app/MacOS/"
 codesign -fs - "$app/MacOS/$bin"
done
clang -arch arm64 -mmacosx-version-min=15.0 -I "$w/Kit/VLCKit.framework/Headers" \
    -F "$w/Kit" -framework VLCKit Remux.c -o "$app/MacOS/vesper-remux"
codesign -fs - "$app/MacOS/vesper-remux"
bash swift.sh -F "$w/Kit" -framework VLCKit ContainerMovie.swift Rewind.swift Catalog.swift Library.swift Sources.swift Design.swift Navigation.swift Vesper.swift Overview.swift Gallery.swift Filters.swift Downloads.swift Audio.swift Controls.swift Player.swift Torrent.swift "$@" -o "$app/MacOS/Vesper"
codesign -fs - "$w/Vesper.app"
codesign --verify --deep --strict "$w/Vesper.app"

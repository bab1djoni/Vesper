#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/.."
w="${VESPER_BUILD:-$PWD/.work}"
export TMPDIR="$w" LC_ALL=en_US.UTF-8
mkdir -p "$w"/{bin,Frameworks}
ditto "$w/Vesper.app/Contents/Frameworks/VLCKit.framework" "$w/Frameworks/VLCKit.framework"
printf '1\n00:00:00,000 --> 00:00:13,000\nVesper\n' >"$w/test.srt"
ffmpeg -v error -y -f lavfi -i color=c=navy:size=3840x2160:rate=5 -f lavfi -i sine=frequency=210 \
    -f lavfi -i sine=frequency=440 -i "$w/test.srt" -t 14 -map 0 -map 1 -map 2 -map 3 \
    -metadata:s:a:0 language=eng -metadata:s:a:1 language=rus -metadata:s:s:0 language=rus \
    -c:v libx264 -threads 2 -preset ultrafast -g 5 -c:a aac -c:s srt "$w/sample.mkv"
bash swift.sh -whole-module-optimization -F "$w/Kit" -framework VLCKit ContainerMovie.swift Rewind.swift Catalog.swift \
    Library.swift Sources.swift Design.swift Controls.swift Player.swift Torrent.swift Audio.swift Checks/container.swift -o "$w/bin/container"
codesign -fs - "$w/bin/container"
"$w/bin/container" "$w/sample.mkv"

folder=$(mktemp -d "$w/remux.XXXXXXXX")
cd "$folder"
ffmpeg -v error -i "$w/sample.mkv" -map 0:v -map 0:a:0 -codec copy -f mpegts input.ts
"$w/Vesper.app/Contents/MacOS/vesper-remux"
ffprobe -v error -show_entries stream=codec_name,width,height -of compact output.mp4 > streams.txt
grep -F 'codec_name=aac' streams.txt
grep -F 'codec_name=h264|width=3840|height=2160' streams.txt

ffmpeg -v error -i output.mp4 -map 0:a:0 -codec copy audio.mp4
cd - >/dev/null
bash swift.sh -whole-module-optimization -F "$w/Kit" -framework VLCKit ContainerMovie.swift Rewind.swift Catalog.swift \
    Library.swift Sources.swift Design.swift Controls.swift Player.swift Torrent.swift Audio.swift Filters.swift Downloads.swift \
    Checks/downloads.swift -o "$w/bin/downloads"
codesign -fs - "$w/bin/downloads"
"$w/bin/downloads" "$folder/output.mp4" "$folder/audio.mp4"

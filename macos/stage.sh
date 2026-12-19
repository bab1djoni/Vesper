#!/bin/bash
# Keep the shared source trees read-only. Only the macOS versions of the
# entry points and platform-specific services replace files during staging.
set -euo pipefail
cd "$(dirname "$0")"
w="${VESPER_BUILD:-$PWD/.work}"
case "$1" in
  engine)
    mkdir -p "$w/engine/torrent"
    cp ../engine/{go.mod,go.sum,*.go} "$w/engine/"
    cp -R ../engine/{catalog,stdnet} "$w/engine/"
    cp -R ../engine/torrent/{Cargo.toml,Cargo.lock,src} "$w/engine/torrent/"
    cp Engine/*.go "$w/engine/"
    ;;
  providers)
    out="$w/Providers"
    mkdir -p "$out"/{Anime,Catalog,Direct,Downloads}
    cp ../windows/Models.cs Providers/{Program.cs,Vesper.csproj} "$out/"
    for dir in Anime Catalog Direct; do
      cp "../windows/$dir/"*.cs "$out/$dir/"
    done
    cp ../windows/Downloads/{DownloadHttp,DownloadSources,SegmentedHls,SegmentedMp4,SegmentedNet,SegmentedTs,SegmentedVideo}.cs "$out/Downloads/"
    cp ../windows/Player/{PlaybackBridge,RewindSession,RewindStore}.cs "$out/"
    cp Providers/Catalog/*.cs "$out/Catalog/"
    cp Providers/Direct/*.cs "$out/Direct/"
    ;;
  *) exit 2 ;;
esac

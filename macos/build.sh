#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
if [[ -e Vesper.app || -L Vesper.app ]]; then
    echo "Vesper.app уже существует. Переместите старую сборку перед запуском." >&2
    exit 1
fi
export LC_ALL=en_US.UTF-8
work=$(mktemp -d "$PWD/.build.XXXXXXXX")
export VESPER_BUILD="$work" TMPDIR="$work"
cleanup() {
    if [[ -d "$work/go/pkg/mod" ]]; then chmod -R u+w "$work/go/pkg/mod"; fi
    rm -rf "$work"
}
trap cleanup EXIT
bash vlckit.sh
bash engine.sh
bash sources.sh
bash swift.sh Catalog.swift Tests.swift -o "$work/catalog-tests"
"$work/catalog-tests"
bash swift.sh Catalog.swift Library.swift LibraryTests.swift -o "$work/library-tests"
"$work/library-tests" "$work"
bash package.sh -O -whole-module-optimization
mv -n "$work/Vesper.app" .
echo "Готово — $PWD/Vesper.app"

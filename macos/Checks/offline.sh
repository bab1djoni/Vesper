#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/.."
work="${VESPER_BUILD:-$PWD/.work}"
bash swift.sh Catalog.swift Library.swift Sources.swift Torrent.swift Design.swift Tests.swift -o "$work/catalog-tests"
"$work/catalog-tests"
bash swift.sh Catalog.swift Library.swift LibraryTests.swift -o "$work/library-tests"
"$work/library-tests" "$work"
bash swift.sh Catalog.swift Library.swift Sources.swift Torrent.swift Checks/ProviderChecks.swift -o "$work/source-checks"
python3 Checks/engine.py "$work/vesper-engine" "$work/source-checks"

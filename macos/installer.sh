#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
export LC_ALL=en_US.UTF-8
app="${1:-$PWD/Vesper.app}"
info="$app/Contents/Info.plist"
version=$(plutil -extract CFBundleShortVersionString raw "$info")
build=$(plutil -extract CFBundleVersion raw "$info")
test "$(plutil -extract CFBundleIdentifier raw "$info")" = tv.vesper.desktop
codesign --verify --deep --strict "$app"
output="$PWD/Vesper-$version-macos-arm64.pkg"
if [[ -e "$output" || -L "$output" ]]; then
    echo "Файл уже существует — $output" >&2
    exit 1
fi
work=$(mktemp -d "$PWD/.build.pkg.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
export TMPDIR="$work"
mkdir "$work/root"
ditto "$app" "$work/root/Vesper.app"
# Never relocate the installation to a portable copy found by Launch Services.
pkgbuild --analyze --root "$work/root" "$work/components.plist"
plutil -replace 0.BundleIsRelocatable -bool NO "$work/components.plist"
plutil -replace 0.BundleIsVersionChecked -bool YES "$work/components.plist"
plutil -replace 0.BundleHasStrictIdentifier -bool YES "$work/components.plist"
plutil -replace 0.BundleOverwriteAction -string upgrade "$work/components.plist"
pkgbuild --root "$work/root" --component-plist "$work/components.plist" \
    --identifier tv.vesper.desktop.pkg --version "$version.$build" --install-location /Applications \
    "$work/Vesper-app.pkg"
productbuild --distribution Installer.xml --package-path "$work" "$work/Vesper.pkg"
pkgutil --expand-full "$work/Vesper.pkg" "$work/check"
payload="$work/check/Vesper-app.pkg/Payload"
codesign --verify --deep --strict "$payload/Vesper.app"
diff -qr "$app" "$payload/Vesper.app"
mv -n "$work/Vesper.pkg" "$output"
echo "Установщик готов — $output"

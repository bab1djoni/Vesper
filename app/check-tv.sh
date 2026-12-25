#!/usr/bin/env bash
# Run only on a fresh test AVD. StreamCheck is a custom Instrumentation runner.
set -euo pipefail
[[ "${ANDROID_SERIAL:-}" == emulator-* ]] || { echo "Select a test emulator with ANDROID_SERIAL"; exit 1; }
adb shell input keyevent KEYCODE_WAKEUP
adb shell wm dismiss-keyguard
adb install app/build/outputs/apk/debug/app-debug.apk
adb install app/build/outputs/apk/androidTest/debug/app-debug-androidTest.apk
report=$(mktemp)
trap 'rm -f "$report"' EXIT
# adb can exit successfully after a runner error. Missing media must not count as a pass.
if ! adb shell am instrument -w -r tv.luch.cinema.test/tv.luch.cinema.StreamCheck | tr -d '\r' | tee "$report" ||
   ! grep -qx 'INSTRUMENTATION_CODE: -1' "$report"; then
    # A process crash can leave only "shortMsg=Process crashed" in the report.
    adb logcat -b crash -d -t 80 || true
    adb shell dumpsys activity exit-info tv.luch.cinema || true
    adb logcat -b events -b main -b system -d | grep -Ei 'tv\.luch\.cinema|lmkd|lowmemorykiller|chromium.*(crash|fatal)' | tail -80 || true
    exit 1
fi
for check in home rewind session controls video player seeks; do
    grep -q "^INSTRUMENTATION_RESULT: $check=PASS" "$report" || { echo "Failed or missing $check"; exit 1; }
done

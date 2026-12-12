#!/usr/bin/env bash
# Explicitly owned emulator/device only. Does not create or stop emulators.
set -euo pipefail
cd "$(dirname "$0")"
serial=${1:?Usage: bash validate-device.sh <task-owned-serial>}
out="${CLOVER_ANDROID_DEVICE_LOG_DIR:-build/device-validation}"
mkdir -p "$out"
adb -s "$serial" get-state
package=com.everyonesoftware.clover.service
apk_root=service/build/outputs/apk
if [[ -n ${CLOVER_ANDROID_BUILD_ROOT:-} ]]; then apk_root="$CLOVER_ANDROID_BUILD_ROOT/service/outputs/apk"; fi
adb -s "$serial" install -r "$apk_root/debug/service-debug.apk"
adb -s "$serial" install -r "$apk_root/androidTest/debug/service-debug-androidTest.apk"
run_test() {
 local label=$1 package=$2 class=$3 expected=$4
 shift 4
 adb -s "$serial" shell am instrument -w -r -e class "$class" "$@" "$package.test/androidx.test.runner.AndroidJUnitRunner" | tee "$out/$label.log"
 node - "$out/$label.log" "$expected" <<'JS'
const fs = require('node:fs');
const text = fs.readFileSync(process.argv[2], 'utf8');
const match = text.match(/OK \((\d+) tests?\)/);
const expected = Number(process.argv[3]);
const passed = Array.from(text.matchAll(/([\s\S]*?)^INSTRUMENTATION_STATUS_CODE: (-?\d+)\r?$/gm)).flatMap(([, block, code]) => {
 return code === '0' ? [`${block.match(/^INSTRUMENTATION_STATUS: class=(.+)$/m)?.[1]}#${block.match(/^INSTRUMENTATION_STATUS: test=(.+)$/m)?.[1]}`] : [];
});
if (!match || Number(match[1]) !== expected || passed.length !== expected || new Set(passed).size !== expected ||
 passed.some(method => method.includes('undefined')) || /FAILURES!!!|shortMsg=|INSTRUMENTATION_FAILED|INSTRUMENTATION_STATUS_CODE:\s*-\d+/.test(text)) {
 console.error('Instrumentation did not complete the exact expected passing tests'); process.exit(1);
}
JS
}
run_test updates-installer "$package" "$package.updates.UpdateInstallerTest" 4
# API 35 can kill the UID when REQUEST_INSTALL_PACKAGES is revoked. Keep that
# transition outside instrumentation, including failure cleanup. Never approve installs.
run_update_consent_tests() (
 local before mode
 before=$(adb -s "$serial" shell appops get "$package" REQUEST_INSTALL_PACKAGES)
 mode=$(printf '%s\n' "$before" | node -e 'let s="";process.stdin.on("data",c=>s+=c).on("end",()=>console.log(s.match(/REQUEST_INSTALL_PACKAGES: ([a-z]+)/)?.[1] ?? "default"))')
 trap 'adb -s "$serial" shell appops set "$package" REQUEST_INSTALL_PACKAGES "$mode"' EXIT
 adb -s "$serial" shell appops set "$package" REQUEST_INSTALL_PACKAGES allow
 run_test updates-settings "$package" "$package.updates.UpdateSettingsTest" 1
 run_test updates-restart "$package" "$package.updates.UpdateRestartTest" 5
)
run_update_consent_tests

adb -s "$serial" shell pm revoke com.everyonesoftware.clover.service android.permission.CAMERA
# The fresh API 29 CI emulator has no prior permission decision and does not
# implement clear-permission-flags. On supported systems, reset reused test data.
# The API 29 help handler prints a valid command list but returns -1 (255 via adb).
help_status=0
package_help=$(adb -s "$serial" shell cmd package help) || help_status=$?
if (( help_status != 0 && help_status != 255 )) || [[ "$package_help" != 'Package manager (package) commands:'* ]]; then
 printf 'Unable to inspect package manager commands (status %s): %s\n' "$help_status" "$package_help" >&2
 exit "$((help_status == 0 ? 1 : help_status))"
fi
if [[ "$package_help" == *clear-permission-flags* ]]; then
 adb -s "$serial" shell pm clear-permission-flags com.everyonesoftware.clover.service android.permission.CAMERA user-set user-fixed
fi
run_test service-pairing com.everyonesoftware.clover.service com.everyonesoftware.clover.service.PairingActivityTest 41
run_test service-lan-mesh "$package" "$package.pairing.LanMeshDeviceTest" 1
run_test service-paired-lan "$package" "$package.pairing.PairedLanDeviceTest" 2
run_test service-overview-routes com.everyonesoftware.clover.service com.everyonesoftware.clover.service.pairing.OverviewRouteTest 10
sdk=$(adb -s "$serial" shell getprop ro.build.version.sdk | tr -d '\r')
if [[ ! "$sdk" =~ ^[0-9]+$ ]]; then
 printf 'Invalid Android API level: %s\n' "$sdk" >&2
 exit 1
fi
if [[ "$sdk" -ge 34 ]]; then
 run_test service-scoped-mdns com.everyonesoftware.clover.service com.everyonesoftware.clover.service.pairing.ScopedLanMdnsDeviceTest 1
fi
if [[ "$sdk" -ge 29 ]]; then
 run_test service-background-availability "$package" "$package.BackgroundAvailabilityTest" 1
 run_test service-background-introduced-pairing "$package" "$package.pairing.BackgroundIntroducedPairingTest" 2
fi
printf 'Device validation passed; instrumentation logs: %s\n' "$out"

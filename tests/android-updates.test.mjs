import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { spawnSync } from 'node:child_process';

test('Clover Settings hosts the Service updater and a private installer callback', () => {
 const activity = read('service/src/main/java/com/everyonesoftware/clover/service/pairing/ui/PairingActivity.kt');
 assert.match(activity, /ServiceUpdateView\(/);
 const manifest = read('service/src/main/AndroidManifest.xml');
 assert.match(manifest, /REQUEST_INSTALL_PACKAGES/);
 assert.match(manifest, /UpdateResultReceiver[^>]*android:exported="false"/);
});

test('Consent-test permission is scoped outside instrumentation and restored even on failure', () => {
 const source = read('validate-device.sh');
 const helper = source.match(/run_update_consent_tests\(\) \([\s\S]*?\n\)/)?.[0];
 assert.ok(helper, 'external consent-test permission boundary is required');
 const directory = mkdtempSync(join(process.env.TMPDIR || tmpdir(), 'clover-consent-'));
 try {
  for (const failGroup of ['', 'updates-settings', 'updates-restart']) {
   const log = join(directory, `calls-${failGroup}`);
   const script = `set -euo pipefail\nserial=owned\npackage=com.everyonesoftware.clover.service\nadb() { printf '%s\\n' "$*" >> "$LOG"; if [[ "$*" == *'appops get'* ]]; then printf 'REQUEST_INSTALL_PACKAGES: default\\n'; fi; }\nrun_test() { printf 'instrument %s\\n' "$*" >> "$LOG"; [[ "$1" != '${failGroup}' ]]; }\n${helper}\nrun_update_consent_tests\n`;
   const result = spawnSync('bash', ['-c', script], { env: { ...process.env, LOG: log }, encoding: 'utf8' });
   assert.equal(result.status, failGroup ? 1 : 0);
   const calls = readFileSync(log, 'utf8');
   assert.match(calls, /appops get .*REQUEST_INSTALL_PACKAGES[\s\S]*appops set .*REQUEST_INSTALL_PACKAGES allow[\s\S]*instrument updates-settings[\s\S]*appops set .*REQUEST_INSTALL_PACKAGES default/);
   const groups = [...calls.matchAll(/^instrument ([\w-]+)/gm)].map(([, name]) => name);
   assert.deepEqual(groups, failGroup === 'updates-settings' ? ['updates-settings'] : ['updates-settings', 'updates-restart']);
   if (failGroup !== 'updates-settings') assert.match(calls, /instrument updates-restart[^\n]*\n.*appops set .*REQUEST_INSTALL_PACKAGES default/);
  }
 } finally { rmSync(directory, { recursive: true, force: true }); }
 assert.match(source, /^run_update_consent_tests$/m);
});

const read = path => readFileSync(new URL(`../apps/android/${path}`, import.meta.url), 'utf8');
test('APK instrumentation streams only the higher-version Service fixture', () => {
 const fixture = read('service/src/androidTest/java/com/everyonesoftware/clover/service/updates/FixtureFiles.kt');
 assert.doesNotMatch(fixture, /\.readBytes\(/);
 assert.match(fixture, /assets\.open\("updates\/Service\.apk"\).*input\.copyTo\(it\)/);
 const build = read('build-update-fixtures.sh');
 assert.match(build, /:service:assembleDebug -PcloverCommitCount=2/);
 assert.match(build, /:service:assembleDebug :service:assembleDebugAndroidTest/);
 assert.doesNotMatch(build, /:browser|:client|:denied|assembleRelease/);
});
test('Changelog and generated source identity are wired to the real controller', () => {
 const controller = read('service/src/main/java/com/everyonesoftware/clover/service/updates/UpdateController.kt');
 assert.match(controller, /fun loadNotes\(/);
 assert.match(controller, /installedSource\(/);
 assert.match(controller, /BUILD_SOURCE_COMMIT/);
 assert.match(controller, /\.changelog\(/);
 assert.match(read('release.gradle'), /BUILD_SOURCE_COMMIT/);
 assert.match(read('service/src/main/java/com/everyonesoftware/clover/service/updates/ServiceUpdateView.kt'), /Commit details/);
});
test('Release discovery propagates the operation cancellation predicate into every fetch', () => {
 const source = read('service/src/main/java/com/everyonesoftware/clover/service/updates/ReleaseClient.kt');
 assert.match(source, /fun latest\(installedCode: Long, cancelled: \(\) -> Boolean/);
 assert.match(source, /page=\$page", true, cancelled\)/);
 assert.match(source, /fetch\(url, false, cancelled\)/);
 assert.match(read('service/src/main/java/com/everyonesoftware/clover/service/updates/UpdateController.kt'), /client\.latest\([^\n]+\{ gate\.cancelled \}/);
});
test('Installer journals preparation before writing a single explicitly consented Clover session', () => {
 const source = read('service/src/main/java/com/everyonesoftware/clover/service/updates/AndroidUpdateInstaller.kt');
 assert.match(source, /putString\("phase", "preparing"\)[\s\S]*?commit\(\)[\s\S]*?sessions\.createSession\(params\)/);
 assert.match(source, /setAppLabel\(marker\)/);
 assert.match(source, /setAppPackageName\(SERVICE_PACKAGE\)/);
 assert.match(source, /val root = sessions\.createSession\(params\)[\s\S]*?putInt\("session", root\)\.commit\(\)[\s\S]*?sessions\.openSession\(root\)/);
 assert.match(source, /it\.installerPackageName == context\.packageName/);
 assert.match(source, /it\.sessionId == id \|\| marker != null && it\.appLabel\?\.toString\(\) == marker/);
 assert.doesNotMatch(source, /setMultiPackage\(|addChildSessionId\(|Browser/);
 assert.match(read('service/src/main/java/com/everyonesoftware/clover/service/updates/ServiceUpdateView.kt'), /Continue installation/);
});
test('Installer distinguishes durable preparation from the OS commit boundary on restart', () => {
 const source = read('service/src/main/java/com/everyonesoftware/clover/service/updates/AndroidUpdateInstaller.kt');
 assert.match(source, /putString\("phase", "prepared"\)\.commit\(\)/);
 assert.match(source, /putString\("phase", "committing"\)\.commit\(\)[\s\S]*?it\.commit\(result\.intentSender\)/);
 assert.match(source, /val keep = UpdateRecovery\.keep\(/);
 assert.match(source, /info\?\.isSealed == true/);
 assert.match(source, /if \(!keep\) cancel\(\)/);
});
test('Installer failure callback retains cleanup evidence instead of crashing Clover', () => {
 const source = read('service/src/main/java/com/everyonesoftware/clover/service/updates/AndroidUpdateInstaller.kt');
 assert.match(source, /val cleaned = runCatching \{ installer\.cancel\(\) \}\.isSuccess/);
 assert.match(source, /putInt\("status", status\)\.remove\("confirmation"\)/);
 assert.match(source, /putString\("statusMessage", intent\.getStringExtra\(PackageInstaller\.EXTRA_STATUS_MESSAGE\)\)/);
});
test('The device inventory excludes retired apps and checks exact Service counts', () => {
 const script = read('validate-device.sh');
 assert.doesNotMatch(script, /browser|denied|repository|BINDER/i);
 const counts = [...script.matchAll(/^\s*run_test ([\w-]+) .*\b([\w]+Test)"? (\d+)$/gm)]
  .map(([, label, name, count]) => [label, name, Number(count)]);
 assert.deepEqual(counts, [
  ['updates-installer', 'UpdateInstallerTest', 4], ['updates-settings', 'UpdateSettingsTest', 1],
  ['updates-restart', 'UpdateRestartTest', 5],
  ['service-pairing', 'PairingActivityTest', 41],
  ['service-lan-mesh', 'LanMeshDeviceTest', 1],
  ['service-paired-lan', 'PairedLanDeviceTest', 2],
  ['service-overview-routes', 'OverviewRouteTest', 10],
  ['service-scoped-mdns', 'ScopedLanMdnsDeviceTest', 1],
  ['service-background-availability', 'BackgroundAvailabilityTest', 1],
  ['service-background-introduced-pairing', 'BackgroundIntroducedPairingTest', 2],
 ]);
});

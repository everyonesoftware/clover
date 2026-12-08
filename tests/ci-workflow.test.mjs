import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';

const workflowPath = new URL('../.github/workflows/ci.yml', import.meta.url);
const workflow = () => fs.readFileSync(workflowPath, 'utf8').replaceAll('\r\n', '\n');
const job = (text, name) => text.match(new RegExp(`^  ${name}:\\n([\\s\\S]*?)(?=^  [a-z][a-z-]*:\\n|$(?![\\s\\S]))`, 'm'))?.[1] ?? '';

test('one main workflow owns selection, one native build per platform, and shared publication', () => {
 const text = workflow();
 const jobs = text.split('\njobs:\n')[1];
 assert.ok(jobs, 'Missing jobs mapping');
 assert.deepEqual([...jobs.matchAll(/^  ([a-z][a-z-]*):\n/gm)].map(m => m[1]), ['validate', 'android', 'windows', 'release']);
 assert.match(text, /push:\n\s+branches: \[main\]/);
 assert.match(text, /pull_request:/);
 assert.match(text, /workflow_dispatch:/);
 assert.match(job(text, 'validate'), /release\.mjs select/);
 for (const platform of ['android', 'windows']) {
  assert.match(job(text, platform), /needs: validate/);
  assert.match(job(text, platform), new RegExp(`needs\\.validate\\.outputs\\.${platform} == 'true'`));
 }
 assert.doesNotMatch(text, /cancel-in-progress: true|paths-ignore:|pull_request_target|\.py\b|python|--clobber/i);
});

test('only serialized release job can publish, and failed builds do not become assets', () => {
 const text = workflow();
 assert.equal([...text.matchAll(/contents: write/g)].length, 1);
 const publish = job(text, 'release');
 assert.match(publish, /contents: write/);
 assert.match(publish, /cancel-in-progress: false/);
 assert.match(publish, /github\.ref == 'refs\/heads\/main'/);
 assert.match(publish, /github\.event_name != 'pull_request'/);
 assert.match(publish, /needs\.android\.result == 'success'/);
 assert.match(publish, /needs\.windows\.result == 'success'/);
 assert.match(publish, /release\.mjs publish/);
 assert.doesNotMatch(publish, /--clobber|gh release delete|cargo build|gradlew|dotnet publish/);
});

test('release Android signing is gated away from PRs and secrets have no debug fallback', () => {
 const android = job(workflow(), 'android');
 assert.match(android, /github\.ref == 'refs\/heads\/main' && github\.event_name != 'pull_request'/);
 for (const suffix of ['KEYSTORE_BASE64', 'KEYSTORE_PASSWORD', 'KEY_ALIAS', 'KEY_PASSWORD']) assert.match(android, new RegExp(`CLOVER_${suffix}: \\$\\{\\{ secrets\\.STORAGE_${suffix} \\}\\}`));
 assert.match(android, /Missing repository secret/);
 assert.match(android, /umask 077/);
 assert.match(android, /trap .*EXIT/);
 assert.match(android, /package-android\.mjs/);
 assert.match(android, /validate-device\.sh emulator-5554/);
 assert.doesNotMatch(android, /allowMissingNative|assembleDebug.*dist\/android|debug\.keystore/);
});

test('Windows publishes only after native installer lifecycle, with diagnostics retained', () => {
 const windows = job(workflow(), 'windows');
 assert.match(windows, /runs-on: windows-2025/);

 assert.match(windows, /build-windows-installer\.ps1/);
 assert.match(windows, /test-windows-installer\.ps1/);
 assert.ok(windows.includes('CloverWindows-${{ steps.version.outputs.version }}-win-x64-Setup.exe'), 'Lifecycle gate must install the exact versioned output');
 assert.match(windows, /timeout-minutes: 5/);
 assert.match(windows, /if: always\(\)/);
 assert.match(windows, /release\.mjs manifest --platform windows/);
 assert.doesNotMatch(windows, /OutputType=Library|PrepareForRunDependsOn|AppxGeneratePriEnabled=false/);
 assert.ok(windows.indexOf('test-windows-installer.ps1') < windows.indexOf('name: Retain verified Windows release'));
});

test('platform conformance runs before packaging without provisioning Rust', () => {
 const text = workflow();
 assert.doesNotMatch(text, /rustup|CARGO_|\bcargo\b|clover_core|NativeDll|build-(?:android-)?native\.sh|test-native-abi\.sh/i);
 const windows = job(text, 'windows');
 const portable = windows.indexOf('dotnet run --project apps/windows/Clover.Tests -c Release\n');
 const shared = windows.indexOf('node scripts/test-repositories.mjs\n');
 assert.ok(portable >= 0 && shared >= 0 && shared < windows.indexOf('build-windows-installer.ps1'));
 const android = job(text, 'android');
 assert.ok(android.indexOf('validate-device.sh emulator-5554') < android.indexOf('name: Build signed Android release APK'));
 const device = fs.readFileSync(new URL('../apps/android/validate-device.sh', import.meta.url), 'utf8');
 const runs = device.split(/\r?\n/).filter(line => line.startsWith('run_test ') && line.includes('RepositoryConformanceTest'));
 assert.deepEqual(runs, ['run_test repository-conformance com.everyonesoftware.clover.service com.everyonesoftware.clover.service.RepositoryConformanceTest 1']);
});

test('Android CI runs Browser unit behavior tests before packaging updates', () => {
 const android = job(workflow(), 'android');
 assert.match(android, /:browser:testDebugUnitTest/);
 assert.ok(android.indexOf(':browser:testDebugUnitTest') < android.indexOf('name: Build signed Android release APK'));
});

test('Android API 29 release gate requires the scoped LAN socket fixture', () => {
 const android = job(workflow(), 'android');
 const emulator = android.split('uses: reactivecircus/android-emulator-runner@')[1]?.split('      - name: Build signed Android release APK')[0] ?? '';
 assert.match(emulator, /api-level: 29/);
 assert.match(emulator, /validate-device\.sh emulator-5554\n\s+bash -o pipefail -c 'node apps\/android\/validate-lan-capability\.mjs emulator-5554 false/);
});

test('Android updater fixtures are built before instrumentation with the code-1 debug baseline', () => {
 const android = job(workflow(), 'android');
 const fixtures = android.indexOf('bash apps/android/build-update-fixtures.sh');
 const testBuild = android.indexOf('name: Build native-containing test APKs, unit tests and lint');
 assert.ok(fixtures >= 0 && fixtures < testBuild, 'Fresh runners need both code-2 debug fixture APKs before assembling instrumentation');
 const command = android.split('\n').find(line => line.includes(':browser:testDebugUnitTest'));
 assert.ok(command);
 assert.doesNotMatch(command, /cloverCommitCount|COMMIT_COUNT/, 'Fixture tests require code-1 products; release build separately embeds committed count');
 for (const task of [':browser:lintDebug', ':browser:assembleDebug', ':browser:assembleDebugAndroidTest', ':denied:assembleDebugAndroidTest']) {
  assert.ok(command.split(/\s+/).includes(task), `retain ${task} in the debug validation build`);
 }
});

test('Android release embeds its exact platform source for installed-to-offered changelogs', () => {
 const android = job(workflow(), 'android');
 const release = android.split('name: Build signed Android release ')[1]?.split('name: Retain Android test and GUI diagnostics')[0] ?? '';
 assert.ok(release.includes('SOURCE_COMMIT: ${{ steps.version.outputs.sha }}'), 'Use the same verified source as the platform manifest');
 assert.match(release, /:service:assembleRelease "-PcloverCommitCount=\$COMMIT_COUNT" "-PcloverSourceCommit=\$SOURCE_COMMIT"/);
 assert.deepEqual([...release.matchAll(/:[\w-]+:[\w-]+/g)].map(match => match[0]), [':service:assembleRelease']);
 const debug = android.split('\n').find(line => line.includes(':browser:testDebugUnitTest'));
 assert.doesNotMatch(debug, /cloverSourceCommit/, 'Disposable debug builds must not impersonate a published source');
});

test('updater integration guards run in shared validation and Windows packaging', () => {
 const text = workflow();
 for (const platform of ['android', 'windows']) assert.match(job(text, 'validate'), new RegExp(`tests/${platform}-updates\\.test\\.mjs`));
 assert.match(job(text, 'windows'), /tests\/windows-updates\.test\.mjs/);
});

test('Android overrides hosted-runner NDK defaults and exercises real signing refusals', () => {
 const android = job(workflow(), 'android');
 assert.ok(android.includes('ANDROID_NDK_HOME=$ANDROID_HOME/ndk/29.0.14206865'));
 assert.ok(android.includes("CLOVER_ANDROID_GRADLE_TESTS: '1'"));
 assert.ok(android.indexOf('name: Verify release signing configuration fails closed') > android.indexOf(':denied:assembleDebugAndroidTest'));
});

test('diagnostic and release artifacts support rerunning the same workflow', () => {
 const uploads = workflow().split(/uses: actions\/upload-artifact@[a-f0-9]{40}/).slice(1);
 assert.equal(uploads.length, 4);
 for (const upload of uploads) assert.match(upload.split(/\n      - name:|\n  [a-z]+:/)[0], /overwrite: true/);
});

test('documented queue:max lint exception rejects every other queue layout', async () => {
 const { validateQueueSyntax } = await import('../scripts/lint-workflow.mjs');
 const text = workflow();
 assert.doesNotThrow(() => validateQueueSyntax(text));
 assert.throws(() => validateQueueSyntax(text.replace('queue: max', 'queue: anything')));
 assert.throws(() => validateQueueSyntax(text.replace('queue: max', 'queue: max\n      queue: single')));
 assert.throws(() => validateQueueSyntax(text.replace('queue: max', 'queue: max\n      "queue": single')));
 assert.throws(() => validateQueueSyntax(text.replace('cancel-in-progress: false', 'cancel-in-progress: true')));
});

test('all third-party actions are immutable commit pins and version derives from full history', () => {
 const text = workflow();
 const actions = [...text.matchAll(/uses: ([^\s]+)/g)].map(m => m[1]);
 assert.ok(actions.length >= 8);
 for (const action of actions) assert.match(action, /^[\w.-]+\/[\w./-]+@[a-f0-9]{40}$/);
 assert.match(text, /fetch-depth: 0/);
 assert.match(text, /persist-credentials: false/);
 assert.match(text, /release\.mjs version/);
});

test('docs-only repair refreshes release notes without publishing absent artifacts or rewriting the README', () => {
 const text = workflow(), release = job(text, 'release');
 const guard = /^    if: (.+)$/m.exec(release)[1];
 const evaluate = ({ validate = 'success', android = 'skipped', windows = 'skipped', ref = 'refs/heads/main', event = 'push', cancelled = false } = {}) => {
  const expression = guard.replaceAll('always()', 'true').replaceAll('cancelled()', String(cancelled))
   .replaceAll('needs.validate.result', JSON.stringify(validate)).replaceAll('needs.android.result', JSON.stringify(android)).replaceAll('needs.windows.result', JSON.stringify(windows))
   .replaceAll('github.ref', JSON.stringify(ref)).replaceAll('github.event_name', JSON.stringify(event));
  return Function(`return (${expression})`)();
 };
 assert.equal(evaluate(), true, 'docs-only main run must repair download tables');
 assert.equal(evaluate({ event: 'workflow_dispatch' }), true);
 assert.equal(evaluate({ validate: 'failure' }), false); assert.equal(evaluate({ event: 'pull_request' }), false); assert.equal(evaluate({ cancelled: true }), false);
 assert.equal(evaluate({ ref: 'refs/heads/feature' }), false);
 assert.match(release, /name: Publish successful platform inventories[^\n]*\n\s+if: success\(\) && \(needs.android.result == 'success' \|\| needs.windows.result == 'success'\)/);
 assert.match(release, /name: Refresh downloads in release notes\n\s+if: always\(\) && !cancelled\(\)/);
 assert.match(release, /GH_TOKEN: \$\{\{ github.token \}\}/);
 assert.ok(release.trimEnd().endsWith('node scripts/current-downloads.mjs --repository "$GITHUB_REPOSITORY" --publish'));
 assert.match(job(text, 'validate'), /node --test .*tests\/current-downloads.test.mjs/);
 const readme = fs.readFileSync(new URL('../README.md', import.meta.url), 'utf8');
 assert.match(readme, /^\[Latest release\]\(https:\/\/github\.com\/everyonesoftware\/clover\/releases\/latest\)$/m);
 assert.doesNotMatch(readme, /<!-- current-downloads:/);
});

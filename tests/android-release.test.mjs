import './android-icons.test.mjs';
import test from 'node:test';
import assert from 'node:assert/strict';
import { existsSync, mkdtempSync, mkdirSync, readdirSync, writeFileSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { basename, join, resolve } from 'node:path';
import { spawnSync } from 'node:child_process';

const root = resolve(import.meta.dirname, '..');
const scratch = process.env.TMPDIR || tmpdir();

test('the published Android app declares Clover as its launcher label', () => {
  const manifest = readFileSync(join(root, 'apps/android/service/src/main/AndroidManifest.xml'), 'utf8');
  assert.match(manifest, /<application\b[^>]*\bandroid:label="Clover"/);
  assert.doesNotMatch(manifest, /<activity\b[^>]*\bandroid:label=/, 'the launcher inherits the app label');
});

test('pairing permission setup handles API 29 help status without swallowing ADB errors', () => {
  const script = readFileSync(join(root, 'apps/android/validate-device.sh'), 'utf8');
  const block = script.match(/^adb .*pm revoke .*CAMERA\n[\s\S]*?(?=^run_test service-pairing )/m)?.[0];
  assert.ok(block, 'locate the actual pairing setup immediately before instrumentation');
  const adb = `serial=fixture
adb() {
 case "$*" in
  *'pm revoke '*) printf 'revoke\n';;
  *'cmd package help') printf '%s\n' "$HELP_TEXT"; return "$HELP_STATUS";;
  *'pm clear-permission-flags '*) printf 'clear\n';;
  *) return 99;;
 esac
}
`;
  const header = 'Package manager (package) commands:';
  for (const [text, status, expected, calls] of [
    [header, 255, 0, 'revoke\n'],
    [`${header}\n  clear-permission-flags`, 0, 0, 'revoke\nclear\n'],
    ['adb: device offline', 1, 1, 'revoke\n'],
    ['Exception occurred while executing:', 255, 255, 'revoke\n'],
  ]) {
    const run = spawnSync('bash', ['-eu'], { input: adb + block, encoding: 'utf8',
      env: { ...process.env, HELP_TEXT: text, HELP_STATUS: String(status) } });
    assert.equal(run.status, expected, text);
    assert.equal(run.stdout, calls, text);
  }
});

test('Android ships only Service and does not expose the old storage Binder', () => {
  const android = join(root, 'apps/android');
  const settings = readFileSync(join(android, 'settings.gradle.kts'), 'utf8');
  const manifest = readFileSync(join(android, 'service/src/main/AndroidManifest.xml'), 'utf8');
  assert.deepEqual(Array.from(settings.matchAll(/\binclude\(([^)]*)\)/g), match => match[1]), ['":service"']);
  assert.doesNotMatch(manifest, /BIND_CLOVER|android:name="\.CloverService"|\bcom\.everyonesoftware\.clover\.browser\b|android:process=":engine"/);
  assert.match(manifest, /android:name="\.pairing\.ui\.PairingActivity"/);
  assert.match(manifest, /android\.intent\.category\.LAUNCHER/);
});

test('Android keeps both network JNI ABIs without storage JNI or repository assets', () => {
  const service = readFileSync(join(root, 'apps/android/service/build.gradle.kts'), 'utf8');
  const shim = readFileSync(join(root, 'apps/android/service/src/main/c/descriptor_io.c'), 'utf8');
  assert.doesNotMatch(service, /allowMissingNative|clover_core|generated\/nativeLibs|artifacts\/native|prepareRepository|repository-(schema|vectors)|project\(":client"\)/);
  assert.match(service, /x86_64-linux-android26/);
  assert.match(service, /aarch64-linux-android26/);
  assert.match(service, /descriptor_io\.c/);
  assert.doesNotMatch(shim, /makeNonblocking|fcntl\(/);
  for (const symbol of ['bindIngressInterface', 'filterUdpIngressInterface', 'enableRecoveryPacketInfo', 'receiveRecoveryDatagram']) {
    assert.ok(shim.includes(`DescriptorIo_${symbol}(`), symbol);
  }
});

test('Gradle release without credentials fails closed before execution', { skip: process.env.CLOVER_ANDROID_GRADLE_TESTS !== '1' }, () => {
  const env = { ...process.env };
  for (const key of ['CLOVER_KEYSTORE_PATH', 'CLOVER_KEYSTORE_PASSWORD', 'CLOVER_KEY_ALIAS', 'CLOVER_KEY_PASSWORD']) delete env[key];
  const result = spawnSync('bash', ['gradlew', ':service:assembleRelease', '-PcloverCommitCount=7', '--dry-run', '--offline', '--console=plain', '--max-workers=2'], { cwd: join(root, 'apps/android'), env, encoding: 'utf8', timeout: 180000 });
  assert.notEqual(result.status, 0, result.stdout);
  assert.match(result.stdout + result.stderr, /release signing requires all four CLOVER_KEYSTORE/);
});

test('Gradle rejects partial signing, missing keystore, absent count and invalid counts', { skip: process.env.CLOVER_ANDROID_GRADLE_TESTS !== '1' }, () => {
  const fixture = mkdtempSync(join(scratch, 'clover-gradle-config-test-'));
  try {
    const key = join(fixture, 'not-a-key-configuration-fixture');
    writeFileSync(key, 'Configuration-only fixture; dry-run never signs');
    const base = { ...process.env };
    for (const name of ['CLOVER_KEYSTORE_PATH', 'CLOVER_KEYSTORE_PASSWORD', 'CLOVER_KEY_ALIAS', 'CLOVER_KEY_PASSWORD']) delete base[name];
    const complete = { CLOVER_KEYSTORE_PATH: key, CLOVER_KEYSTORE_PASSWORD: 'not-a-secret-test', CLOVER_KEY_ALIAS: 'not-a-key-test', CLOVER_KEY_PASSWORD: 'not-a-secret-test' };
    const cases = [
      { vars: { CLOVER_KEY_ALIAS: 'partial-test' }, args: ['-PcloverCommitCount=7'], expected: /release signing requires all four/ },
      { vars: { ...complete, CLOVER_KEYSTORE_PATH: join(fixture, 'absent') }, args: ['-PcloverCommitCount=7'], expected: /keystore file does not exist/ },
      { vars: complete, args: [], expected: /release requires explicit -PcloverCommitCount/ },
      ...['0', '-1', '01', '65535', '999999999999999', 'seven'].map(value => ({ vars: complete, args: [`-PcloverCommitCount=${value}`], expected: /cloverCommitCount must be an integer in 1\.\.65534/ })),
      { vars: complete, args: ['-PcloverCommitCount=7', '-PallowMissingNative=true'], expected: /release cannot use allowMissingNative/ },
    ];
    for (const scenario of cases) {
      const result = spawnSync('bash', ['gradlew', ':service:assembleRelease', ...scenario.args, '--dry-run', '--offline', '--console=plain', '--max-workers=2'], { cwd: join(root, 'apps/android'), env: { ...base, ...scenario.vars }, encoding: 'utf8', timeout: 180000 });
      assert.notEqual(result.status, 0, `Unexpected success: ${scenario.args.join(' ')}`);
      assert.match(result.stdout + result.stderr, scenario.expected);
    }
  } finally { rmSync(fixture, { recursive: true, force: true }); }
});

test('Android packager requires pinned build-tools 36.0.0 despite newer installed tools', async () => {
  const { packageAndroid } = await import('../scripts/package-android.mjs');
  const fixture = mkdtempSync(join(scratch, 'clover-android-sdk-test-'));
  const oldHome = process.env.ANDROID_HOME;
  const oldRoot = process.env.ANDROID_SDK_ROOT;
  try {
    const sdk = join(fixture, 'sdk');
    for (const version of ['35.0.0', '36.0.0', '36.1.0', '37.0.0']) {
      mkdirSync(join(sdk, 'build-tools', version), { recursive: true });
      writeFileSync(join(sdk, 'build-tools', version, 'apksigner'), 'tool-selection fixture only');
    }
    mkdirSync(join(sdk, 'cmdline-tools/latest/bin'), { recursive: true });
    writeFileSync(join(sdk, 'cmdline-tools/latest/bin/apkanalyzer'), 'tool-selection fixture only');
    const output = join(fixture, 'apps/android/service/build/outputs/apk/release');
    mkdirSync(output, { recursive: true });
    writeFileSync(join(output, 'service-release.apk'), 'tool-selection fixture, not an APK');
    process.env.ANDROID_HOME = sdk;
    delete process.env.ANDROID_SDK_ROOT;
    const stop = new Error('stop after observing selected signer');
    const run = (tool) => {
      assert.equal(tool, join(sdk, 'build-tools/36.0.0/apksigner'));
      throw stop;
    };
    await assert.rejects(packageAndroid({ root: fixture, version: '0.1.7', directory: join(fixture, 'out'), run }), error => error === stop);
    rmSync(join(sdk, 'build-tools/36.0.0'), { recursive: true });
    let called = false;
    await assert.rejects(packageAndroid({ root: fixture, version: '0.1.7', directory: join(fixture, 'missing-pin'), run: () => { called = true; } }), /build-tools 36\.0\.0.*required/);
    assert.equal(called, false, 'Missing pinned tool must not fall back to another installed signer');
    assert.equal(existsSync(join(fixture, 'out')), false);
    assert.equal(existsSync(join(fixture, 'missing-pin')), false);
    delete process.env.ANDROID_HOME;
    process.env.ANDROID_SDK_ROOT = sdk;
    await assert.rejects(packageAndroid({ root: fixture, version: '0.1.7', directory: join(fixture, 'fallback-root'), run }), /build-tools 36\.0\.0.*required/);
  } finally {
    if (oldHome === undefined) delete process.env.ANDROID_HOME; else process.env.ANDROID_HOME = oldHome;
    if (oldRoot === undefined) delete process.env.ANDROID_SDK_ROOT; else process.env.ANDROID_SDK_ROOT = oldRoot;
    rmSync(fixture, { recursive: true, force: true });
  }
});

test('Android packager stages one verified Service APK without requiring a Browser build', async () => {
  assert.ok(existsSync(join(root, 'scripts/package-android.mjs')), 'Android release packager is implemented');
  const { packageAndroid } = await import('../scripts/package-android.mjs');
  const fixture = mkdtempSync(join(scratch, 'clover-android-release-test-'));
  try {
    const path = join(fixture, 'apps/android/service/build/outputs/apk/release');
    mkdirSync(path, { recursive: true });
    const source = join(path, 'service-release.apk');
    writeFileSync(source, 'unit-test fixture Service, not an APK');
    const commands = [];
    const publishedSigner = '5a45b145289a2d517c94d7ccc36bdd313d6c93f0329a3cf4f1c04f0d317a9859';
    const run = (tool, args) => {
      commands.push([tool, ...args]);
      assert.equal(args.at(-1), source, 'only the Service APK may be inspected');
      if (tool === 'signer') return `Signer #1 certificate DN: CN=Clover release test\nSigner #1 certificate SHA-256 digest: ${publishedSigner.toUpperCase()}\n`;
      if (args[0] === 'files') return ['/lib/arm64-v8a/libclover_descriptor_io.so', '/lib/x86_64/libclover_descriptor_io.so'].join('\n');
      return { 'application-id': 'com.everyonesoftware.clover.service', 'version-name': '0.1.7', 'version-code': '7' }[args[1]];
    };
    const directory = join(fixture, 'dist');
    const files = await packageAndroid({ root: fixture, version: '0.1.7', directory, run, tools: { apksigner: 'signer', apkanalyzer: 'analyzer' } });
    assert.deepEqual(files, [join(directory, 'Clover-0.1.7.apk')]);
    assert.deepEqual(readdirSync(directory), ['Clover-0.1.7.apk']);
    assert.deepEqual(readFileSync(files[0]), readFileSync(source));
    assert.ok(commands.some(c => c[0] === 'signer' && c.includes('--print-certs')));
    const staleDirectory = join(fixture, 'stale');
    mkdirSync(staleDirectory);
    const legacyBrowser = 'Clover-Browser-0.1.6.apk';
    writeFileSync(join(staleDirectory, legacyBrowser), 'stale distribution fixture');
    await assert.rejects(packageAndroid({ root: fixture, version: '0.1.7', directory: staleDirectory, run, tools: { apksigner: 'signer', apkanalyzer: 'analyzer' } }), /output must be empty/i);
    assert.deepEqual(readdirSync(staleDirectory), [legacyBrowser]);
    const negatives = [
      ['debug-signer', (tool, args, text) => tool === 'signer' ? text.replace('CN=Clover release test', 'CN=Android Debug') : text, /non-debug release signer/],
      ['debug-signer-case-spacing', (tool, args, text) => tool === 'signer' ? text.replace('CN=Clover release test', 'CN = android debug, O=Android') : text, /non-debug release signer/],
      ['missing-signer', (tool, args, text) => tool === 'signer' ? 'Verifies\nNumber of signers: 0\n' : text, /non-debug release signer/],
      ['wrong-production-signer', (tool, args, text) => tool === 'signer' ? text.replace(publishedSigner.toUpperCase(), 'a'.repeat(64)) : text, /does not match the published Clover signing certificate/],
      ['multiple-signers', (tool, args, text) => tool === 'signer' ? text + text.replaceAll('#1', '#2').replaceAll(publishedSigner.toUpperCase(), 'b'.repeat(64)) : text, /non-debug release signer/],
      ['malformed-digest', (tool, args, text) => tool === 'signer' ? text.replace(publishedSigner.toUpperCase(), 'a'.repeat(63)) : text, /non-debug release signer/],
      ['new-format-only', (tool, args, text) => tool === 'signer' ? text.replaceAll('Signer #1', 'V2 Signer:') : text, /non-debug release signer/],
      ['residual-new-format-signer', (tool, args, text) => tool === 'signer' ? text + text.replaceAll('Signer #1', 'V2 Signer:').replaceAll('a'.repeat(64), 'b'.repeat(64)) : text, /non-debug release signer/],
      ['missing-certificate-identity', (tool, args, text) => tool === 'signer' ? text.split('\n').slice(1).join('\n') : text, /non-debug release signer/],
      ['inconsistent-signer-count', (tool, args, text) => tool === 'signer' ? 'Number of signers: 2\n' + text : text, /non-debug release signer/],
      ['wrong-version', (tool, args, text) => args[1] === 'version-name' ? '0.1.8' : text, /wrong APK release version/],
      ['browser-package', (tool, args, text) => args[1] === 'application-id' ? 'com.everyonesoftware.clover.browser' : text, /wrong application ID/],
      ['missing-native', (tool, args, text) => args[0] === 'files' && basename(args.at(-1)) === 'service-release.apk' ? text.split('\n').slice(1).join('\n') : text, /native ABI inventory/],
      ...['libclover_core.so', 'libstorage_core.so', 'libstorage_descriptor_io.so'].map(library => [
        `retired-${library}`, (tool, args, text) => args[0] === 'files' ? text + `\n/lib/arm64-v8a/${library}` : text, /native ABI inventory/,
      ]),
    ];
    for (const [name, alter, expected] of negatives) {
      const rejectedDirectory = join(fixture, name);
      await assert.rejects(packageAndroid({ root: fixture, version: '0.1.7', directory: rejectedDirectory, run: (tool, args) => alter(tool, args, run(tool, args)), tools: { apksigner: 'signer', apkanalyzer: 'analyzer' } }), expected, name);
      assert.equal(existsSync(rejectedDirectory), false, 'Invalid APK must not create publishable-looking output');
    }
  } finally { rmSync(fixture, { recursive: true, force: true }); }
});

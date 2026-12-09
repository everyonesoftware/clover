import test from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, mkdirSync, writeFileSync, readFileSync, rmSync, linkSync, symlinkSync } from 'node:fs';
import { join, resolve, basename } from 'node:path';
import { tmpdir } from 'node:os';
import { createHash } from 'node:crypto';

const moduleUrl = new URL('../scripts/release.mjs', import.meta.url);
const scratch = process.env.TMPDIR || tmpdir();
function git(root, ...args) {
  const r = spawnSync('git', ['-C', root, ...args], { encoding: 'utf8', shell: false });
  assert.equal(r.status, 0, r.stderr); return r.stdout.trim();
}
function fixture(t) {
  const root = mkdtempSync(join(scratch, 'clover-release-test-'));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  git(root, 'init', '-b', 'main'); git(root, 'config', 'user.email', 'fixture@example.invalid'); git(root, 'config', 'user.name', 'Fixture');
  return root;
}
function commit(root, name = 'core/input', content = 'one') {
  mkdirSync(resolve(root, name, '..'), { recursive: true }); writeFileSync(join(root, name), content);
  git(root, 'add', '.'); git(root, 'commit', '-m', name); return git(root, 'rev-parse', 'HEAD');
}

function payloadDirectory(t, root, platform, version = '0.1.1') {
  const directory = mkdtempSync(join(scratch, `clover-${platform}-`));
  t.after(() => rmSync(directory, { recursive: true, force: true }));
  const names = platform === 'android' ? [`Clover-${version}.apk`] : [`CloverWindows-${version}-win-x64-Setup.exe`, `CloverWindows-${version}-win-x64-Setup.exe.sha256`, `CloverWindows-${version}-win-x64-full.nupkg`, 'releases.win-x64.json', 'assets.win-x64.json', 'RELEASES-win-x64'];
  for (const name of names) writeFileSync(join(directory, name), `disposable test payload ${name}`);
  if (platform === 'windows') writeFileSync(join(directory, names[1]), `${hash(readFileSync(join(directory, names[0])))}  ${names[0]}\n`);
  return directory;
}
function hash(bytes) { return createHash('sha256').update(bytes).digest('hex'); }

test('manifest validates exact inventory, hashes, source and Windows installer sidecar', async t => {
  const { createManifest, validateDirectory, deriveSource } = await import(moduleUrl);
  const root = fixture(t); commit(root); const source = deriveSource(root);
  for (const platform of ['android', 'windows']) {
    const directory = payloadDirectory(t, root, platform);
    const manifest = createManifest({ root, platform, directory });
    assert.equal(manifest.sourceCommit, source.sha); assert.equal(manifest.signing, platform === 'android' ? 'release-key' : 'unsigned');
    if (platform === 'android') {
      assert.deepEqual(manifest.files.map(f => f.name), ['Clover-0.1.1.apk', 'Clover-android-SHA256SUMS']);
      assert.equal(readFileSync(join(directory, 'Clover-android-SHA256SUMS'), 'utf8'), `${manifest.files[0].sha256}  Clover-0.1.1.apk\n`);
    } else assert.equal(manifest.files.length, 7);
    assert.deepEqual(validateDirectory({ root, platform, directory }).manifest, manifest);
    assert.deepEqual(createManifest({ root, platform, directory }), manifest);
    writeFileSync(join(directory, manifest.files[0].name), 'tampered');
    assert.throws(() => validateDirectory({ root, platform, directory }), /hash|checksum|metadata/);
  }
});

test('manifest refuses unexpected files, symlinks, stale source and wrong sidecar', async t => {
  const { createManifest, validateDirectory } = await import(moduleUrl);
  const root = fixture(t); commit(root);
  const directory = payloadDirectory(t, root, 'android');
  writeFileSync(join(directory, 'unexpected'), 'no');
  assert.throws(() => createManifest({ root, platform: 'android', directory }), /inventory|[Uu]nexpected/);
  const apk = join(directory, 'Clover-0.1.1.apk');
  rmSync(apk);
  (process.platform === 'win32' ? linkSync : symlinkSync)(join(directory, 'unexpected'), apk);
  assert.throws(() => createManifest({ root, platform: 'android', directory }), /regular|link/);
  rmSync(apk); rmSync(join(directory, 'unexpected')); writeFileSync(apk, 'restored'); createManifest({ root, platform: 'android', directory });
  commit(root, 'core/changed', 'next');
  assert.throws(() => validateDirectory({ root, platform: 'android', directory }), /inventory|source|version/);
  const windows = payloadDirectory(t, root, 'windows', '0.1.2');
  writeFileSync(join(windows, 'CloverWindows-0.1.2-win-x64-Setup.exe.sha256'), `${'0'.repeat(64)}  CloverWindows-0.1.2-win-x64-Setup.exe\n`);
  assert.throws(() => createManifest({ root, platform: 'windows', directory: windows }), /sidecar/);
});
function publicationApi({ source, platform, manifest, assets = [], releases, object }) {
  const release = { id: 1, tag_name: source.tag, target_commitish: source.sha, draft: false, prerelease: false };
  return { list(path) { if (path === 'releases') return releases || [release]; if (path === 'releases/1/assets') return assets; throw new Error(`unexpected list ${path}`); },
    json(path) { if (path.startsWith('git/ref/tags/')) return { object: object || { type: 'commit', sha: source.sha } }; throw new Error(`unexpected json ${path}`); },
    manifest() { return manifest; } };
}
function manifestAssets(manifest, brand = 'Clover') {
  return [...manifest.files, { name: `${brand.toLowerCase()}-${manifest.platform}-release.json`, bytes: Buffer.byteLength(JSON.stringify(manifest)), sha256: hash(JSON.stringify(manifest)) }].map((f, i) => ({ id: i + 1, name: f.name, size: f.bytes, state: 'uploaded', digest: `sha256:${f.sha256}` }));
}

function historicalAndroid(source, brand) {
  const names = [`${brand}-Service-${source.version}.apk`, `${brand}-Browser-${source.version}.apk`, `${brand}-android-SHA256SUMS`];
  const bytes = new Map(names.slice(0, 2).map(name => [name, Buffer.from(`historical fixture ${name}`)]));
  bytes.set(names[2], Buffer.from(names.slice(0, 2).map(name => `${hash(bytes.get(name))}  ${name}\n`).join('')));
  const manifest = { schemaVersion: 1, platform: 'android', version: source.version, count: source.count, tag: source.tag,
    sourceCommit: source.sha, signing: 'release-key', files: names.map(name => ({ name, bytes: bytes.get(name).length, sha256: hash(bytes.get(name)) })) };
  bytes.set(`${brand.toLowerCase()}-android-release.json`, Buffer.from(JSON.stringify(manifest)));
  return { bytes, manifest };
}

test('selection compares per-platform verified publications, not previous push, and ignores docs', async t => {
  const { deriveSource, createManifest, publishedBaseline, decideFromBaseline, affectedPlatforms, select } = await import(moduleUrl);
  const root = fixture(t); commit(root); const source = deriveSource(root);
  const directory = payloadDirectory(t, root, 'android'); const manifest = createManifest({ root, platform: 'android', directory });
  const api = publicationApi({ source, manifest, assets: manifestAssets(manifest) });
  assert.equal(publishedBaseline('android', { api }), source.sha);
  assert.equal(publishedBaseline('windows', { api }), null);
  commit(root, 'docs/notes.md'); assert.equal(decideFromBaseline({ root, platform: 'android', baseline: source.sha }).build, false);
  commit(root, 'apps/android/input'); commit(root, 'docs/later.md');
  assert.equal(decideFromBaseline({ root, platform: 'android', baseline: source.sha }).build, true);
  assert.equal(decideFromBaseline({ root, platform: 'windows', baseline: source.sha }).build, false);
  assert.deepEqual(affectedPlatforms(['apps/windows/input', 'docs/notes.md']), ['windows']);
  assert.deepEqual(affectedPlatforms(['.github/workflows/ci.yml']), ['android', 'windows']);
  assert.deepEqual(affectedPlatforms(['unknown-input']), ['android', 'windows']);
  assert.deepEqual(affectedPlatforms(['scripts/package-android.mjs', 'tests/android-release.test.mjs']), ['android']);
  const result = select({ root, repository: 'owner/repo', target: 'windows', api });
  assert.equal(result.android, false); assert.equal(result.android_changed, true); assert.equal(result.windows, true);
});

test('baseline fails closed on present malformed or incomplete manifests, asset digests, and wrong tags', async t => {
  const { deriveSource, createManifest, publishedBaseline } = await import(moduleUrl);
  const root = fixture(t); commit(root); const source = deriveSource(root);
  const directory = payloadDirectory(t, root, 'android'); const manifest = createManifest({ root, platform: 'android', directory });
  for (const mutate of [
    x => { x.manifest.sourceCommit = 'a'.repeat(40); },
    x => { x.assets.pop(); x.assets.push({ id: 55, name: 'clover-android-release.json', size: 9, state: 'uploaded' }); x.assets.shift(); },
    x => { x.assets[0].digest = `sha256:${'0'.repeat(64)}`; },
    x => { x.object = { type: 'commit', sha: 'b'.repeat(40) }; },
    x => { x.assets.push({ ...x.assets[0] }); },
  ]) {
    const input = { source, manifest: structuredClone(manifest), assets: manifestAssets(manifest) }; mutate(input);
    assert.throws(() => publishedBaseline('android', { api: publicationApi(input) }), /manifest|metadata|inventory|source|digest|asset|tag/i);
  }
  assert.equal(publishedBaseline('android', { api: publicationApi({ source, manifest, assets: [] }) }), null);
});

test('Android baseline rejects present mixed or extra remote inventory', async () => {
  const { publishedBaseline } = await import(moduleUrl);
  const source = { count: 1, version: '0.1.1', tag: 'v0.1.1', sha: 'a'.repeat(40) };
  for (const brand of ['Clover', 'Storage']) {
    const { manifest } = historicalAndroid(source, brand);
    const assets = manifestAssets(manifest, brand);
    assert.equal(publishedBaseline('android', { api: publicationApi({ source, manifest, assets }) }), source.sha);
    for (const name of ['Clover-0.1.1.apk', 'extra.apk', 'Clover-android-extra.txt']) {
      const extra = { ...assets[0], id: 90, name };
      assert.throws(() => publishedBaseline('android', { api: publicationApi({ source, manifest, assets: [...assets, extra] }) }), /inventory/, name);
    }
    const duplicateIds = assets.map(asset => ({ ...asset, id: assets[0].id }));
    assert.throws(() => publishedBaseline('android', { api: publicationApi({ source, manifest, assets: duplicateIds }) }), /inventory|duplicate/);
  }
});

test('Android manifest validation rejects mixed names, missing files, duplicates and non-array inventory', async () => {
  const { validateManifest } = await import(moduleUrl);
  const source = { count: 1, version: '0.1.1', tag: 'v0.1.1', sha: 'a'.repeat(40) };
  const { manifest } = historicalAndroid(source, 'Clover');
  const [service, browser, checksum] = manifest.files;
  const apk = { ...service, name: 'Clover-0.1.1.apk' };
  const invalid = [[apk, browser, checksum], [service, checksum], [apk, apk, checksum], [service, browser, apk, checksum],
    [apk, { ...checksum, name: 'Storage-android-SHA256SUMS' }], { apk, checksum }];
  for (const files of invalid) assert.throws(() => validateManifest({ ...manifest, files }, 'android', source), /inventory/);
});

test('selection skips source included by newer publication and rejects divergent history', async t => {
  const { decideFromBaseline } = await import(moduleUrl);
  const root = fixture(t); const old = commit(root); const newer = commit(root, 'apps/android/new');
  git(root, 'checkout', '--detach', old);
  assert.equal(decideFromBaseline({ root, platform: 'android', baseline: newer }).build, false);
  commit(root, 'apps/android/divergent');
  assert.throws(() => decideFromBaseline({ root, platform: 'android', baseline: newer }), /diverge/i);
});

test('GitHub inventory pagination is bounded, explicit and rejects API errors', async () => {
  const { githubClient } = await import(moduleUrl); let calls = 0;
  const run = (cmd, args, options) => { assert.equal(cmd, 'gh'); assert.equal(options.shell, false); calls++; assert.match(args[1], /per_page=100&page=/); return { status: 0, stdout: JSON.stringify(Array(100).fill({ id: 1 })) }; };
  assert.throws(() => githubClient('owner/repo', { run }).list('releases'), /pagination|20|limit/); assert.equal(calls, 20);
  assert.throws(() => githubClient('owner/repo', { run: () => ({ status: 1, stderr: 'HTTP 403 denied' }) }).json('releases/tags/v0.1.1', { optional: true }), /403/);
});

// Stateful command-boundary simulator only: disposable bytes, never a GitHub publication.
function fakeGitHub(source, { existing = false, downloadMsPerFile = 0 } = {}) {
  let release = existing ? { id: 31, tag_name: source.tag, target_commitish: source.sha, draft: false, prerelease: false, name: 'Original title', body: 'Original notes' } : null;
  let tag = existing ? source.sha : null, nextId = 100, latest = null;
  const assets = [], bytes = new Map(), writes = [], downloads = [];
  const ok = value => ({ status: 0, stdout: typeof value === 'string' ? value : JSON.stringify(value), stderr: '' });
  const missing = () => ({ status: 1, stdout: '', stderr: 'gh: Not Found (HTTP 404)' });
  const state = { assets, bytes, writes, downloads, failName: null, tamperName: null, mutateMetadata: null, extraReleases: [], tagOverride: null,
    get release() { return release; }, set release(value) { release = value; },
    seed(name, data) { const asset = { id: nextId++, name, size: data.length, state: 'uploaded', digest: `sha256:${hash(data)}`, download_count: 0, label: '' }; assets.push(asset); bytes.set(asset.id, Buffer.from(data)); return asset; },
    run(cmd, args, options) {
      if (cmd === 'git') return spawnSync(cmd, args, options);
      assert.equal(cmd, 'gh'); assert.equal(options.shell, false); assert.ok(options.timeout > 0); assert.ok(!args.includes('--clobber'));
      if (args[0] === 'api') {
        const path = args[1].replace(/^repos\/owner\/repo\//, '');
        if (args.includes('POST')) {
          const payload = JSON.parse(options.input); writes.push({ create: payload });
          release = { id: 31, ...payload }; tag = payload.target_commitish; return ok(release);
        }
        if (args.includes('PATCH')) { writes.push({ patch: JSON.parse(options.input) }); latest = release.id; return ok(release); }
        if (path.startsWith('releases?')) return ok([...(release ? [release] : []), ...state.extraReleases]);
        if (/^releases\/\d+\/assets\?/.test(path)) return ok(path.startsWith('releases/31/') ? structuredClone(assets) : []);
        if (path === 'releases/latest') return latest ? ok(release) : missing();
        if (path.startsWith('releases/tags/')) return release ? ok(release) : missing();
        if (path.startsWith('git/ref/tags/')) return (state.tagOverride || tag) ? ok({ object: { type: 'commit', sha: state.tagOverride || tag } }) : missing();
        if (path.startsWith('releases/assets/')) { const id = Number(path.split('/').at(-1)); return bytes.has(id) ? ok(bytes.get(id).toString()) : missing(); }
        throw new Error(`Unhandled API ${path}`);
      }
      if (args[0] === 'release' && args[1] === 'upload') {
        const path = args[3], name = basename(path); writes.push({ upload: name });
        if (state.failName === name) return { status: 1, stderr: 'simulated upload failure' };
        assert.ok(!assets.some(a => a.name === name), 'never replace assets'); state.seed(name, readFileSync(path)); return ok('');
      }
      if (args[0] === 'release' && args[1] === 'download') {
        const names = args.flatMap((arg, i) => arg === '--pattern' ? [args[i + 1]] : []), dir = args[args.indexOf('--dir') + 1];
        downloads.push({ names, uploaded: assets.map(a => a.name), timeout: options.timeout });
        const elapsed = names.length * downloadMsPerFile;
        if (elapsed > options.timeout) return { error: new Error(`simulated ETIMEDOUT: ${elapsed} ms exceeds ${options.timeout} ms`) };
        for (const name of names) {
          const asset = assets.find(a => a.name === name); assert.ok(asset);
          const data = Buffer.from(bytes.get(asset.id));
          if (state.tamperName === name) data[0] ^= 0xff; // Same size, unchanged remote digest metadata.
          writeFileSync(join(dir, name), data); asset.download_count++;
        }
        if (state.mutateMetadata) state.mutateMetadata(assets, names);
        return ok('');
      }
      throw new Error(`Unhandled gh command ${args.join(' ')}`);
    },
  };
  return state;
}

test('publisher creates one shared stable release, verifies bytes and is idempotent without metadata edits', async t => {
  const { deriveSource, createManifest, publish } = await import(moduleUrl);
  const root = fixture(t); commit(root); const source = deriveSource(root), fake = fakeGitHub(source);
  const androidDirectory = payloadDirectory(t, root, 'android'), windowsDirectory = payloadDirectory(t, root, 'windows');
  createManifest({ root, platform: 'android', directory: androidDirectory }); createManifest({ root, platform: 'windows', directory: windowsDirectory });
  const result = publish({ root, repository: 'owner/repo', androidDirectory, windowsDirectory, run: fake.run });
  assert.deepEqual(result.published, ['android', 'windows']);
  const uploads = fake.writes.filter(w => w.upload).map(w => w.upload);
  assert.deepEqual(uploads.slice(0, 3), ['Clover-0.1.1.apk', 'Clover-android-SHA256SUMS', 'clover-android-release.json']);
  assert.equal(uploads.length, 11); assert.equal(uploads.at(-1), 'clover-windows-release.json');
  const batches = [uploads.slice(0, 2), uploads.slice(2, 3), uploads.slice(3, -1), uploads.slice(-1)];
  assert.deepEqual(fake.downloads.map(d => d.names), batches);
  assert.ok(!fake.downloads[0].uploaded.includes('clover-android-release.json'));
  assert.ok(!fake.downloads[2].uploaded.includes('clover-windows-release.json'));
  const created = fake.writes.find(w => w.create).create;
  assert.equal(created.make_latest, 'false'); assert.equal(created.draft, false); assert.equal(created.prerelease, false);
  assert.match(created.body, /unsigned/i); assert.match(created.body, /local|pairing|replication/i);
  const writeCount = fake.writes.length;
  fake.downloads.length = 0;
  publish({ root, repository: 'owner/repo', androidDirectory, windowsDirectory, run: fake.run });
  assert.equal(fake.writes.length, writeCount);
  assert.deepEqual(fake.downloads.map(d => d.names), [uploads.slice(0, 3), uploads.slice(3)]);
});

test('publisher budgets batched readback per allowlisted file', async t => {
  const { deriveSource, createManifest, publish } = await import(moduleUrl);
  const root = fixture(t); commit(root);
  const fake = fakeGitHub(deriveSource(root), { downloadMsPerFile: 60_000 });
  const windowsDirectory = payloadDirectory(t, root, 'windows');
  const manifest = createManifest({ root, platform: 'windows', directory: windowsDirectory });
  const marker = 'clover-windows-release.json';

  assert.deepEqual(publish({ root, repository: 'owner/repo', windowsDirectory, run: fake.run }).published, ['windows']);
  assert.deepEqual(fake.downloads.map(({ names, timeout }) => ({ names, timeout })), [
    { names: manifest.files.map(file => file.name), timeout: 120_000 * manifest.files.length },
    { names: [marker], timeout: 120_000 },
  ]);
  assert.ok(!fake.downloads[0].uploaded.includes(marker));
  assert.deepEqual(fake.writes.filter(write => write.upload).at(-1), { upload: marker });
});

test('publisher repairs only missing assets and never overwrites conflicts', async t => {
  const { deriveSource, createManifest, publish } = await import(moduleUrl);
  const root = fixture(t); commit(root); const source = deriveSource(root), fake = fakeGitHub(source, { existing: true });
  const androidDirectory = payloadDirectory(t, root, 'android'); createManifest({ root, platform: 'android', directory: androidDirectory });
  fake.seed('unrelated.txt', Buffer.from('preserved'));
  fake.seed('Clover-0.1.1.apk', readFileSync(join(androidDirectory, 'Clover-0.1.1.apk')));
  fake.failName = 'Clover-android-SHA256SUMS';
  assert.throws(() => publish({ root, repository: 'owner/repo', androidDirectory, run: fake.run }), /failure/);
  assert.ok(!fake.assets.some(a => a.name === 'clover-android-release.json'));
  fake.failName = null;
  publish({ root, repository: 'owner/repo', androidDirectory, run: fake.run });
  assert.equal(fake.release.name, 'Original title'); assert.equal(fake.release.body, 'Original notes'); assert.ok(!fake.writes.some(w => w.patch || w.create));
  assert.ok(!fake.writes.some(w => w.upload === 'Clover-0.1.1.apk'));
  const conflict = fakeGitHub(source, { existing: true }); conflict.seed('Clover-0.1.1.apk', Buffer.from('conflict'));
  assert.throws(() => publish({ root, repository: 'owner/repo', androidDirectory, run: conflict.run }), /digest|hash|size|conflict/i);
  assert.equal(conflict.writes.length, 0);
});

test('publisher rejects readback tampering, existing metadata mutation, wrong-source releases and dirty source', async t => {
  const { deriveSource, createManifest, publish } = await import(moduleUrl);
  const root = fixture(t); commit(root); const source = deriveSource(root);
  const androidDirectory = payloadDirectory(t, root, 'android'); createManifest({ root, platform: 'android', directory: androidDirectory });
  const tampered = fakeGitHub(source); tampered.tamperName = 'Clover-0.1.1.apk';
  assert.throws(() => publish({ root, repository: 'owner/repo', androidDirectory, run: tampered.run }), /hash|digest|size/i);
  assert.ok(!tampered.assets.some(a => a.name === 'clover-android-release.json'));
  const metadata = fakeGitHub(source, { existing: true }); metadata.seed('unrelated.txt', Buffer.from('preserve'));
  metadata.mutateMetadata = assets => { assets[0].label = 'changed'; };
  assert.throws(() => publish({ root, repository: 'owner/repo', androidDirectory, run: metadata.run }), /preserv|metadata|changed/i);
  const changed = fakeGitHub(source);
  changed.mutateMetadata = (assets, names) => {
    if (names.includes('Clover-0.1.1.apk')) assets.find(a => a.name === 'Clover-0.1.1.apk').id += 1000;
  };
  assert.throws(() => publish({ root, repository: 'owner/repo', androidDirectory, run: changed.run }), /asset changed during readback/);
  assert.ok(!changed.assets.some(a => a.name === 'clover-android-release.json'));
  for (const mutation of [{ draft: true }, { prerelease: true }, { target_commitish: 'a'.repeat(40) }]) {
    const wrong = fakeGitHub(source, { existing: true }); Object.assign(wrong.release, mutation);
    assert.throws(() => publish({ root, repository: 'owner/repo', androidDirectory, run: wrong.run }), /source|draft|stable|release/i); assert.equal(wrong.writes.length, 0);
  }
  const wrongTag = fakeGitHub(source, { existing: true }); wrongTag.tagOverride = 'b'.repeat(40);
  assert.throws(() => publish({ root, repository: 'owner/repo', androidDirectory, run: wrongTag.run }), /source|tag/i); assert.equal(wrongTag.writes.length, 0);
  writeFileSync(join(root, 'dirty'), 'no');
  assert.throws(() => publish({ root, repository: 'owner/repo', androidDirectory, run: fakeGitHub(source).run }), /clean/i);
});

test('publisher has no writes without successful platform artifacts', async t => {
  const { publish } = await import(moduleUrl); const root = fixture(t); commit(root);
  const result = publish({ root, repository: 'owner/repo', run: () => { throw new Error('must not call commands'); } });
  assert.deepEqual(result.published, []);
});

test('CLI exposes manifest, select GitHub outputs, publish no-op and rejects unsupported options', async t => {
  const { main } = await import(moduleUrl); const root = fixture(t); commit(root);
  const directory = payloadDirectory(t, root, 'android'), output = join(directory, '..', `release-output-${process.pid}`);
  t.after(() => rmSync(output, { force: true }));
  const manifest = main(['manifest', '--platform', 'android', '--directory', directory], { root, output: () => {} });
  assert.equal(manifest.platform, 'android');
  const run = (cmd, args, opts) => cmd === 'git' ? spawnSync(cmd, args, opts) : { status: 0, stdout: '[]' };
  const selection = main(['select', '--repository', 'owner/repo', '--target', 'windows', '--github-output', output], { root, run, output: () => {} });
  assert.equal(selection.windows, true); assert.equal(selection.android, false);
  assert.match(readFileSync(output, 'utf8'), /android=false\nwindows=true\nandroid_changed=true\nwindows_changed=true\nreasons=\{/);
  assert.deepEqual(main(['publish', '--repository', 'owner/repo'], { root, output: () => {} }).published, []);
  for (const argv of [['version', '--repository', 'owner/repo'], ['manifest', '--platform', 'android'], ['select', '--repository', '../repo'], ['select', '--repository', 'owner/repo', '--target', 'auto', '--target', 'all'], ['publish', '--repository', 'owner/repo', '--directory', directory]]) assert.throws(() => main(argv, { root, run, output: () => {} }), /option|directory|repository|[Uu]sage|[Ii]nvalid/);
});

test('publisher lets successful Windows complete after Android upload failure without advancing Android baseline', async t => {
  const { deriveSource, createManifest, publish, publishedBaseline, githubClient } = await import(moduleUrl);
  const root = fixture(t); commit(root); const source = deriveSource(root), fake = fakeGitHub(source);
  const androidDirectory = payloadDirectory(t, root, 'android'), windowsDirectory = payloadDirectory(t, root, 'windows');
  createManifest({ root, platform: 'android', directory: androidDirectory }); createManifest({ root, platform: 'windows', directory: windowsDirectory });
  fake.failName = 'Clover-0.1.1.apk';
  assert.throws(() => publish({ root, repository: 'owner/repo', androidDirectory, windowsDirectory, run: fake.run }), /verified platforms: windows/);
  const api = githubClient('owner/repo', { run: fake.run });
  assert.equal(publishedBaseline('android', { api }), null); assert.equal(publishedBaseline('windows', { api }), source.sha);
});

test('publisher preflights every existing platform asset before any new upload', async t => {
  const { deriveSource, createManifest, publish } = await import(moduleUrl);
  const root = fixture(t); commit(root); const source = deriveSource(root), fake = fakeGitHub(source, { existing: true });
  const androidDirectory = payloadDirectory(t, root, 'android'); createManifest({ root, platform: 'android', directory: androidDirectory });
  fake.seed('Clover-android-SHA256SUMS', Buffer.from('conflicting checksum'));
  assert.throws(() => publish({ root, repository: 'owner/repo', androidDirectory, run: fake.run }), /digest|size|hash/);
  assert.equal(fake.writes.length, 0);
  const corrupted = fakeGitHub(source, { existing: true });
  corrupted.seed('Clover-0.1.1.apk', readFileSync(join(androidDirectory, 'Clover-0.1.1.apk')));
  corrupted.tamperName = 'Clover-0.1.1.apk';
  assert.throws(() => publish({ root, repository: 'owner/repo', androidDirectory, run: corrupted.run }), /downloaded hash/);
  assert.equal(corrupted.writes.length, 0);
});

test('publisher refuses local historical artifacts and cannot mix new Android output into old tags', async t => {
  const { deriveSource, createManifest, publish } = await import(moduleUrl);
  const root = fixture(t); commit(root); const source = deriveSource(root);
  const current = payloadDirectory(t, root, 'android'); createManifest({ root, platform: 'android', directory: current });
  for (const brand of ['Clover', 'Storage']) {
    const { bytes } = historicalAndroid(source, brand);
    const historical = mkdtempSync(join(scratch, 'historical-android-'));
    t.after(() => rmSync(historical, { recursive: true, force: true }));
    const fake = fakeGitHub(source, { existing: true });
    for (const [name, data] of bytes) { writeFileSync(join(historical, name), data); fake.seed(name, data); }
    assert.throws(() => createManifest({ root, platform: 'android', directory: historical }), /inventory/);
    assert.throws(() => publish({ root, repository: 'owner/repo', androidDirectory: historical, run: fake.run }), /inventory/);
    assert.throws(() => publish({ root, repository: 'owner/repo', androidDirectory: current, run: fake.run }), /inventory/);
    assert.deepEqual(fake.writes, []);
  }
});

test('publisher does not promote an older new release above a numerically newer stable release', async t => {
  const { deriveSource, createManifest, publish } = await import(moduleUrl);
  const root = fixture(t); commit(root); const fake = fakeGitHub(deriveSource(root));
  fake.extraReleases.push({ id: 99, tag_name: 'v0.1.10', target_commitish: 'a'.repeat(40), draft: false, prerelease: false });
  const androidDirectory = payloadDirectory(t, root, 'android'); createManifest({ root, platform: 'android', directory: androidDirectory });
  publish({ root, repository: 'owner/repo', androidDirectory, run: fake.run });
  assert.ok(!fake.writes.some(w => w.patch));
});

test('annotated tags are dereferenced with cycle and chain bounds; API manifest bytes are verified', async () => {
  const { resolveTag, githubClient } = await import(moduleUrl);
  const sha = 'a'.repeat(40), tagSha = 'b'.repeat(40);
  assert.equal(resolveTag({ json: path => path.startsWith('git/ref/') ? { object: { type: 'tag', sha: tagSha } } : { object: { type: 'commit', sha } } }, 'v0.1.1'), sha);
  assert.throws(() => resolveTag({ json: () => ({ object: { type: 'tag', sha: tagSha } }) }, 'v0.1.1'), /chain/);
  let count = 0;
  assert.throws(() => resolveTag({ json: () => ({ object: { type: 'tag', sha: (++count).toString(16).padStart(40, '0') } }) }, 'v0.1.1'), /chain/);
  assert.equal(count, 17);
  const text = '{"test":true}', asset = { id: 1, name: 'clover-android-release.json', size: Buffer.byteLength(text), state: 'uploaded', digest: `sha256:${hash(text)}` };
  const client = githubClient('owner/repo', { run: () => ({ status: 0, stdout: text }) });
  assert.deepEqual(client.manifest(asset), { test: true });
  assert.throws(() => client.manifest({ ...asset, digest: `sha256:${'0'.repeat(64)}` }), /digest/);
  assert.throws(() => client.manifest({ ...asset, size: 65537 }), /large/);
});

test('separate platform publication sources preserve unchanged Android identity while rebuilding Windows', async t => {
  const { deriveSource, createManifest, select } = await import(moduleUrl);
  const root = fixture(t); commit(root); const windowsSource = deriveSource(root);
  const windowsDirectory = payloadDirectory(t, root, 'windows'); const windows = createManifest({ root, platform: 'windows', directory: windowsDirectory });
  commit(root, 'apps/android/new'); const androidSource = deriveSource(root);
  const androidDirectory = payloadDirectory(t, root, 'android', androidSource.version); const android = createManifest({ root, platform: 'android', directory: androidDirectory });
  commit(root, 'apps/windows/new'); commit(root, 'docs/only.md');
  const api = {
    list(path) {
      if (path === 'releases') return [{ id: 1, tag_name: windowsSource.tag, target_commitish: windowsSource.sha, draft: false, prerelease: false }, { id: 2, tag_name: androidSource.tag, target_commitish: androidSource.sha, draft: false, prerelease: false }];
      return path.includes('/1/') ? manifestAssets(windows) : manifestAssets(android);
    },
    manifest(asset) { return asset.name.includes('android') ? android : windows; },
    json(path) { return { object: { type: 'commit', sha: path.endsWith(androidSource.tag) ? androidSource.sha : windowsSource.sha } }; },
  };
  const result = select({ root, repository: 'owner/repo', api });
  assert.equal(result.android, false); assert.equal(result.windows, true);
  assert.equal(result.reasons.android.baseline, androidSource.sha); assert.equal(result.reasons.windows.baseline, windowsSource.sha);
});

test('auto selection builds only Android for Android packaging changes against verified historical baselines', async t => {
  const { deriveSource, createManifest, select } = await import(moduleUrl);
  const root = fixture(t); commit(root); const source = deriveSource(root);
  const directory = payloadDirectory(t, root, 'windows');
  const windows = createManifest({ root, platform: 'windows', directory });
  const selectors = ['Storage', 'Clover'].map(brand => {
    const { manifest } = historicalAndroid(source, brand);
    const assets = [...manifestAssets(windows), ...manifestAssets(manifest, brand).map(a => ({ ...a, id: a.id + 100 }))];
    const api = publicationApi({ source, assets });
    api.manifest = asset => asset.name.endsWith('android-release.json') ? manifest : windows;
    return () => select({ root, repository: 'owner/repo', api });
  });
  commit(root, 'docs/release-notes.md');
  for (const selectPlatform of selectors) {
    const result = selectPlatform();
    assert.deepEqual([result.android, result.windows], [false, false]);
    assert.equal(result.reasons.android.baseline, source.sha);
    assert.equal(result.reasons.windows.baseline, source.sha);
  }
  commit(root, 'scripts/package-android.mjs');
  for (const selectPlatform of selectors) {
    const result = selectPlatform();
    assert.deepEqual([result.android, result.windows], [true, false]);
    assert.deepEqual([result.android_changed, result.windows_changed], [true, false]);
  }
});

test('manifest schema rejects traversal, control characters, case collisions, duplicates and stale versions', async t => {
  const { deriveSource, createManifest, validateManifest } = await import(moduleUrl);
  const root = fixture(t); commit(root); const source = deriveSource(root);
  const directory = payloadDirectory(t, root, 'android'), manifest = createManifest({ root, platform: 'android', directory });
  for (const name of ['../escape.apk', '/absolute.apk', 'bad\nname.apk', 'Clover-Browser-0.1.1.apk', 'clover-browser-0.1.1.apk']) {
    const invalid = structuredClone(manifest); invalid.files[0].name = name;
    assert.throws(() => validateManifest(invalid, 'android', source), /inventory/);
  }
  for (const mutation of [{ version: '0.1.0' }, { signing: 'debug' }, { schemaVersion: 2 }, { count: 0 }]) assert.throws(() => validateManifest({ ...manifest, ...mutation }, 'android', source), /source|schema|version/);
  const malformed = structuredClone(manifest); malformed.files[0].sha256 = 'A'.repeat(64);
  assert.throws(() => validateManifest(malformed, 'android', source), /metadata/);
});

test('real CLI derives committed fixture identity and version ceiling refuses wrapped native versions', async t => {
  const { deriveSource } = await import(moduleUrl); const root = fixture(t); commit(root);
  mkdirSync(join(root, 'scripts')); writeFileSync(join(root, 'scripts/release.mjs'), readFileSync(moduleUrl));
  git(root, 'add', '.'); git(root, 'commit', '-m', 'CLI fixture');
  const child = spawnSync(process.execPath, [join(root, 'scripts/release.mjs'), 'version'], { encoding: 'utf8' });
  assert.equal(child.status, 0, child.stderr); assert.equal(JSON.parse(child.stdout).count, 2); assert.equal(JSON.parse(child.stdout).sha, git(root, 'rev-parse', 'HEAD'));
  for (const count of ['0', '65535', '9007199254740993']) {
    const run = (cmd, args, opts) => args.includes('--count') ? { status: 0, stdout: count } : spawnSync(cmd, args, opts);
    assert.throws(() => deriveSource(root, { run }), /1\.\.65534/);
  }
});

test('older publisher exits without creating a release when a newer platform publication already includes it', async t => {
  const { deriveSource, createManifest, publish } = await import(moduleUrl);
  const root = fixture(t); const old = commit(root), androidDirectory = payloadDirectory(t, root, 'android');
  createManifest({ root, platform: 'android', directory: androidDirectory });
  commit(root, 'apps/android/new'); const newer = deriveSource(root), newerDirectory = payloadDirectory(t, root, 'android', newer.version);
  const manifest = createManifest({ root, platform: 'android', directory: newerDirectory }), fake = fakeGitHub(newer, { existing: true });
  for (const name of [...manifest.files.map(f => f.name), 'clover-android-release.json']) fake.seed(name, readFileSync(join(newerDirectory, name)));
  git(root, 'checkout', '--detach', old);
  const result = publish({ root, repository: 'owner/repo', androidDirectory, run: fake.run });
  assert.deepEqual(result.published, []); assert.deepEqual(result.skipped, ['android']); assert.equal(fake.writes.length, 0);
});

test('version uses full committed Git count and refuses unborn/shallow history', async t => {
  const { deriveSource, main } = await import(moduleUrl);
  const root = fixture(t);
  assert.throws(() => deriveSource(root), /committed|HEAD|unborn/);
  commit(root); const sha = commit(root, 'docs/readme.md');
  assert.deepEqual(deriveSource(root), { count: 2, version: '0.1.2', tag: 'v0.1.2', sha });
  const output = join(scratch, `clover-output-${process.pid}`); t.after(() => rmSync(output, { force: true }));
  main(['version', '--github-output', output], { root, output: () => {} });
  assert.match(readFileSync(output, 'utf8'), /version=0.1.2\ntag=v0.1.2\nsha=/);
  const shallow = join(root, 'shallow');
  const r = spawnSync('git', ['clone', '--no-local', '--depth=1', root, shallow], { encoding: 'utf8' }); assert.equal(r.status, 0, r.stderr);
  assert.throws(() => deriveSource(shallow), /[Ff]ull|shallow/);
});

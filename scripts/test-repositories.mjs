import assert from 'node:assert/strict';
import { spawn, spawnSync } from 'node:child_process';
import { once } from 'node:events';
import { mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, isAbsolute, join, relative, resolve, sep } from 'node:path';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';
import { gunzipSync } from 'node:zlib';

const checkout = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const fixture = JSON.parse(readFileSync(join(checkout, 'contracts/repository-vectors.json'), 'utf8'));

function subset(actual, expected, where) {
  if (Array.isArray(expected)) {
    assert.ok(Array.isArray(actual), where);
    assert.equal(actual.length, expected.length, where);
    expected.forEach((value, i) => subset(actual[i], value, `${where}[${i}]`));
  } else if (expected && typeof expected === 'object') {
    assert.ok(actual && typeof actual === 'object' && !Array.isArray(actual), where);
    for (const [key, value] of Object.entries(expected)) {
      assert.ok(Object.hasOwn(actual, key), `${where}.${key} missing`);
      subset(actual[key], value, `${where}.${key}`);
    }
  } else assert.deepEqual(actual, expected, where);
}

function runner(executable, args, repository) {
  const child = spawn(executable, [...args, '--repository-conformance', repository], {
    stdio: ['pipe', 'pipe', 'inherit'],
  });
  const finished = once(child, 'close');
  finished.catch(() => {}); // Also propagate spawn errors through the read or close path.
  const lines = createInterface({ input: child.stdout })[Symbol.asyncIterator]();
  const timer = setTimeout(() => child.kill(), 60_000);
  child.stdin.on('error', () => {}); // A crashed runner is surfaced by EOF and its exit code.
  return {
    async execute(input) {
      child.stdin.write(`${JSON.stringify(input)}\n`);
      const line = await lines.next();
      assert.ok(!line.done, 'repository runner closed without a response');
      return { answer: JSON.parse(line.value), bytes: Buffer.byteLength(line.value, 'utf8') };
    },
    async close() {
      child.stdin.end();
      try {
        assert.ok((await lines.next()).done, 'unexpected extra runner output');
        const [code, signal] = await finished;
        assert.equal(code, 0, `repository runner exited with ${signal ?? code}`);
      } finally { clearTimeout(timer); child.kill(); }
    },
  };
}

const project = join(checkout, 'apps/windows/Clover.Tests/Clover.Tests.csproj');
const [override, ...overrideArgs] = process.argv.slice(2);
if (!override) {
  const build = spawnSync('dotnet', ['build', project, '-c', 'Release', '--nologo'], { stdio: 'inherit', timeout: 180_000 });
  if (build.error) throw build.error;
  assert.equal(build.status, 0, 'repository conformance harness did not build');
}
const command = override ?? 'dotnet';
const args = override ? overrideArgs : [join(dirname(project), 'bin/Release/net10.0/Clover.Tests.dll')];

// Windows temp directories may use a short name that .NET expands when it
// returns an absolute blob path. Give both runtimes the same physical root.
const temp = realpathSync.native(process.env.TMPDIR || tmpdir());
for (const vector of fixture.cases) {
  const root = mkdtempSync(join(temp, 'clover-repository-'));
  const values = new Map([['root', root]]);
  function expand(value) {
    if (typeof value === 'string' && value.startsWith('$')) {
      const [, key, suffix] = /^\$(\w+)(\/.*)?$/.exec(value) ?? [];
      assert.ok(values.has(key), `unknown variable ${value}`);
      return suffix ? join(values.get(key), suffix.slice(1)) : values.get(key);
    }
    if (Array.isArray(value)) return value.map(expand);
    if (value && typeof value === 'object') {
      if (Object.hasOwn(value, '$repeat')) return value.$repeat[0].repeat(value.$repeat[1]);
      return Object.fromEntries(Object.entries(value).map(([k, v]) => [k, expand(v)]));
    }
    return value;
  }
  function fixturePath(path) {
    const full = resolve(expand(path)), fromRoot = relative(root, full);
    assert.ok(fromRoot && !isAbsolute(fromRoot) && fromRoot !== '..' && !fromRoot.startsWith(`..${sep}`), `fixture file escaped its repository: ${full} is outside ${root}`);
    return full;
  }
  let engine = runner(command, args, root);
  try {
    for (const [index, step] of vector.steps.entries()) {
      const where = `${vector.name} step ${index + 1} (${step.op ?? Object.keys(step)[0]})`;
      if (step.seed) {
        for (const [name, data] of Object.entries(step.seed)) {
          const file = fixturePath(`$root/${name}`);
          mkdirSync(dirname(file), { recursive: true });
          writeFileSync(file, gunzipSync(Buffer.from(data, 'base64')), { flag: 'wx' });
        }
      } else if (step.write) writeFileSync(fixturePath(step.write), step.text, 'utf8');
      else if (step.file) assert.equal(readFileSync(fixturePath(step.file), 'utf8'), step.text, where);
      else if (step.different) assert.notEqual(...expand(step.different), where);
      else if (step.reopen) {
        await engine.close();
        engine = runner(command, args, root);
      } else {
        assert.ok(step.op, where);
        const actor = fixture.actors[step.actor ?? 'owner'];
        assert.ok(actor, where);
        for (let attempt = 0; attempt < (step.repeat ?? 1); attempt++) {
          const { answer, bytes } = await engine.execute({ actor, command: { op: step.op, args: expand(step.args) } });
          subset(answer, expand(step.expect), where);
          if (step.maxBytes) assert.ok(bytes <= step.maxBytes, `${where}: response is ${bytes} bytes`);
          if (step.length) {
            const count = answer.result[step.length.field]?.length;
            assert.ok(Number.isInteger(count) && count >= step.length.min && count <= step.length.max, `${where}: item count is ${count}`);
          }
          for (const [key, path] of Object.entries(step.capture ?? {})) {
            const value = path.split('.').reduce((record, segment) => record?.[segment], answer);
            assert.ok(typeof value === 'string' && value, `${where}: missing ${path}`);
            values.set(key, value);
          }
        }
      }
    }
    console.log(`PASS ${vector.name}`);
  } finally {
    try { await engine.close(); }
    finally { rmSync(root, { recursive: true, force: true }); }
  }
}

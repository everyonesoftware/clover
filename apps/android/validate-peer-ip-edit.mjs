// Opt-in exact scoped Android egress against a disposable host-loopback TLS peer.
import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { once } from 'node:events';
import { readFileSync } from 'node:fs';
import { setTimeout as delay } from 'node:timers/promises';
import { createServer } from 'node:tls';

const [serial, avd] = process.argv.slice(2);
assert.match(serial ?? '', /^emulator-\d+$/, 'Pass the serial of your task-owned emulator');
assert.ok(avd, 'Pass the exact name of that task-owned AVD');
const adb = (...args) => execFileSync('adb', ['-s', serial, ...args], { encoding: 'utf8', timeout: 5_000 });
assert.equal(adb('emu', 'avd', 'name').split('\n')[0].trim(), avd);
assert.equal(adb('shell', 'getprop', 'sys.boot_completed').trim(), '1');

const pkg = 'com.everyonesoftware.clover.service';
const method = `${pkg}.pairing.OverviewRouteTest#healthCompletesOnConscryptWithTheProtectedAndroidIdentityInBothRoles`;
const [pinPath, readyPath, heldPath] = ['pin', 'ready', 'held'].map((name) => `cache/ip-edit-fixture-${name}`);
adb('shell', 'run-as', pkg, 'rm', '-f', pinPath, readyPath, heldPath);
const pfx = readFileSync(new URL('./service/src/test/resources/peer-exchange/receiver.p12', import.meta.url));
const alpn = 'clover-device-overview/2';
const sockets = new Set(), requests = [];
let accepted = 0, rejected = 0, clientPin, failure, instrument;
const server = createServer({ pfx, passphrase: 'fixture-pass', ALPNProtocols: [alpn],
  requestCert: true, rejectUnauthorized: false }, (socket) => {
  const index = accepted;
  socket.setTimeout(6_000, () => socket.destroy());
  socket.on('error', (error) => { if (index !== 4) failure ??= error; });
  try {
    assert.notEqual(index, 2, 'The wrong pin must fail before the Android peer authenticates');
    assert.equal(socket.alpnProtocol, alpn);
    const leaf = socket.getPeerCertificate().raw;
    assert.ok(leaf);
    assert.equal(createHash('sha256').update(leaf).digest('hex'), clientPin);
  } catch (error) { failure ??= error; socket.destroy(); return; }
  let bytes = Buffer.alloc(0);
  socket.on('data', (chunk) => {
    try {
      bytes = Buffer.concat([bytes, chunk]);
      if (bytes.length < 17) return;
      assert.deepEqual(bytes, Buffer.from([1, ...Array(16).fill(0)]));
      assert.ok(!requests.includes(index), 'More than one request on a TLS stream');
      requests.push(index);
      if (index === 4) adb('shell', 'run-as', pkg, 'touch', heldPath);
      else socket.end(Buffer.from([2, 0, 0, 0])); // Valid inventory-unavailable response, no route offers.
    } catch (error) { failure ??= error; socket.destroy(); }
  });
});
server.on('connection', (socket) => {
  accepted++;
  sockets.add(socket);
  socket.on('close', () => sockets.delete(socket));
});
server.on('tlsClientError', (error) => { if (accepted === 2) rejected++; else failure ??= error; });

try {
  server.listen(48556, '127.0.0.1');
  await once(server, 'listening');
  instrument = spawn('adb', ['-s', serial, 'shell', 'am', 'instrument', '-w', '-r', '-e', 'class', method,
    '-e', 'exerciseScopedIpEditing', 'true', `${pkg}.test/androidx.test.runner.AndroidJUnitRunner`], { timeout: 60_000 });
  let output = '';
  instrument.stdout.on('data', (part) => { output += part; });
  instrument.stderr.on('data', (part) => { output += part; });
  const done = once(instrument, 'close');
  const deadline = Date.now() + 20_000;
  while (!clientPin && instrument.exitCode === null && Date.now() < deadline) {
    const probe = adb('shell', 'run-as', pkg, 'sh', '-c', `"if test -s ${pinPath}; then cat ${pinPath}; fi"`).trim().toLowerCase();
    if (/^[0-9a-f]{64}$/.test(probe)) clientPin = probe;
    else await delay(100);
  }
  if (clientPin) adb('shell', 'run-as', pkg, 'touch', readyPath);
  const [code] = await done;
  console.log(output.trim());
  console.log(`Host fixture: ${accepted} TCP connections, ${requests.length} authenticated requests, ${rejected} pin rejection.`);
  if (failure) throw failure;
  assert.equal(code, 0);
  assert.match(output, /OK \(1 test\)/);
  assert.deepEqual([...output.matchAll(/^INSTRUMENTATION_STATUS_CODE: (-?\d+)\s*$/gm)].map((match) => Number(match[1])), [1, 0]);
  assert.equal(accepted, 5);
  assert.equal(rejected, 1);
  assert.deepEqual(requests, [1, 3, 4, 5]);
} finally {
  instrument?.kill();
  for (const socket of sockets) socket.destroy();
  server.close();
  adb('shell', 'run-as', pkg, 'rm', '-f', pinPath, readyPath, heldPath);
}
// Opt-in real Android egress against a synthetic, host-loopback mTLS peer.
import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { once } from 'node:events';
import { readFileSync } from 'node:fs';
import { setTimeout as delay } from 'node:timers/promises';
import { createServer } from 'node:tls';

const [serial, avd] = process.argv.slice(2);
assert.match(serial ?? '', /^emulator-\d+$/, 'Pass the explicit serial of your task-owned emulator');
assert.ok(avd, 'Pass the exact name of that task-owned AVD');
const adb = (...args) => execFileSync('adb', ['-s', serial, ...args], { encoding: 'utf8', timeout: 5_000 });
assert.equal(adb('emu', 'avd', 'name').split('\n')[0].trim(), avd);
assert.equal(adb('shell', 'getprop', 'sys.boot_completed').trim(), '1');
const pkg = 'com.everyonesoftware.clover.service';
const method = `${pkg}.pairing.OverviewRouteTest#healthCompletesOnConscryptWithTheProtectedAndroidIdentityInBothRoles`;
const alpn = 'clover-device-overview/2';
const pinPath = 'cache/ping-fixture-client-pin', readyPath = 'cache/ping-fixture-ready';
adb('shell', 'run-as', pkg, 'rm', '-f', pinPath, readyPath);
const fixture = readFileSync(new URL('./service/src/test/resources/peer-exchange/receiver.p12', import.meta.url));
const sockets = new Set();
const replied = [], received = [];
let accepted = 0, clientPin, failure, instrument;
const server = createServer({ pfx: fixture, passphrase: 'fixture-pass', ALPNProtocols: [alpn],
  requestCert: true, rejectUnauthorized: false }, (socket) => {
  const index = ++accepted;
  sockets.add(socket);
  socket.on('close', () => sockets.delete(socket));
  socket.on('error', (error) => { if (index !== 2 && index !== 5) failure ??= error; });
  socket.setTimeout(6_000, () => socket.destroy(new Error('Scoped ping fixture socket timed out')));
  try {
    assert.ok(index <= 5, 'Unexpected socket after retirement or incomplete exchange');
    assert.equal(socket.alpnProtocol, alpn);
    const leaf = socket.getPeerCertificate().raw;
    assert.ok(leaf);
    assert.equal(createHash('sha256').update(leaf).digest('hex'), clientPin, 'Wrong Android TLS leaf');
  } catch (error) {
    failure ??= error;
    socket.destroy();
    return;
  }
  let input = Buffer.alloc(0), requested = false;
  socket.on('data', (chunk) => {
    try {
      input = Buffer.concat([input, chunk]);
      if (!requested) {
        if (input.length < 17) return;
        assert.deepEqual(input, Buffer.from([2, ...Array(16).fill(0)]));
        input = Buffer.alloc(0);
        requested = true;
        received.push(index);
        if (index !== 2) socket.write(Buffer.from([2]));
      } else {
        assert.notEqual(index, 2, 'No receipt is allowed after a missing first reply');
        assert.deepEqual(input, Buffer.from([3]));
        replied.push(index);
        if (index !== 5) socket.end(Buffer.from([4])); // Withhold completion on the final exchange.
      }
    } catch (error) {
      failure ??= error;
      socket.destroy();
    }
  });
});
server.on('tlsClientError', (error) => { failure ??= error; });

try {
  server.listen(48556, '127.0.0.1');
  await once(server, 'listening');
  instrument = spawn('adb', ['-s', serial, 'shell', 'am', 'instrument', '-w', '-r', '-e', 'class', method,
    '-e', 'exerciseScopedSavedPing', 'true', `${pkg}.test/androidx.test.runner.AndroidJUnitRunner`], { timeout: 50_000 });
  let output = '';
  instrument.stdout.on('data', (part) => { output += part; });
  instrument.stderr.on('data', (part) => { output += part; });
  const done = once(instrument, 'close');
  const deadline = Date.now() + 16_000;
  while (!clientPin && instrument.exitCode === null && Date.now() < deadline) {
    const probe = adb('shell', 'run-as', pkg, 'sh', '-c', `"if test -s ${pinPath}; then cat ${pinPath}; fi"`).trim().toLowerCase();
    if (/^[0-9a-f]{64}$/.test(probe)) clientPin = probe;
    else await delay(150);
  }
  if (clientPin) adb('shell', 'run-as', pkg, 'touch', readyPath);
  const [code] = await done;
  console.log(output.trim());
  console.log(`Host fixture: ${accepted} TLS connections, ${received.length} requests, ${replied.length} receipts.`);
  if (failure) throw failure;
  assert.equal(code, 0);
  assert.ok(/OK \(1 test\)/.test(output), 'Scoped ping instrumentation did not pass');
  assert.deepEqual([...output.matchAll(/^INSTRUMENTATION_STATUS_CODE: (-?\d+)\s*$/gm)].map((match) => Number(match[1])), [1, 0]);
  assert.equal(accepted, 5);
  assert.deepEqual(received, [1, 2, 3, 4, 5]);
  assert.deepEqual(replied, [1, 3, 4, 5]);
  console.log('Verified three completed replies, one unanswered gap, one incomplete exchange, and retirement on route or enrollment replacement.');
} finally {
  instrument?.kill();
  for (const socket of sockets) socket.destroy();
  server.close();
}

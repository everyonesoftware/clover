// Opt-in emulator fixture. Install the debug Service and its test APK first.
// Usage: node validate-lan-capability.mjs emulator-6230 false
import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
import { createSocket } from 'node:dgram';
import { once } from 'node:events';
import { createServer } from 'node:net';
import { setTimeout as delay } from 'node:timers/promises';

const [serial, listener] = process.argv.slice(2);
assert.match(serial ?? '', /^emulator-\d+$/);
assert.match(listener ?? '', /^(true|false)$/);
const adb = (...args) => execFileSync('adb', ['-s', serial, ...args], { encoding: 'utf8', timeout: 5_000 });
// The guest reaches the host's loopback using the emulator's gateway alias.
// Boot completion alone doesn't guarantee Wi-Fi has associated or has a route.
adb('shell', 'svc wifi enable');
let route;
for (let attempt = 0; attempt < 30; ++attempt) {
    route = adb('shell', 'ip -4 route get 10.0.2.2 2>&1 || true').trim();
    if (/\bdev wlan0\b.*\bsrc (?:\d+\.){3}\d+\b/.test(route)) break;
    await delay(1_000);
}
assert.match(route, /\bdev wlan0\b.*\bsrc (?:\d+\.){3}\d+\b/, 'Guest has no IPv4 Wi-Fi route to the host fixture');
const firstPort = 48765;
const host = '127.0.0.1';
const probes = [new Map(), new Map(), new Map()];
const tcp = [];
const udp = probes.map((queries, index) => createSocket('udp4').on('message', (query, source) => {
    assert.equal(query.length, 119);
    assert.equal(query.toString('ascii', 0, 4), 'STPD');
    assert(query[4] === 2 || query[4] === 4);
    assert.equal(query[5], 1);
    assert(query.subarray(22).every(byte => byte === 0));
    queries.set(query[4], query.subarray(6, 22).toString('hex'));
    // The second target refreshes only the legacy proof of the same endpoint.
    if (index === 1 && query[4] === 4) return;
    const reply = Buffer.from(query);
    const name = Buffer.from('LAN fixture');
    reply[5] = 2;
    // Send legacy first, before any explicit capability. No valid TLS pin.
    reply[22] = name.length | (index === 2 && query[4] === 4 ? 0x80 : 0);
    name.copy(reply, 23);
    reply.fill(0xab, 87);
    udp[index].send(reply, source.port, source.address);
}));
const server = createServer(socket => {
    tcp.push(probes[2].has(4));
    socket.destroy();
});
try {
    await Promise.all([
        ...udp.map((socket, index) => once(socket.bind(firstPort + index, host), 'listening')),
        once(server.listen(48553, host), 'listening'),
    ]);
    const test = 'com.everyonesoftware.clover.service.LanCapabilityDeviceTest#productionLanDiscoveryOpensAndSendsOnEligibleWifi';
    const child = spawn('adb', ['-s', serial, 'shell', 'am', 'instrument', '-w', '-r',
        '-e', 'expectDiscoveryListener', listener,
        '-e', 'discoveryFixturePort', String(firstPort), '-e', 'class', test,
        'com.everyonesoftware.clover.service.test/androidx.test.runner.AndroidJUnitRunner'],
    { stdio: ['ignore', 'pipe', 'inherit'], timeout: 45_000 });
    let output = '';
    child.stdout.setEncoding('utf8').on('data', chunk => { output += chunk; process.stdout.write(chunk); });
    assert.deepEqual(await once(child, 'close'), [0, null]);
    assert.match(output, /OK \(1 test\)/);
    assert.equal((output.match(/^INSTRUMENTATION_STATUS_CODE: 0\r?$/gm) ?? []).length, 1);
    assert.doesNotMatch(output, /^INSTRUMENTATION_STATUS_CODE: -|FAILURES!!!/m);
    for (const queries of probes) {
        assert.deepEqual([...queries.keys()].sort(), [2, 4]);
        assert.notEqual(queries.get(2), queries.get(4));
    }
    assert.deepEqual(tcp, [true], 'Expected one TCP connection, only after the capable reply');
    console.log('Three directed exchanges observed; only the newer explicit true allowed TCP.');
} finally {
    for (const socket of udp) {
        try { socket.close(); } catch (error) { if (error.code !== 'ERR_SOCKET_DGRAM_NOT_RUNNING') throw error; }
    }
    server.close();
}

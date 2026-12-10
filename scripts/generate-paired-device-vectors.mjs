// These PKCS#12 files and their password are intentionally public test fixtures.
import { execFileSync } from 'node:child_process';
import { constants, createHash, sign, X509Certificate } from 'node:crypto';
import { fileURLToPath } from 'node:url';
const fixtures = new URL('../apps/android/service/src/test/resources/peer-exchange/', import.meta.url);
function identity(label) {
  const file = fileURLToPath(new URL(`${label}.p12`, fixtures));
  const read = (...args) => execFileSync('openssl', ['pkcs12', '-in', file, '-passin', 'pass:fixture-pass', ...args], { encoding: 'utf8' });
  const der = new X509Certificate(read('-nokeys')).raw;
  return { der, pin: createHash('sha256').update(der).digest(), key: read('-nocerts', '-noenc').match(/-----BEGIN PRIVATE KEY-----[\s\S]*?-----END PRIVATE KEY-----/)[0] };
}
const admin = identity('initiator'), other = identity('receiver');
function u16(n) { const b = Buffer.alloc(2); b.writeUInt16BE(n); return b; }
function u64(n) { const b = Buffer.alloc(8); b.writeBigUInt64BE(BigInt(n)); return b; }
function make(author, seq, peers, { name = 'Clover 🌱', addresses = [[192, 0, 2, 10]] } = {}) {
  const utf = Buffer.from(name, 'utf8');
  const body = Buffer.concat([Buffer.from('CLP1'), u64(seq), u16(author.der.length), author.der, Buffer.from([utf.length]), utf,
    Buffer.from([addresses.length]), ...addresses.map(bytes => Buffer.from(bytes)), Buffer.from([peers.length]), ...peers]);
  const sig = sign('sha256', body, {key: author.key, padding: constants.RSA_PKCS1_PSS_PADDING, saltLength: 32});
  return Buffer.concat([body, u16(sig.length), sig]);
}
const initial = make(admin, 1, [other.pin]);
const bad = Buffer.from(initial); bad[bad.length - 1] ^= 1;
const rows = {
  initial,
  sameBody: make(admin, 1, [other.pin]),
  conflict: make(admin, 1, [other.pin], {name: 'Different same-sequence name'}),
  removed: make(admin, 2, [], {addresses: []}),
  reverse: make(other, 1, [admin.pin], {name: 'Second PC', addresses: [[192, 0, 2, 11]]}),
  signedSelfEdge: make(admin, 1, [admin.pin]),
  signedDuplicate: make(admin, 1, [other.pin, other.pin]),
  signedLoopback: make(admin, 1, [other.pin], {addresses: [[127, 0, 0, 1]]}),
  signedZeroSequence: make(admin, 0, []),
  wrongSignature: bad,
  trailing: Buffer.concat([initial, Buffer.of(0)])
};
for (const [name, packet] of Object.entries(rows)) console.log(`${name}\t${packet.toString('base64')}`);

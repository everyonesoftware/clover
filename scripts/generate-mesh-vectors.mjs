// Regenerate public test vectors. The input PKCS#12 files and passwords are deliberately public fixtures.
import { execFileSync } from 'node:child_process';
import { createHash, constants, sign, X509Certificate } from 'node:crypto';
import { fileURLToPath } from 'node:url';
const dir = new URL('../apps/android/service/src/test/resources/peer-exchange/', import.meta.url);
function credentials(name) {
  const path = fileURLToPath(new URL(`${name}.p12`, dir));
  const extract = (...args) => execFileSync('openssl', ['pkcs12', '-in', path, '-passin', 'pass:fixture-pass', ...args], { encoding: 'utf8' });
  const der = new X509Certificate(extract('-nokeys')).raw;
  const pin = createHash('sha256').update(der).digest();
  return { der, pin, key: extract('-nocerts', '-noenc').match(/-----BEGIN PRIVATE KEY-----[\s\S]*?-----END PRIVATE KEY-----/)[0] };
}
const admin = credentials('initiator');
const first = credentials('receiver');
const third = {pin: createHash('sha256').update('ClM1 placeholder certificate pin: vectors only').digest()};
const net = Buffer.from('41424344454647484950515253545556', 'hex');
const u16 = n => { const b = Buffer.alloc(2); b.writeUInt16BE(n); return b; };
const u32 = n => { const b = Buffer.alloc(4); b.writeUInt32BE(n); return b; };
const entry = (member, name, ip) => {
  const text = Buffer.from(name, 'utf8');
  return Buffer.concat([member.pin, Buffer.from([text.length]), text, Buffer.from(ip)]);
};
const a = entry(admin, 'Studio Laptop', [192, 0, 2, 10]);
const b = entry(first, 'Office PC', [192, 0, 2, 11]);
const c = entry(third, 'Pixel 🌱', [192, 0, 2, 12]);
const make = (revision, entries, network = net, sorted = true) => {
  const body = Buffer.concat([Buffer.from('CLM1'), network, u32(revision), u16(admin.der.length), admin.der,
    Buffer.from([entries.length]), ...(sorted ? entries.toSorted((a,b) => a.subarray(0,32).compare(b.subarray(0,32))) : entries)]);
  const sig = sign('sha256', body, {key: admin.key, padding: constants.RSA_PKCS1_PSS_PADDING, saltLength: 32});
  return Buffer.concat([body, u16(sig.length), sig]);
};
const v2 = make(2, [a,b]);
const v3 = make(3, [a,b,c]);
const bad = Buffer.from(v3); bad[bad.length-1] ^= 1;
const scope = Buffer.from(net); scope[0] ^= 1;
const reverse = [a,b,c].toSorted((x,y) => y.subarray(0,32).compare(x.subarray(0,32)));
const vectors = Object.entries({v2, v3, differentNetwork: make(4,[a,b,c],scope), conflictingRevision: make(3,[a,b]), invalidSignature: bad,
  signedDuplicate: make(4,[a,b,c,c]), signedOutOfOrder: make(4,reverse,net,false), signedWithoutAdmin: make(4,[b,c]),
  signedLoopback: make(4,[a,b,entry(third,'Pixel',[127,0,0,1])]), truncated: v3.subarray(0,-1), trailing: Buffer.concat([v3, Buffer.of(0)])});
for (const [name, data] of vectors) console.log(`${name}\t${data.toString('base64')}`);

import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';

const root = resolve(import.meta.dirname, '../apps/android');
const read = (path) => readFileSync(resolve(root, path), 'utf8');
const paths = (xml) => [...xml.matchAll(/<path\b([^>]+)\/>/g)].map(([, attributes]) => Object.fromEntries([...attributes.matchAll(/android:(\w+)="([^"]*)"/g)].map(([, key, value]) => [key, value])));

const app = 'service';
test(`${app} standard, round and themed adaptive icons resolve to the correct family`, () => {
  const manifest = read(`${app}/src/main/AndroidManifest.xml`);
  assert.match(manifest, /android:icon="@mipmap\/ic_launcher"/);
  assert.match(manifest, /android:roundIcon="@mipmap\/ic_launcher"/);
  for (const qualifier of ['mipmap-anydpi-v26', 'mipmap-anydpi-v33']) {
    const adaptive = read(`${app}/src/main/res/${qualifier}/ic_launcher.xml`);
    assert.match(adaptive, /<adaptive-icon\b/);
    assert.match(adaptive, /<background android:drawable="@color\/clover_icon_background"\s*\/>/);
    assert.match(adaptive, /<foreground android:drawable="@drawable\/ic_clover_foreground"\s*\/>/);
    if (qualifier.endsWith('v33')) assert.match(adaptive, /<monochrome android:drawable="@drawable\/ic_clover_monochrome"\s*\/>/);
    else assert.doesNotMatch(adaptive, /monochrome/);
  }
  assert.ok(read(`${app}/src/main/res/values/icon_colors.xml`).includes(`<color name="clover_icon_background">#222623</color>`));
  for (const variant of ['foreground', 'monochrome']) {
    const xml = read(`${app}/src/main/res/drawable/ic_clover_${variant}.xml`);
    assert.match(xml, /android:viewportWidth="108" android:viewportHeight="108"/);
  }
    const launchers = [...manifest.matchAll(/<(activity|activity-alias)\s([^>]*?)(?:\/>|>([\s\S]*?)<\/\1>)/g)]
      .map(([, , attributes, body = '']) => [attributes, body])
      .filter(([, body]) => body.includes('android.intent.category.LAUNCHER'));
    assert.equal(launchers.length, 1, 'only the device pairing activity may be a launcher');
    assert.match(launchers[0][0], /android:name="\.pairing\.ui\.PairingActivity"/);
    assert.match(launchers[0][0], /android:exported="true"/);
    assert.match(launchers[0][1], /android:name="android\.intent\.action\.MAIN"/);
    const aliases = [...manifest.matchAll(/<activity-alias\s([^>]*?)\s*\/>/g)];
    assert.equal(aliases.length, 1);
    assert.match(aliases[0][1], /android:name="\.pairing\.ui\.OpenPairingRequest"/);
    assert.match(aliases[0][1], /android:targetActivity="\.pairing\.ui\.PairingActivity"/);
    assert.match(aliases[0][1], /android:exported="false"/);
});

test('the Android Clover glyph matches the Windows SVG in color, shape and rotations', () => {
  const svg = read('../windows/Clover.Service/Assets/Clover.svg');
  const pathData = [...svg.matchAll(/<path d="([^"]+)"/g)].map(([, data]) => data);
  const rotations = [...svg.matchAll(/transform="rotate\(([^)]+)\)"/g)].map(([, rotation]) => rotation);
  const [, stemColor, strokeWidth] = svg.match(/stroke="(#[0-9A-F]+)" stroke-width="([^"]+)"/);
  const [, leafColor] = svg.match(/<g[^>]+fill="(#[0-9A-F]+)"/);
  for (const [suffix, stem, leaf] of [['', stemColor, leafColor], ['_foreground', stemColor, leafColor], ['_monochrome', '#FFFFFFFF', '#FFFFFFFF']]) {
    const xml = read(`service/src/main/res/drawable/ic_clover${suffix}.xml`);
    const glyph = paths(xml).slice(suffix ? 0 : 1);
    assert.deepEqual(glyph.map((path) => path.pathData), pathData);
    assert.deepEqual([...xml.matchAll(/android:rotation="([^"]+)"/g)].map(([, rotation]) => rotation), rotations);
    assert.equal(glyph[0].strokeColor, stem);
    assert.equal(glyph[0].strokeWidth, strokeWidth);
    assert.equal(glyph[0].strokeLineCap, 'round');
    assert.ok(glyph.slice(1).every((path) => path.fillColor === leaf));
  }
});

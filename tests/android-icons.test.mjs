import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';

const root = resolve(import.meta.dirname, '../apps/android');
const read = (path) => readFileSync(resolve(root, path), 'utf8');
const background = 'M8,4h32a4,4 0,0 1,4 4v32a4,4 0,0 1,-4 4H8a4,4 0,0 1,-4 -4V8a4,4 0,0 1,4 -4';
const family = {
  browser: {
    shape: 'M12,14h10l4,4h10v17H12z',
    details: 'M17,24h14v3H17zM17,29h9v2H17z',
  },
};
const paths = (xml) => [...xml.matchAll(/<path\b([^>]+)\/>/g)].map(([, attributes]) => Object.fromEntries([...attributes.matchAll(/android:(\w+)="([^"]*)"/g)].map(([, key, value]) => [key, value])));

for (const [app, geometry] of Object.entries(family)) {
  test(`${app} canonical icon preserves approved 48-unit geometry and shared colors`, () => {
    const xml = read(`${app}/src/main/res/drawable/ic_clover.xml`);
    for (const dimension of ['width="48dp"', 'height="48dp"', 'viewportWidth="48"', 'viewportHeight="48"']) assert.ok(xml.includes(`android:${dimension}`));
    assert.deepEqual(paths(xml), [
      { fillColor: '#006B64', pathData: background },
      { fillColor: '#E8FFFC', pathData: geometry.shape },
      { fillColor: '#006B64', pathData: geometry.details },
    ]);
  });
}

for (const app of ['browser', 'service']) {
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
    assert.ok(read(`${app}/src/main/res/values/icon_colors.xml`).includes(`<color name="clover_icon_background">${app === 'service' ? '#222623' : '#006B64'}</color>`));
    for (const variant of ['foreground', 'monochrome']) {
      const xml = read(`${app}/src/main/res/drawable/ic_clover_${variant}.xml`);
      assert.match(xml, /android:viewportWidth="108" android:viewportHeight="108"/);
      if (app === 'service') continue;
      const geometry = family.browser;
      assert.match(xml, /<group android:scaleX="2" android:scaleY="2" android:translateX="6" android:translateY="6">/);
      // The same glyph fits entirely in the adaptive mask's central safe area.
      if (variant === 'foreground') assert.deepEqual(paths(xml), [
        { fillColor: '#E8FFFC', pathData: geometry.shape },
        { fillColor: '#006B64', pathData: geometry.details },
      ]);
      else assert.deepEqual(paths(xml), [{ fillColor: '#FFFFFFFF', fillType: 'evenOdd', pathData: geometry.shape + geometry.details }]);
    }
    if (app === 'service') {
      const launchers = [...manifest.matchAll(/<activity\b([^>]*)>([\s\S]*?)<\/activity>/g)]
        .filter(([, , body]) => body.includes('android.intent.category.LAUNCHER'));
      assert.equal(launchers.length, 1, 'only the device pairing activity may be a launcher');
      assert.match(launchers[0][1], /android:name="\.pairing\.ui\.PairingActivity"/);
      assert.match(launchers[0][1], /android:exported="true"/);
      assert.match(launchers[0][2], /android:name="android\.intent\.action\.MAIN"/);
      assert.doesNotMatch(manifest, /<activity-alias\b/);
    }
  });
}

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

test('Browser title and empty states use untinted canonical folder branding, not a service glyph', () => {
  const source = read('browser/src/main/java/com/everyonesoftware/clover/browser/MainActivity.kt');
  assert.match(source, /import androidx.compose.foundation.Image/);
  assert.match(source, /import androidx.compose.ui.res.painterResource/);
  assert.match(source, /else Image\(painterResource\(R.drawable.ic_clover\), null, Modifier.padding\(start = 12.dp\).size\(36.dp\)\)/);
  const empty = source.slice(source.indexOf('@Composable private fun EmptyState'), source.indexOf('@Composable private fun ItemCard'));
  assert.match(empty, /Image\(painterResource\(R.drawable.ic_clover\), null, Modifier.size\(54.dp\)\)/);
  assert.doesNotMatch(empty, /Icons.Outlined.FolderOpen|tint\s*=/);
  assert.match(source, /"Items" to Icons.Outlined.Folder/, 'functional navigation remains a folder, not product branding');
});

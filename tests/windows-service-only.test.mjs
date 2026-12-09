import assert from 'node:assert/strict';
import { existsSync, readFileSync } from 'node:fs';
import { test } from 'node:test';

const root = new URL('../', import.meta.url);
const read = path => readFileSync(new URL(path, root), 'utf8');

test('Windows ships one peer service, with no Browser, logical SDK or repository engine', () => {
  for (const path of ['Clover.Browser/Clover.Browser.csproj', 'Clover.Client/Clover.Client.csproj', 'Clover.Tests/Clover.Tests.csproj', 'Clover.Service/RepositoryEngine.cs']) {
    assert.equal(existsSync(new URL(`apps/windows/${path}`, root)), false, `${path} is retired`);
  }
  assert.doesNotMatch(read('apps/windows/Clover.Service/Clover.Service.csproj'), /SQLite|repository-schema|ProjectReference/iu);
  assert.doesNotMatch(read('scripts/build-windows-installer.ps1'), /dotnet[^\n]*Clover\.Browser|Clover\.Browser\.exe/iu);
});

test('installer shutdown uses a lifecycle-only boundary, not the retired logical IPC', () => {
  const service = read('apps/windows/Clover.Service/Program.cs');
  assert.doesNotMatch(service, /RepositoryEngine|ServiceSession|CloverClient/);
  const smoke = read('scripts/test-windows-installer.ps1');
  assert.doesNotMatch(smoke, /listItems|beginUpload|CloverClient/);
  assert.match(smoke, /--stop/);
});

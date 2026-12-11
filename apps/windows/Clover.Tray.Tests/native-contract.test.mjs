import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { inflateSync } from 'node:zlib';
const source = name => readFileSync(new URL(`../Clover.Service/${name}`, import.meta.url), 'utf8');
test('Clover tray opens Devices from its header and retains Quit confirmation', () => {
  const xaml = source('TrayPopup.xaml');
  const native = source('NativeTrayWindow.cs');
  assert.match(xaml, /<Button x:Name="OpenClover"[^>]+AutomationProperties.Name="Open Clover"/);
  assert.doesNotMatch(xaml, /x:Name="(?:Browse|Devices|Status|StartStop|Restart|Startup)"|Service running/);
  assert.match(native, /view\.OpenClover\.Click[^\n]+OpenClover\(anchor\)/);
  assert.match(native, /private void OpenClover\(Point point\)[\s\S]*?pairingWindow\.Show\(point\)/);
  assert.match(native, /view\.Quit\.Click[^\n]+ConfirmQuitAsync/);
  assert.match(native, /DefaultButton = ContentDialogButton\.Close[\s\S]*?PlacePopup\(view, dialog: true\);[\s\S]*?if \(await dialog\.ShowAsync\(\) == ContentDialogResult\.Primary\) BeginQuit\(\)/);
  assert.match(native, /LoadImage\(0, Path\.Combine\(AppContext\.BaseDirectory, "Assets", "Clover.ico"\)/);
  assert.match(source('Pairing/PairingWindow.cs'), /AppWindow\.SetIcon\(Path\.Combine\(AppContext\.BaseDirectory, "Assets", "Clover.ico"\)\)/);
});
test('Clover ships PNG-backed tray images at all supported sizes and shares its large frame with the header', () => {
  const asset = name => readFileSync(new URL(`../Clover.Service/Assets/${name}`, import.meta.url));
  const ico = asset('Clover.ico');
  const sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];
  assert.equal(ico.readUInt16LE(2), 1);
  assert.equal(ico.readUInt16LE(4), sizes.length);
  let position = 6 + sizes.length * 16;
  for (const [index, size] of sizes.entries()) {
    const entry = 6 + index * 16, length = ico.readUInt32LE(entry + 8);
    assert.equal(ico.readUInt32LE(entry + 12), position);
    assert.equal(ico[entry] || 256, size);
    assert.equal(ico[entry + 1] || 256, size);
    const png = ico.subarray(position, position += length);
    assert.deepEqual([...png.subarray(0, 8)], [137, 80, 78, 71, 13, 10, 26, 10]);
    assert.equal(png.readUInt32BE(16), size);
    assert.equal(png.readUInt32BE(20), size);
    assert.deepEqual([...png.subarray(24, 26)], [8, 6]);
    const chunks = [];
    for (let at = 8; at < png.length;) {
      const end = at + 12 + png.readUInt32BE(at);
      assert.ok(end <= png.length);
      if (png.toString('ascii', at + 4, at + 8) === 'IDAT') chunks.push(png.subarray(at + 8, end - 4));
      at = end;
    }
    assert.equal(inflateSync(Buffer.concat(chunks)).length, size * (1 + 4 * size));
    if (size === 256) assert.deepEqual(png, asset('Clover.png'));
  }
  assert.equal(position, ico.length);
});
test('service is a self-contained WinUI GUI apphost with Clover artwork and native resource index', () => {
  const project = source('Clover.Service.csproj');
  assert.match(project, /<OutputType>WinExe<\/OutputType>/);
  assert.match(project, /<TargetFramework>net10\.0-windows10\.0\.19041\.0<\/TargetFramework>/);
  assert.match(project, /<WindowsAppSDKSelfContained>true<\/WindowsAppSDKSelfContained>/);
  assert.match(project, /<Copy SourceFiles="\$\(ProjectPriFullPath\)" DestinationFiles="\$\(PublishDir\)resources\.pri"/);
  assert.match(project, /<EmbeddedResource Include="TrayPopup.xaml" LogicalName="Clover.Service.TrayPopup.xaml"/);
  assert.match(project, /<ApplicationIcon>Assets\/Clover\.ico<\/ApplicationIcon>/);
  assert.match(project, /<Content Include="Assets\/Clover\.ico" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest"/);
  assert.match(project, /<Content Include="Assets\/Clover\.png" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest"/);
  assert.doesNotMatch(project, /Clover.Browser\/Assets/);
});
test('notification area opens a WinUI XAML popup instead of painting Win32 controls', () => {
  const native = source('NativeTrayWindow.cs');
  assert.doesNotMatch(native, /CreateWindowEx\([^\n]*"Button"|DrawFocusRect|TTM_ADDTOOL|NM_CUSTOMDRAW/);
  const xaml = source('TrayPopup.xaml');
  for (const name of ['Open Clover', 'Quit Clover']) assert.ok(xaml.includes(name), name);
  for (const api of ['Shell_NotifyIcon', 'TaskbarCreated', 'GetMonitorInfo']) assert.ok(native.includes(api), api);
  for (const callback of ['WM_LBUTTONUP', 'NIN_SELECT', 'NIN_KEYSELECT', 'WM_CONTEXTMENU']) assert.ok(source('TrayPolicy.cs').includes(callback), callback);
  assert.match(native, /WindowActivationState\.Deactivated/);
  assert.match(native, /VirtualKey\.Escape/);
  assert.doesNotMatch(native, /BrowserPath|--from-tray/);
  assert.doesNotMatch(native, /WebView|Windows\.Forms/);
});
test('service readiness and quit only use the installation lifecycle signal', () => {
  const program = source('Program.cs');
  assert.match(program, /\[STAThread\]/);
  assert.match(program, /ServiceLifetime\.StopEventName\(executable\)/);
  assert.match(program, /args is \["--stop"\].*ServiceLifetime\.StopBundled\(executable\)/);
  assert.match(program, /RegisterWaitForSingleObject\(stopEvent, \(_, _\) => tray\.RequestQuit\(\)/);
  assert.match(program, /new TrayController\(\(ready, ct\) => RunAvailabilityAsync\(pairing\.PairedLan, overview, ready, ct\)\)/);
  assert.match(program, /overview\.RunAsync\(life\.Token\)[\s\S]+pairedLan\.RunServiceAsync\(ready, life\.Token\)[\s\S]+life\.CancelAsync\(\)[\s\S]+await Task\.WhenAll\(lan, recovery\)/);
  assert.doesNotMatch(program, /LanMesh/);
  const pairedLan = source('Pairing/PairedLanService.cs');
  assert.match(pairedLan, /var listener = ReconcileAsync\(ready, life\.Token\);\s*var sync = SyncAsync\(life\.Token\);/);
  assert.match(pairedLan, /finally \{ await Task\.WhenAll\(listeners\.Values\.Select\(DrainAsync\)\)\.ConfigureAwait\(false\); \}/);
  assert.match(pairedLan, /listener\.Life\.Cancel\(\);\s*listener\.Socket\.Stop\(\);\s*await listener\.Run/);
});
test('terminal worker failure enters the same shutdown drain as Quit', () => {
  const native = source('NativeTrayWindow.cs').replaceAll('\r\n', '\n');
  const refresh = native.slice(native.indexOf('private void Refresh()'), native.indexOf('private void SyncIcon()'));
  assert.match(refresh, /if \(!quitting && controller\.Status == TrayStatus\.Error\)\s*\{\s*BeginQuit\(\);\s*return;/,
    'an invisible errored host must exit, not just hide its icon and keep the singleton');
  assert.match(native, /finally \{ _ = DrainAndExitAsync\(\); \}[\s\S]*?await controller\.QuitAsync\(\)\.ConfigureAwait\(false\);[\s\S]*?finally \{ Post\(Exit\); \}/);
  assert.match(native, /Post\(\(\) => \{ if \(!quitting\) _ = StartServiceAsync\(\); \}\);/,
    'a stop queued before the receiver exists must still run before startup');
});

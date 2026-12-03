import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
const source = name => readFileSync(new URL(`../Storage.Service/${name}`, import.meta.url), 'utf8');
test('service is a self-contained WinUI GUI apphost with its own engine icon and native resource index', () => {
  const project = source('Storage.Service.csproj');
  assert.match(project, /<OutputType>WinExe<\/OutputType>/);
  assert.match(project, /<TargetFramework>net10\.0-windows10\.0\.19041\.0<\/TargetFramework>/);
  assert.match(project, /<WindowsAppSDKSelfContained>true<\/WindowsAppSDKSelfContained>/);
  assert.match(project, /<Copy SourceFiles="\$\(ProjectPriFullPath\)" DestinationFiles="\$\(PublishDir\)resources\.pri"/);
  assert.match(project, /<EmbeddedResource Include="TrayPopup.xaml" LogicalName="Storage.Service.TrayPopup.xaml"/);
  assert.match(project, /<ApplicationIcon>Assets\/Storage.ico<\/ApplicationIcon>/);
  assert.match(project, /<Content Include="Assets\/Storage.ico" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest"/);
  assert.doesNotMatch(project, /Storage.Browser\/Assets/);
});
test('notification area opens a WinUI XAML popup instead of painting Win32 controls', () => {
  const native = source('NativeTrayWindow.cs');
  assert.doesNotMatch(native, /CreateWindowEx\([^\n]*"Button"|DrawFocusRect|TTM_ADDTOOL|NM_CUSTOMDRAW/);
  const xaml = source('TrayPopup.xaml');
  for (const name of ['Browse', 'Open Storage Browser', 'Start service', 'Restart service', 'Devices', 'Quit Storage Service']) assert.ok(xaml.includes(name), name);
  assert.match(xaml, /<ToggleSwitch[^>]+Launch on Startup/);
  for (const api of ['Shell_NotifyIcon', 'TaskbarCreated', 'GetMonitorInfo', 'NIN_SELECT', 'NIN_KEYSELECT', 'WM_CONTEXTMENU']) assert.ok(native.includes(api), api);
  assert.match(native, /WindowActivationState\.Deactivated/);
  assert.match(native, /VirtualKey\.Escape/);
  assert.match(native, /ArgumentList\.Add\("--from-tray"\)/);
  assert.match(native, /UseShellExecute = false/);
  assert.doesNotMatch(native, /WebView|Windows\.Forms|WM_LBUTTONUP/);
});
test('production readiness follows successful pipe creation and quit keeps installation event', () => {
  const program = source('Program.cs');
  const host = source('WindowsHost.cs');
  assert.match(program, /\[STAThread\]/);
  assert.match(program, /ServiceLifetime\.StopEventName\(Environment\.ProcessPath!\)/);
  assert.match(program, /ServiceLifetime\.StopBundled\(Environment\.ProcessPath!\)/);
  assert.match(program, /using var core = new NativeCore/);
  assert.match(host, /CreateLocalPipe\(\);\s*ready\?\.Invoke\(\)/);
});

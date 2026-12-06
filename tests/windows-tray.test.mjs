import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, existsSync } from 'node:fs';
import { spawnSync } from 'node:child_process';
import { resolve } from 'node:path';
import '../apps/windows/Clover.Tray.Tests/native-contract.test.mjs';
const root = resolve(import.meta.dirname, '..');
const read = name => readFileSync(resolve(root, name), 'utf8').replaceAll('\r\n', '\n');
const pwsh = process.env.PWSH ?? (existsSync('/opt/data/tools/powershell-7.5.4/pwsh') ? '/opt/data/tools/powershell-7.5.4/pwsh' : 'pwsh');
function powershell(code) {
  const result = spawnSync(pwsh, ['-NoProfile', '-NonInteractive', '-Command', code], {
    cwd: root, encoding: 'utf8', timeout: 30000,
    env: { ...process.env, DOTNET_SYSTEM_GLOBALIZATION_INVARIANT: '1' },
  });
  if (result.error) throw result.error;
  assert.equal(result.status, 0, result.stdout + result.stderr);
  return result.stdout;
}
function pe(subsystem) {
  // Test-only PE header; never an installable application.
  const bytes = Buffer.alloc(512);
  bytes.writeUInt16LE(0x5a4d, 0);
  bytes.writeUInt32LE(128, 60);
  bytes.writeUInt32LE(0x4550, 128);
  bytes.writeUInt16LE(0x8664, 132);
  bytes.writeUInt16LE(240, 148);
  bytes.writeUInt16LE(0x20b, 152);
  bytes.writeUInt16LE(subsystem, 220);
  return bytes.toString('base64');
}
test('standalone executable gate rejects console service apphosts, malformed optional headers and non-GUI subsystems', () => {
  const output = powershell(`
    $ErrorActionPreference='Stop'
    $tokens=$null; $errors=$null
    $ast=[Management.Automation.Language.Parser]::ParseFile('./scripts/build-windows-installer.ps1',[ref]$tokens,[ref]$errors)
    $fn=$ast.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Assert-X64Pe'},$true)
    Invoke-Expression $fn.Extent.Text
    $scratch=Join-Path ([IO.Path]::GetTempPath()) ('clover-gui-pe-'+[guid]::NewGuid().ToString('N'))
    $null=New-Item -ItemType Directory $scratch
    try {
      $gui=Join-Path $scratch 'gui.exe'; $console=Join-Path $scratch 'console.exe'
      [IO.File]::WriteAllBytes($gui,[Convert]::FromBase64String('${pe(2)}'))
      [IO.File]::WriteAllBytes($console,[Convert]::FromBase64String('${pe(3)}'))
      Assert-X64Pe $gui -RequireGui
      $rejected=$false; try { Assert-X64Pe $console -RequireGui } catch { $rejected=$true }
      if(-not $rejected){throw 'Console service apphost was accepted'}
      $bad=[Convert]::FromBase64String('${pe(2)}'); $bad[148]=0; $bad[149]=0
      $malformed=Join-Path $scratch 'malformed.exe'; [IO.File]::WriteAllBytes($malformed,$bad)
      $rejected=$false; try { Assert-X64Pe $malformed -RequireGui } catch { $rejected=$true }
      if(-not $rejected){throw 'Missing optional header was accepted'}
      # The core DLL still needs only the existing x64 PE gate.
      Assert-X64Pe $console
      Write-Output 'GUI_SUBSYSTEM_GATE_PASSED'
    } finally { Remove-Item -LiteralPath $scratch -Recurse -Force }
  `);
  assert.match(output, /GUI_SUBSYSTEM_GATE_PASSED/);
});

test('Windows publish, install and development entrypoints require the tray icon and do not advertise console control', () => {
  const packager = read('scripts/build-windows-installer.ps1');
  assert.match(packager, /Assert-X64Pe \(Join-Path \$Directory 'Clover\.Service\.exe'\) -RequireGui/);
  for (const payload of ['Assets/Clover.ico', 'Assets/Clover.png', 'resources.pri', 'Microsoft.UI.Xaml.dll', 'Microsoft.WindowsAppRuntime.dll']) {
    assert.ok(packager.includes(`'${payload}'`));
    assert.ok(read('apps/windows/build.ps1').includes(`"${payload}"`));
    assert.ok(read('scripts/test-windows-installer.ps1').includes(`'current/${payload}'`));
  }
  const development = read('apps/windows/start-development.ps1');
  assert.doesNotMatch(development, /console service|Close its console|Ctrl\+C/);
  assert.match(development, /tray/);
});

test('Windows builds publish only Clover and the installer launches the service directly', () => {
  const build = read('apps/windows/build.ps1');
  const installer = read('scripts/build-windows-installer.ps1');
  assert.doesNotMatch(build, /Clover\.Browser|artifacts\/Browser/);
  assert.doesNotMatch(installer, /'publish'[^\n]*Clover\.Browser/);
  assert.match(installer, /'--mainExe','Clover\.Service\.exe'/);
  assert.match(installer, /Assert-NoBrowserPayload \$publish/);
});

test('normal CI runs the tray regression guards', () => {
  assert.match(read('.github/workflows/ci.yml'), /node --test[^\n]+tests\/windows-tray\.test\.mjs/);
});

test('the regular Windows harness executes portable lifecycle and Browser activation behaviors', () => {
  const project = read('apps/windows/Clover.Tests/Clover.Tests.csproj');
  const entrypoint = read('apps/windows/Clover.Tests/Program.cs');
  assert.ok(project.includes('../Clover.Tray.Tests/Clover.Tray.Tests.csproj'), 'tray behavior suite must run in normal validation');
  assert.ok(project.includes('../Clover.Browser.Activation.Tests/Clover.Browser.Activation.Tests.csproj'), 'activation behavior suite must run in normal validation');
  assert.ok(entrypoint.includes('await Clover.Tray.Tests.TrayTestSuite.Run();'), 'tray suite must be executed, not merely referenced');
  assert.ok(entrypoint.includes('await Clover.Browser.Activation.Tests.ActivationTestSuite.Run();'), 'activation suite must be executed, not merely referenced');
});

test('the header is solely the Clover launcher', () => {
  const xaml = read('apps/windows/Clover.Service/TrayPopup.xaml');
  assert.match(xaml, /Text="Clover"/);
  assert.match(xaml, /<Button x:Name="OpenClover"[^>]+AutomationProperties.Name="Open Clover"[^>]+ToolTipService.ToolTip="Open Clover"/);
  assert.match(xaml, /<TextBlock x:Name="Status" Text="Status: Stopped"/);
  assert.doesNotMatch(xaml, /Text="Status"|x:Name="Error"/);
});

test('Clover Devices and the native tray use the same green palette', () => {
  const output = powershell(`
    $ErrorActionPreference='Stop'
    $dir='./apps/windows/Clover.Service'
    [xml]$theme=Get-Content "$dir/ServiceTheme.xaml" -Raw
    [xml]$tray=Get-Content "$dir/TrayPopup.xaml" -Raw
    [xml]$devices=Get-Content "$dir/Pairing/Devices.xaml" -Raw
    $ns=[System.Xml.XmlNamespaceManager]::new($theme.NameTable)
    $ns.AddNamespace('x','http://schemas.microsoft.com/winfx/2006/xaml')
    $ns.AddNamespace('ui',$theme.DocumentElement.NamespaceURI)
    function Require($doc, $path) {
      if (-not $doc.SelectSingleNode($path,$ns)) { throw "Missing shared Clover palette binding: $path" }
    }
    $normal='//ui:ResourceDictionary[@x:Key="Default"]'
    foreach ($brush in @{
      TrayBackground='#222623'; TrayDivider='#47604C'; AccentButtonBackground='#304237'; ToggleSwitchFillOn='#A8DFC5'
    }.GetEnumerator()) {
      Require $theme "$normal/ui:SolidColorBrush[@x:Key='$($brush.Key)' and @Color='$($brush.Value)']"
    }
    Require $devices '/ui:Grid[@Background="{ThemeResource TrayBackground}"]'
    Require $devices '//ui:Border[@Background="{ThemeResource TrayDivider}"]'
    Require $tray '/ui:Grid/ui:Border[@Background="{ThemeResource TrayBackground}" and @BorderBrush="{ThemeResource TrayDivider}"]'
    Require $tray '//ui:Button[@x:Name="OpenClover" and @Style="{StaticResource ServicePrimaryButton}" and not(@Background)]'
    foreach ($key in 'ListViewItemBackgroundSelected','ListViewItemBackgroundSelectedPointerOver','ListViewItemBackgroundSelectedPressed') {
      $accent=$key.Replace('ListViewItemBackgroundSelected','AccentButtonBackground')
      Require $theme "$normal/ui:StaticResource[@x:Key='$key' and @ResourceKey='$accent']"
    }
    foreach ($suffix in '', 'PointerOver', 'Pressed') {
      $switchBrush="ToggleSwitchFillOn$suffix"
      $indicator='ListViewItemSelectionIndicator' + $suffix + 'Brush'
      Require $theme "$normal/ui:StaticResource[@x:Key='$indicator' and @ResourceKey='$switchBrush']"
    }
    foreach ($key in 'MenuFlyoutPresenterBackground','ContentDialogBackground') {
      Require $theme "$normal/ui:StaticResource[@x:Key='$key' and @ResourceKey='TrayBackground']"
    }
    Write-Output 'CLOVER_PALETTE_SHARED'
  `);
  assert.match(output, /CLOVER_PALETTE_SHARED/);
});

test('the tray retains command icons and group separators with native controls', () => {
  const output = powershell(`
    $ErrorActionPreference='Stop'
    $dir='./apps/windows/Clover.Service'
    [xml]$markup=Get-Content "$dir/TrayPopup.xaml" -Raw
    $ns=[System.Xml.XmlNamespaceManager]::new($markup.NameTable)
    $ns.AddNamespace('ui',$markup.DocumentElement.NamespaceURI)
    $ns.AddNamespace('x','http://schemas.microsoft.com/winfx/2006/xaml')
    function Require($path) {
      if (-not $markup.SelectSingleNode($path,$ns)) { throw "Missing tray presentation: $path" }
    }
    Require '/ui:Grid[@RequestedTheme="Dark"]'
    $tray = $markup
    [xml]$markup=Get-Content "$dir/ServiceTheme.xaml" -Raw
    foreach ($brush in @{
      TrayRunning='#9AD9A0'; TrayError='#EFB779'; TrayTransition='#B5CFE2'; TrayStopped='#A4B7C5'
    }.GetEnumerator()) {
      Require "//ui:ResourceDictionary[@x:Key='Default']/ui:SolidColorBrush[@x:Key='$($brush.Key)' and @Color='$($brush.Value)']"
    }
    Require '//ui:ResourceDictionary[@x:Key="HighContrast"]/ui:SolidColorBrush[@x:Key="TrayBackground" and @Color="{ThemeResource SystemColorWindowColor}"]'
    Require '//ui:ResourceDictionary[@x:Key="HighContrast"]/ui:SolidColorBrush[@x:Key="TrayText" and @Color="{ThemeResource SystemColorWindowTextColor}"]'
    Require '//ui:ResourceDictionary[@x:Key="HighContrast"]/ui:StaticResource[@x:Key="ListViewItemBackgroundSelected" and @ResourceKey="SubtleButtonBackgroundPointerOver"]'
    Require '//ui:Style[@x:Key="ServicePrimaryButton" and @BasedOn="{StaticResource AccentButtonStyle}"]'
    $markup = $tray
    Require '//ui:*[@x:Name="OpenClover" and @Style="{StaticResource ServicePrimaryButton}"][not(.//*[@x:Name="Status"])]'
    Require '//ui:*[@Source="ms-appx:///Assets/Clover.png"]'
    Require '//ui:Ellipse[@Fill="{Binding Foreground, ElementName=Status}"]'
    foreach ($button in 'OpenClover','StartStop','Restart','Quit') {
      Require "//ui:Button[@x:Name='$button']//ui:FontIcon[@Glyph and @AutomationProperties.AccessibilityView='Raw']"
    }
    Require '//ui:ToggleSwitch[@x:Name="Startup" and @AutomationProperties.Name="Launch on Startup"]/parent::ui:Grid/ui:FontIcon'
    Require '//ui:TextBlock[@x:Name="Status"]/parent::ui:Grid[ui:Button[@x:Name="StartStop" and @Grid.Column="2"]/ui:FontIcon and ui:Button[@x:Name="Restart" and @Grid.Column="3"]/ui:FontIcon]'
    Require '//ui:*[@Background="{ThemeResource TrayDivider}"]/following-sibling::*[1][@x:Name="Quit"]'
    Write-Output 'TRAY_APPEARANCE_PARSED'
  `);
  assert.match(output, /TRAY_APPEARANCE_PARSED/);
  const app = read('apps/windows/Clover.Service/ServiceApplication.cs');
  assert.match(app, /Resources\.MergedDictionaries\.Add\(new XamlControlsResources\(\)\);[\s\S]*?Clover\.Service\.ServiceTheme\.xaml[\s\S]*?var serviceTheme = \(ResourceDictionary\)XamlReader\.Load\(reader\.ReadToEnd\(\)\);\s*Resources\.MergedDictionaries\.Add\(serviceTheme\);[\s\S]*?tray\.Initialize\(\)/);
  const native = read('apps/windows/Clover.Service/NativeTrayWindow.cs');
  assert.match(native, /view\.StartStopGlyph\.Glyph = running \? "\\uE71A" : "\\uE768"/);
  assert.match(native, /startStopLabel = running \? "Stop service" : "Start service"/);
  assert.match(native, /AutomationProperties\.SetName\(view\.StartStop, startStopLabel\)/);
  assert.match(native, /ToolTipService\.SetToolTip\(view\.StartStop, startStopLabel\)/);
  assert.doesNotMatch(native, /view\.StartStop\.Content\s*=/);
});

test('OS session shutdown drains within its handler rather than posting an asynchronous quit', () => {
  const native = read('apps/windows/Clover.Service/NativeTrayWindow.cs');
  assert.ok(/case 0x0016: if \(wParam != 0\) EndSession\(\); return 0;/.test(native), 'WM_ENDSESSION must not return before attempting the bounded drain');
  assert.ok(native.includes('controller.EndSession(TimeSpan.FromSeconds(4))'), 'session handler must bound its service drain');
});

test('production tray XAML parses and its names match typed bindings', () => {
  const output = powershell(`
    $ErrorActionPreference='Stop'
    $dir='./apps/windows/Clover.Service'
    [xml]$markup=Get-Content "$dir/TrayPopup.xaml" -Raw
    $elements=@{}
    $ns=[System.Xml.XmlNamespaceManager]::new($markup.NameTable)
    $xamlNamespace='http://schemas.microsoft.com/winfx/2006/xaml'
    $ns.AddNamespace('x',$xamlNamespace)
    foreach($element in $markup.SelectNodes('//*[@x:Name]', $ns)) {
      $name=$element.GetAttribute('Name',$xamlNamespace)
      if ($elements.ContainsKey($name)) { throw "Duplicate control: $name" }
      $elements.Add($name,$element.LocalName)
    }
    $code=Get-Content "$dir/NativeTrayWindow.cs" -Raw
    $lookups=[regex]::Matches($code,'Control<([A-Za-z]+)>\u005c("([^"]+)"\u005c)')
    if ($lookups.Count -eq 0 -or $lookups.Count -ne $elements.Count) { throw 'Missing typed control lookups' }
    foreach($lookup in $lookups) {
      if ($elements[$lookup.Groups[2].Value] -cne $lookup.Groups[1].Value) { throw "Wrong typed control: $lookup" }
    }
    Write-Output 'TRAY_XAML_PARSED'
  `);
  assert.match(output, /TRAY_XAML_PARSED/);
});

test('Startup persists the selected state and uninstall alone clears its registration', () => {
  const tray = read('apps/windows/Clover.Service/NativeTrayWindow.cs');
  const browser = read('apps/windows/Clover.Browser/Program.cs');
  assert.match(tray, /view\.Startup\.Toggled \+= \(_, _\) => SetStartup\(view\.Startup\.IsOn\)/);
  assert.match(tray, /if \(readingStartup \|\| quitting \|\| !startupAvailable\) return/);
  assert.match(tray, /readingStartup = true;[\s\S]*view\.Startup\.IsOn = registeredForStartup;[\s\S]*finally \{ readingStartup = false; \}/);
  assert.match(tray, /WindowsStartup\.SetEnabled\(executable, enabled\)/);
  assert.match(tray, /ReadStartup\(writeError\);\s*Refresh\(\);/);
  assert.match(browser, /OnBeforeUninstallFastCallback[\s\S]+WindowsStartup\.Remove\(service\)[\s\S]+OnBeforeUpdateFastCallback/);
  assert.match(browser, /OnBeforeUpdateFastCallback\(_ => Clover\.Client\.ServiceLifetime\.StopBundled\(service\)\)/);
});

test('startup errors are refreshed on reopen and do not hide lifecycle errors', () => {
  const tray = read('apps/windows/Clover.Service/NativeTrayWindow.cs');
  assert.match(tray, /failure = uiError \?\? controller\.Error \?\? startupError;/);
  assert.match(tray, /private void ReadStartup\(string\? writeError = null\)\s*\{\s*startupError = writeError;/);
  assert.match(tray, /private void Show\(int x, int y\)[\s\S]+ReadStartup\(\); Refresh\(\);/);
  assert.match(tray, /catch \(Exception e\) when \(IsStartupError\(e\)\) \{ startupError \?\?= "Cannot read startup setting\."; \}/);
});

test('Devices routes through the native tray and closes when the service stops', () => {
  const tray = read('apps/windows/Clover.Service/NativeTrayWindow.cs');
  assert.match(tray, /view\.OpenClover\.IsEnabled = enabled && running/);
  assert.match(tray, /if \(quitting \|\| operationPending \|\| controller\.Status != TrayStatus\.Running\) return;\s*try \{ pairingWindow\.Show\(anchor\); Hide\(\); \}/);
  assert.match(tray, /if \(status != TrayStatus\.Running\) pairingWindow\.Close\(\)/);
  assert.match(tray, /operationPending = true;[^\n]*pairingWindow\.Close\(\)/);
  assert.match(tray, /quitting = true; pairingWindow\.Close\(\)/);
});

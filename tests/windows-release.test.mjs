import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, existsSync } from 'node:fs';
import { spawnSync } from 'node:child_process';
import { join, resolve } from 'node:path';

const root = resolve(import.meta.dirname, '..');
const read = p => readFileSync(join(root, p), 'utf8').replaceAll('\r\n','\n');
const pwsh = process.env.PWSH ?? (existsSync('/opt/data/tools/powershell-7.5.4/pwsh') ? '/opt/data/tools/powershell-7.5.4/pwsh' : 'pwsh');
const ps = code => {
 const result=spawnSync(pwsh, ['-NoProfile','-NonInteractive','-Command',code], {cwd:root,encoding:'utf8',env:{...process.env,DOTNET_SYSTEM_GLOBALIZATION_INVARIANT:'1'},timeout:30000});
 if(result.error) throw new Error(`PowerShell 7.2+ is required for real parser/archive checks; set PWSH to its executable: ${result.error.message}`);
 return result;
};
test('native Windows packaging exists and preserves exact Clover Velopack contract', () => {
 assert.ok(existsSync(join(root,'scripts/build-windows-installer.ps1')), 'native Windows packager missing');
 const source = read('scripts/build-windows-installer.ps1');
 for (const token of ['SourceCommit','AllowUnsigned','CloverWindows','Clover.Service.exe','--framework','vcredist143-x64','--skip-updates','Assert-PackagedPayload','ZipArchive','resources.pri','Microsoft.UI.Xaml.dll']) assert.ok(source.includes(token), token);
 assert.doesNotMatch(source, /NativeDll|artifacts\/native|Cargo\.toml|--',\$native/);
 const development = read('apps/windows/build.ps1');
 assert.doesNotMatch(development, /NativeDll|artifacts\/native/);
 assert.doesNotMatch(read('apps/windows/validate-linux.sh'), /clover_core|\$native/);
 assert.equal(JSON.parse(read('apps/windows/.config/dotnet-tools.json')).tools['vpk'].version,'1.2.161');
 const app = read('apps/windows/Clover.Service/Program.cs');
 assert.ok(app.indexOf('SetAutoApplyOnStartup(false)') < app.indexOf('return RunWindows'));
 assert.match(app,/OnBeforeUninstall/);
});
test('PowerShell scripts parse, and non-Windows execution fails closed', () => {
 for (const script of ['build-windows-installer.ps1','test-windows-installer.ps1']) {
  const result = ps(`$tokens=$null; $errors=$null; [System.Management.Automation.Language.Parser]::ParseFile('${join(root,'scripts',script).replaceAll("'","''")}',[ref]$tokens,[ref]$errors) | Out-Null; if($errors.Count){$errors | Out-String | Write-Error; exit 1}`);
  assert.equal(result.status,0,result.stdout+result.stderr);
 }
 if(process.platform==='win32') return; // Never execute the mutating native gate inside portable tooling tests.
 const result = ps(`& ./scripts/build-windows-installer.ps1 -Version 0.1.1 -SourceCommit '${'a'.repeat(40)}' -AllowUnsigned`);
 assert.notEqual(result.status,0);
 assert.match(result.stderr,/requires native Windows/);
 const smoke = ps('& ./scripts/test-windows-installer.ps1 -InstallerPath missing.exe -EvidenceDirectory missing');
 assert.notEqual(smoke.status,0); assert.match(smoke.stderr,/requires native Windows/);
});
test('installer rename preserves bytes and rewrites only the pinned Velopack installer asset', () => {
 const result = ps(`
 $ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
 $tokens=$null; $errors=$null
 $ast=[Management.Automation.Language.Parser]::ParseFile('./scripts/build-windows-installer.ps1',[ref]$tokens,[ref]$errors)
 $function=$ast.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Rename-VersionedInstaller'},$true)
 if(-not $function){throw 'Missing versioned installer rename helper'}
 Invoke-Expression $function.Extent.Text
 $scratch=Join-Path ([IO.Path]::GetTempPath()) ('clover-rename-test-'+[guid]::NewGuid().ToString('N'))
 $null=New-Item -ItemType Directory -Path $scratch
 try {
  foreach($mode in @('valid','duplicate','missing','wrong-package','existing-destination','mixed-sidecar')) {
   $dir=Join-Path $scratch $mode; $null=New-Item -ItemType Directory -Path $dir
   $old='CloverWindows-win-x64-Setup.exe'; $new='CloverWindows-0.1.42-win-x64-Setup.exe'
   [IO.File]::WriteAllText((Join-Path $dir $old),'disposable installer fixture')
   [IO.File]::WriteAllText((Join-Path $dir 'CloverWindows-0.1.42-win-x64-full.nupkg'),'disposable package fixture')
   $assets=@(@{RelativeFileName=$old;Type='Installer'},@{RelativeFileName='CloverWindows-0.1.42-win-x64-full.nupkg';Type='Full'})
   if($mode -eq 'duplicate'){$assets+=@{RelativeFileName=$old;Type='Installer'}}
   if($mode -eq 'missing'){Remove-Item -LiteralPath (Join-Path $dir $old)}
   if($mode -eq 'wrong-package'){$assets[1].RelativeFileName='CloverWindows-0.1.41-win-x64-full.nupkg'}
   if($mode -eq 'existing-destination'){[IO.File]::WriteAllText((Join-Path $dir $new),'must not overwrite')}
   if($mode -eq 'mixed-sidecar'){[IO.File]::WriteAllText((Join-Path $dir ($old+'.sha256')),'stale sidecar')}
   $metadata=Join-Path $dir 'assets.win-x64.json'; $before=ConvertTo-Json -InputObject $assets -Compress
   [IO.File]::WriteAllText($metadata,$before)
   $caught=''; try {Rename-VersionedInstaller $dir '0.1.42'} catch {$caught=$_.ToString()}
   if($mode -ne 'valid') {
    if(-not $caught){throw ('Accepted '+$mode)}
    if([IO.File]::ReadAllText($metadata) -cne $before){throw 'Invalid metadata mutated'}
    if($mode -ne 'missing' -and -not (Test-Path -LiteralPath (Join-Path $dir $old))){throw 'Rejected rename mutated source'}
    continue
   }
   if($caught){throw $caught}
   if(Test-Path -LiteralPath (Join-Path $dir $old)){throw 'Unversioned installer remains'}
   if([IO.File]::ReadAllText((Join-Path $dir $new)) -cne 'disposable installer fixture'){throw 'Installer bytes changed'}
   $updated=Get-Content -LiteralPath $metadata -Raw | ConvertFrom-Json -AsHashtable -NoEnumerate
   if($updated.Count -ne 2 -or $updated[0].RelativeFileName -cne $new -or $updated[0].Type -cne 'Installer' -or $updated[1].RelativeFileName -cne $assets[1].RelativeFileName -or $updated[1].Type -cne 'Full'){throw 'Incorrect renamed assets'}
  }
  Write-Output 'VERSIONED_INSTALLER_RENAME_PASSED'
 } finally {Remove-Item -LiteralPath $scratch -Recurse -Force}
 `);
 assert.equal(result.status, 0, result.stdout + result.stderr);
 assert.match(result.stdout, /VERSIONED_INSTALLER_RENAME_PASSED/);
 const source = read('scripts/build-windows-installer.ps1');
 assert.ok(source.indexOf('Rename-VersionedInstaller $output $Version') < source.indexOf('$hash = (Get-FileHash -LiteralPath $installer'));
 assert.match(source, /\$installerName = "CloverWindows-\$Version-win-x64-Setup\.exe"/);
});

test('recursive archive gate accepts standalone Clover service, preserves nested bytes and permits only pinned Velopack additions', () => {
 const result = ps(`
 $ErrorActionPreference='Stop'
 $tokens=$null; $errors=$null
 $ast=[Management.Automation.Language.Parser]::ParseFile('./scripts/build-windows-installer.ps1',[ref]$tokens,[ref]$errors)
 foreach($name in @('Get-PayloadInventory','Assert-PackagedPayload')) {
  $function=$ast.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name},$true)
  Invoke-Expression $function.Extent.Text
 }
 $scratch=Join-Path ([IO.Path]::GetTempPath()) ('clover-archive-test-'+[guid]::NewGuid().ToString('N'))
 $publish=Join-Path $scratch 'publish'; $null=New-Item -ItemType Directory -Path (Join-Path $publish 'Licenses') -Force
 try {
  [IO.File]::WriteAllText((Join-Path $publish 'Clover.Service.dll'),'service fixture')
  [IO.File]::WriteAllText((Join-Path $publish 'resources.pri'),'PRI fixture')
  [IO.File]::WriteAllText((Join-Path $publish 'Licenses/ZXing.Net.txt'),'license fixture')
  function Make-Package([string]$Mode) {
   $path=Join-Path $scratch ($Mode+'.zip'); $stream=[IO.File]::Create($path)
   $zip=[IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Create)
   try {
    $entries=[Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $entries['lib/app/Clover.Service.dll']='service fixture';$entries['lib/app/resources.pri']='PRI fixture';$entries['lib/app/Licenses/ZXing.Net.txt']='license fixture'
    $entries['lib/app/sq.version']='metadata';$entries['lib/app/Squirrel.exe']='updater';$entries['lib/app/Clover_ExecutionStub.exe']='stub'
    if($Mode -eq 'corrupt'){$entries['lib/app/Licenses/ZXing.Net.txt']='changed'}
    if($Mode -eq 'missing'){$null=$entries.Remove('lib/app/resources.pri')}
    if($Mode -eq 'retired-core'){$entries['lib/app/clover_core.dll']='obsolete native fixture'}
    if($Mode -eq 'unexpected'){$entries['lib/app/Other.exe']='unknown'}
    if($Mode -eq 'traversal'){$entries['lib/app/../escape']='escape'}
    if($Mode -eq 'case-duplicate'){$entries['lib/app/clover.service.DLL']='service fixture'}
    foreach($name in $entries.Keys){$entry=$zip.CreateEntry($name);$writer=[IO.StreamWriter]::new($entry.Open());$writer.Write($entries[$name]);$writer.Dispose()}
   } finally {$zip.Dispose();$stream.Dispose()}
   return $path
  }
  Assert-PackagedPayload $publish (Make-Package 'valid')
  foreach($mode in @('corrupt','missing','retired-core','unexpected','traversal','case-duplicate')) {
   $rejected=$false; try {Assert-PackagedPayload $publish (Make-Package $mode)} catch {$rejected=$true}
   if(-not $rejected){throw ('Accepted '+$mode)}
  }
  Write-Output 'RECURSIVE_ARCHIVE_CHECKS_PASSED'
 } finally {Remove-Item -LiteralPath $scratch -Recurse -Force}
 `);
 assert.equal(result.status,0,result.stdout+result.stderr);
 assert.match(result.stdout,/RECURSIVE_ARCHIVE_CHECKS_PASSED/);
});

test('service shutdown excludes its own CLI process and other desktop sessions', () => {
 const source=read('apps/windows/Clover.Service/ServiceLifetime.cs');
 assert.match(source,/process\.Id == Environment\.ProcessId/);
 assert.match(source,/process\.SessionId !=/);
});
test('native gate requires the installed Clover tray, Devices activation and independent uninstall', () => {
 const source = read('scripts/test-windows-installer.ps1');
 for (const token of ['--installto','CopyFromScreen','UIAutomationClient','Clover.Service.TrayHost','ReadTrayIcon','Open Clover','Quit Clover','A retired tray row is still visible','devicesVerified','--stop','uninstallVerified','Get-RemainingInstallation','cleanupErrors']) assert.ok(source.includes(token),token);
 assert.doesNotMatch(source, /Status: Running/);
 assert.match(source, /Quit confirmation did not show usable Quit and Cancel buttons/);
 assert.match(source, /Send-TrayCallback[^\n]*0x10202[^\n]*\s+Wait-TrayDismissal[^\n]*\s+\$devicesHandle=Wait-Devices/);
 assert.match(source, /Send-TrayCallback[^\n]*0x1007b[^\n]*\s+Send-TrayCallback[^\n]*0x10206[^\n]*\s+Send-TrayCallback[^\n]*0x1007b[^\n]*\s+\$menu=Wait-TrayMenu/);
 assert.match(source, /did not open only the menu/);
 assert.match(source, /mode='InjectedShellCallbacksWithUIA'; explorerPointerInputVerified=\$false/);
 assert.match(source, /Startup fault left the tray host alive[\s\S]+?Move-Item -LiteralPath \$startupBlocker[\s\S]+?\$service=Start-Process/);
 assert.match(source, /\$duplicate\.ExitCode -ne 3[\s\S]+Invoke-Bounded \$serviceExe @\('--stop'\)[\s\S]+\$service\.ExitCode -ne 0[\s\S]+service-lifecycle\.json/);
 assert.match(source, /\$legacyHashes\[\$relative\] = \(Get-FileHash[\s\S]+Invoke-Bounded \$installer[\s\S]+Legacy profile bytes changed across service launch and uninstall/);
 assert.ok(!source.includes('--service-health'));
 assert.ok(!source.includes('--dev-browser'));
 assert.ok(!source.includes('MUSIC_'));
});

test('tray screenshot gate detects compact rendered rows and rejects empty interiors', () => {
 const result=ps(`
 $ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
 $tokens=$null; $errors=$null
 $ast=[Management.Automation.Language.Parser]::ParseFile('./scripts/test-windows-installer.ps1',[ref]$tokens,[ref]$errors)
 if($errors){throw ($errors -join '\\n')}
 $function=$ast.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Measure-TrayScreenshot'},$true)
 Invoke-Expression $function.Extent.Text
 Add-Type @'
 public sealed class TrayImage {
  public int Width => 310;
  public int Height => 108;
  public enum Mode { Flat, Frame, TopOnly, LowDetail, BothRows }
  private readonly Mode mode;
  public TrayImage(Mode mode) { this.mode = mode; }
  public struct Pixel { public int Color; public int ToArgb() => Color; }
  public Pixel GetPixel(int x, int y) {
   int color = 32;
   if (mode != Mode.Flat) {
    if (y < 5 || y >= 103 || x < 5 || x >= 305) color = mode == Mode.Frame ? 40 + (x + y) % 12 : 40;
    else if (y < 55) color = 46;
    else if (y == 58) color = 63;
    // Compact antialiased glyphs, deliberately between the old y=19/38 and 76/95 scanlines.
    if (x >= 23 && x < 115 && ((y >= 25 && y <= 33 && (mode == Mode.BothRows || mode == Mode.TopOnly || mode == Mode.LowDetail)) ||
                               (y >= 79 && y <= 86 && (mode == Mode.BothRows || mode == Mode.LowDetail)))) {
     color = mode == Mode.LowDetail ? 80 : 80 + (x / 4 + y / 4) % 16;
    }
   }
   return new Pixel { Color = color };
  }
 }
'@
 try { $null=Measure-TrayScreenshot ([TrayImage]::new('BothRows')) }
 catch { Write-Output ('Rendered fixture rejected: '+$_.ToString()); exit 1 }
 foreach($mode in @('Flat','Frame','TopOnly','LowDetail')) {
  $rejection=''; try { $null=Measure-TrayScreenshot ([TrayImage]::new($mode)) } catch { $rejection=$_.ToString() }
  if($rejection -notlike 'Blank screenshot*'){throw ('Expected blank screenshot rejection for '+$mode+' (got: '+$rejection+')')}
 }
 Write-Output 'COMPACT_TRAY_SCREENSHOT_PASSED'
 `);
 assert.equal(result.status,0,result.stdout+result.stderr);
 assert.match(result.stdout,/COMPACT_TRAY_SCREENSHOT_PASSED/);
});

test('native uninstall exercises the hook with the task-owned service still running', () => {
 const source = read('scripts/test-windows-installer.ps1');
 assert.doesNotMatch(source, /'stop-before-uninstall'/);
 assert.ok(source.indexOf('$summary.uninstallStartedWithRunningService=$true') < source.indexOf("'uninstall' 40"));
 assert.match(source, /Expected one healthy task-owned service before uninstall/);
});

test('native trim of installer interop preserves tray HWND and paint probes', () => {
 const result=ps(`
 $ErrorActionPreference='Stop'; $tokens=$null; $errors=$null
 $ast=[Management.Automation.Language.Parser]::ParseFile('./scripts/test-windows-installer.ps1',[ref]$tokens,[ref]$errors)
 $literal=$ast.Find({param($n) $n -is [Management.Automation.Language.StringConstantExpressionAst] -and $n.Value.StartsWith('using System;')},$true)
 Add-Type -TypeDefinition $literal.Value
 foreach($name in @('ReadWindow','ReadTrayIcon','DwmGetWindowAttribute','Responsive')) {
  if (-not [CloverSmoke.Native].GetMethod($name)) { throw "Missing native tray probe: $name" }
 }
 Write-Output 'TRAY_INTEROP_COMPILED'
 `);
 assert.equal(result.status,0,result.stdout+result.stderr);
 assert.match(result.stdout,/TRAY_INTEROP_COMPILED/);
});

test('UI Automation uses the matching PowerShell runtime assemblies before installation', () => {
 const source = read('scripts/test-windows-installer.ps1');
 assert.doesNotMatch(source, /Framework64\/v4\.0\.30319/);
 assert.match(source, /Join-Path \$PSHOME/);
 for (const name of ['UIAutomationTypes', 'UIAutomationProvider', 'UIAutomationClient', 'UIAutomationClientSideProviders']) assert.ok(source.includes(`'${name}'`));
 const preflight = source.indexOf('$null=[Windows.Automation.AutomationElement]::RootElement');
 assert.ok(preflight >= 0 && preflight < source.indexOf('$mutated=$true'));
});

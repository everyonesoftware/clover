import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, existsSync, mkdtempSync, rmSync, mkdirSync, writeFileSync } from 'node:fs';
import { spawnSync } from 'node:child_process';
import { join, resolve } from 'node:path';
import { tmpdir } from 'node:os';
import { inflateSync } from 'node:zlib';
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
 for (const token of ['SourceCommit','AllowUnsigned','CloverWindows','Clover.Service.exe','--framework','vcredist143-x64','--skip-updates','Assert-PackagedPayload','ZipArchive','resources.pri','Microsoft.UI.Xaml.dll','e_sqlite3.dll','Microsoft.Data.Sqlite.dll']) assert.ok(source.includes(token), token);
 assert.doesNotMatch(source, /NativeDll|artifacts\/native|Cargo\.toml|--',\$native/);
 const development = read('apps/windows/build.ps1');
 assert.doesNotMatch(development, /NativeDll|artifacts\/native/);
 assert.match(development, /e_sqlite3\.dll/);
 assert.match(read('scripts/test-windows-installer.ps1'), /current\/e_sqlite3\.dll/);
 assert.doesNotMatch(read('apps/windows/validate-linux.sh'), /clover_core|\$native/);
 assert.equal(JSON.parse(read('apps/windows/.config/dotnet-tools.json')).tools['vpk'].version,'1.2.161');
 const app = read('apps/windows/Clover.Browser/Program.cs');
 assert.ok(app.indexOf('SetAutoApplyOnStartup(false)') < app.indexOf('InitializeComWrappers'));
 assert.match(app,/OnBeforeUninstall/);
});
test('standalone Browser project retains its executable and window branding', () => {
 const project=read('apps/windows/Clover.Browser/Clover.Browser.csproj');
 assert.match(project, /<ApplicationIcon>Assets\/CloverBrowser\.ico<\/ApplicationIcon>/);
 assert.match(project, /<Content Remove="Assets\/CloverBrowser\.ico"\s*\/>/);
 assert.match(project, /<None Remove="Assets\/CloverBrowser\.ico"\s*\/>/);
 assert.match(project, /<Content Include="Assets\/CloverBrowser\.ico" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest"\s*\/>/);
 const window=read('apps/windows/Clover.Browser/MainWindow.cs');
 assert.match(window, /AppWindow\.SetIcon\(Path\.Combine\(AppContext\.BaseDirectory, "Assets", "CloverBrowser\.ico"\)\)/);
 assert.ok(window.indexOf('AppWindow.SetIcon(') < window.indexOf('AppWindow.Resize('));
 const packager=read('scripts/build-windows-installer.ps1');
 assert.doesNotMatch(packager, /'Assets\/CloverBrowser\.png'/);
});
test('Clover ICO regenerates from product artwork and decodes at every taskbar and high-DPI size', t => {
 const directory=mkdtempSync(join(process.env.TMPDIR || tmpdir(),'clover-windows-icon-'));
 t.after(()=>rmSync(directory,{recursive:true,force:true}));
 const result=spawnSync(process.execPath,['scripts/generate-windows-icons.mjs','--output-directory',directory],{cwd:root,encoding:'utf8',timeout:30000});
 assert.equal(result.status,0,result.stdout+result.stderr);
 const icon=readFileSync(join(directory,'CloverBrowser.ico'));
 assert.deepEqual(icon,readFileSync(join(root,'apps/windows/Clover.Browser/Assets/CloverBrowser.ico')));
 assert.equal(icon.readUInt16LE(0),0); assert.equal(icon.readUInt16LE(2),1);
 const sizes=[16,20,24,32,40,48,64,96,128,256];
 assert.equal(icon.readUInt16LE(4),sizes.length);
 let expectedOffset=6+16*sizes.length;
 for(const [index,size] of sizes.entries()) {
  const entry=6+16*index, length=icon.readUInt32LE(entry+8), offset=icon.readUInt32LE(entry+12);
  assert.equal(icon[entry] || 256,size); assert.equal(icon[entry+1] || 256,size);
  assert.equal(icon.readUInt16LE(entry+4),1); assert.equal(icon.readUInt16LE(entry+6),32);
  assert.equal(offset,expectedOffset); expectedOffset+=length;
  const png=icon.subarray(offset,offset+length);
  assert.deepEqual(png.subarray(0,8),Buffer.from([137,80,78,71,13,10,26,10]));
  assert.equal(png.readUInt32BE(16),size); assert.equal(png.readUInt32BE(20),size);
  assert.equal(png[24],8); assert.equal(png[25],6);
  const compressed=[];
  for(let p=8;p<png.length;) { const n=png.readUInt32BE(p),type=png.toString('ascii',p+4,p+8); if(type==='IDAT')compressed.push(png.subarray(p+8,p+8+n)); p+=12+n; assert.ok(p<=png.length); }
  const pixels=inflateSync(Buffer.concat(compressed)); assert.equal(pixels.length,size*(1+size*4));
  for(let y=0;y<size;y++)assert.equal(pixels[y*(1+size*4)],0);
  const pixel=(x,y)=>[...pixels.subarray(y*(1+size*4)+1+x*4,y*(1+size*4)+5+x*4)];
  assert.equal(pixel(0,0)[3],0,'transparent outside rounded product tile');
  assert.deepEqual(pixel(Math.floor(size*.2),Math.floor(size*.6)),[0,107,100,255],'Clover teal background');
  assert.deepEqual(pixel(Math.floor(size*.35),Math.floor(size*.43)),[232,255,252,255],'Clover folder artwork');
 }
 assert.equal(expectedOffset,icon.length);
});
test('Service engine ICO regenerates separately and contains two storage bays at every size', t => {
 const directory=mkdtempSync(join(process.env.TMPDIR || tmpdir(),'clover-service-icon-'));
 t.after(()=>rmSync(directory,{recursive:true,force:true}));
 const result=spawnSync(process.execPath,['scripts/generate-windows-icons.mjs','--application','service','--output-directory',directory],{cwd:root,encoding:'utf8',timeout:30000});
 assert.equal(result.status,0,result.stdout+result.stderr);
 const icon=readFileSync(join(directory,'LegacyEngine.ico'));
 assert.deepEqual(icon,readFileSync(join(root,'apps/windows/Clover.Service/Assets/LegacyEngine.ico')));
 const browser=readFileSync(join(root,'apps/windows/Clover.Browser/Assets/CloverBrowser.ico'));
 const sizes=[16,20,24,32,40,48,64,96,128,256];
 assert.equal(icon.readUInt16LE(0),0); assert.equal(icon.readUInt16LE(2),1);
 assert.equal(icon.readUInt16LE(4),sizes.length);
 let expectedOffset=6+16*sizes.length;
 for(const [index,size] of sizes.entries()) {
  const entry=6+16*index, length=icon.readUInt32LE(entry+8), offset=icon.readUInt32LE(entry+12);
  assert.equal(icon[entry]||256,size); assert.equal(icon[entry+1]||256,size);
  assert.equal(icon.readUInt16LE(entry+4),1); assert.equal(icon.readUInt16LE(entry+6),32);
  assert.equal(offset,expectedOffset); expectedOffset+=length;
  const png=icon.subarray(offset,offset+length);
  assert.deepEqual(png.subarray(0,8),Buffer.from([137,80,78,71,13,10,26,10]));
  assert.equal(png.readUInt32BE(16),size); assert.equal(png.readUInt32BE(20),size);
  assert.equal(png[24],8); assert.equal(png[25],6);
  const compressed=[];
  for(let p=8;p<png.length;){const n=png.readUInt32BE(p),type=png.toString('ascii',p+4,p+8);if(type==='IDAT')compressed.push(png.subarray(p+8,p+8+n));p+=12+n;assert.ok(p<=png.length);}
  const pixels=inflateSync(Buffer.concat(compressed));assert.equal(pixels.length,size*(1+size*4));
  for(let y=0;y<size;y++)assert.equal(pixels[y*(1+size*4)],0);
  const pixel=(x,y)=>[...pixels.subarray(y*(1+size*4)+1+x*4,y*(1+size*4)+5+x*4)];
  assert.equal(pixel(0,0)[3],0);
  assert.deepEqual(pixel(Math.floor(size*.2),Math.floor(size*.6)),[0,107,100,255]);
  const browserOffset=browser.readUInt32LE(entry+12),browserLength=browser.readUInt32LE(entry+8);
  assert.notDeepEqual(png,browser.subarray(browserOffset,browserOffset+browserLength),`${size}px must distinguish roles`);
  if(size===48){
   for(const y of [15,28])assert.deepEqual(pixel(16,y),[232,255,252,255],'two pale storage bays');
   for(const y of [18,31]){
    assert.deepEqual(pixel(20,y),[0,107,100,255],'teal storage slot');
    assert.deepEqual(pixel(31,y),[0,107,100,255],'teal fixed indicator');
   }
   assert.deepEqual(pixel(16,24),[0,107,100,255],'separate bays, not a folder');
  }
 }
 assert.equal(expectedOffset,icon.length);
});
test('icon renderer refuses unsupported transforms, alpha, strokes and unknown roles', t => {
 const directory=mkdtempSync(join(process.env.TMPDIR || tmpdir(),'clover-icon-refusal-'));
 t.after(()=>rmSync(directory,{recursive:true,force:true}));
 mkdirSync(join(directory,'scripts'),{recursive:true});
 writeFileSync(join(directory,'scripts/generate-windows-icons.mjs'),read('scripts/generate-windows-icons.mjs'));
 for(const application of ['browser','service']){
  const source=application==='browser' ? 'apps/android/browser/src/main/res/drawable/ic_clover.xml' : 'scripts/assets/legacy-engine-vector.xml';
  const resource=join(directory,source.slice(0,source.lastIndexOf('/')));
  mkdirSync(resource,{recursive:true});
  const vector=read(source);
  for(const modified of [
   vector.replace('<path','<group android:translateX="2"><path').replace('</vector>','</group></vector>'),
   vector.replace('<path','<path android:fillAlpha="0.5"'),
   vector.replace('<path','<path android:strokeWidth="2" android:strokeColor="#FFFFFF"'),
   vector.replace('<vector ','<vector android:alpha="0.5" '),
  ]){
   writeFileSync(join(directory,source),modified);
   const result=spawnSync(process.execPath,[join(directory,'scripts/generate-windows-icons.mjs'),'--application',application,'--output-directory',join(directory,'out')],{encoding:'utf8',timeout:30000});
   assert.notEqual(result.status,0,'Unsupported rendering semantics must fail closed');
   assert.match(result.stderr,/Unsupported Clover icon/);
  }
 }
 const result=spawnSync(process.execPath,['scripts/generate-windows-icons.mjs','--application','unknown','--output-directory',join(directory,'out')],{cwd:root,encoding:'utf8',timeout:30000});
 assert.notEqual(result.status,0);assert.match(result.stderr,/Application must be browser or service/);
});
test('Browser in-app branding uses its generated folder PNG without duplicate PRI entries', () => {
 const project=read('apps/windows/Clover.Browser/Clover.Browser.csproj');
 assert.match(project, /<Content Remove="Assets\/CloverBrowser\.png"/);
 assert.match(project, /<None Remove="Assets\/CloverBrowser\.png"/);
 assert.match(project, /<Content Include="Assets\/CloverBrowser\.png" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest"/);
 const shell=read('apps/windows/Clover.Browser/Shell.xaml'),window=read('apps/windows/Clover.Browser/MainWindow.cs');
 for(const name of ['TitleBrandIcon','EmptyBrandIcon','AboutBrandIcon']){
  assert.match(shell,new RegExp(`<Image x:Name="${name}"`));
  assert.ok(window.includes(`C<Image>("${name}").Source`));
 }
 assert.match(window,/new BitmapImage\(new Uri\("ms-appx:\/\/\/Assets\/CloverBrowser\.png"\)\)/);
 assert.doesNotMatch(read('scripts/build-windows-installer.ps1'), /'Assets\/CloverBrowser\.png'/);
 const icon=readFileSync(join(root,'apps/windows/Clover.Browser/Assets/CloverBrowser.ico'));
 const entry=6+16*(icon.readUInt16LE(4)-1),offset=icon.readUInt32LE(entry+12),length=icon.readUInt32LE(entry+8);
 assert.deepEqual(readFileSync(join(root,'apps/windows/Clover.Browser/Assets/CloverBrowser.png')),icon.subarray(offset,offset+length));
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

test('recursive archive gate accepts Clover Service with SQLite, preserves nested bytes and permits only pinned Velopack additions', () => {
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
  [IO.File]::WriteAllText((Join-Path $publish 'e_sqlite3.dll'),'SQLite fixture')
  [IO.File]::WriteAllText((Join-Path $publish 'Licenses/ZXing.Net.txt'),'license fixture')
  function Make-Package([string]$Mode) {
   $path=Join-Path $scratch ($Mode+'.zip'); $stream=[IO.File]::Create($path)
   $zip=[IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Create)
   try {
    $entries=[Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $entries['lib/app/Clover.Service.dll']='service fixture';$entries['lib/app/e_sqlite3.dll']='SQLite fixture';$entries['lib/app/Licenses/ZXing.Net.txt']='license fixture'
    $entries['lib/app/sq.version']='metadata';$entries['lib/app/Squirrel.exe']='updater';$entries['lib/app/Clover_ExecutionStub.exe']='stub'
    if($Mode -eq 'corrupt'){$entries['lib/app/Licenses/ZXing.Net.txt']='changed'}
    if($Mode -eq 'missing'){$null=$entries.Remove('lib/app/e_sqlite3.dll')}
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
 const source=read('apps/windows/Clover.Client/ServiceLifetime.cs');
 assert.match(source,/process\.Id == Environment\.ProcessId/);
 assert.match(source,/process\.SessionId !=/);
});
test('native gate requires the installed Clover tray, Devices activation and independent uninstall', () => {
 const source = read('scripts/test-windows-installer.ps1');
 for (const token of ['--installto','CopyFromScreen','UIAutomationClient','Clover.Service.TrayHost','ReadTrayIcon','Open Clover','Quit Clover','A retired tray row is still visible','devicesVerified','--stop','uninstallVerified','Get-RemainingInstallation','cleanupErrors']) assert.ok(source.includes(token),token);
 assert.doesNotMatch(source, /Status: Running/);
 assert.match(source, /Quit confirmation did not show usable Quit and Cancel buttons/);
 assert.match(source, /'NIN_SELECT'\s*=\s*0x10400[\s\S]+?'WM_CONTEXTMENU'\s*=\s*0x1007b/i);
 assert.match(source, /Send-TrayCallback[^\n]*\$callback\.Value\s*\n\s*\$menu=Wait-TrayMenu[^\n]+\s*\n\s*Send-TrayCallback[^\n]*\$callback\.Value\s*\n\s*Wait-TrayDismissal/);
 assert.match(source, /mode='InjectedShellCallbacksWithUIA'; explorerPointerInputVerified=\$false/);
 assert.match(source, /Startup fault left the tray host alive[\s\S]+?Remove-Item -LiteralPath \$startupBlocker[\s\S]+?\$service=Start-Process/);
 assert.match(source, /\$pipe\.Connect\(5000\)[\s\S]+GetNamedPipeServerProcessId\(\$pipe\.SafePipeHandle,\[ref\]\$serverProcess\)[\s\S]+\$serverProcess -ne \$service\.Id/);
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

test('native uninstall exercises the hook with the approved service still running', () => {
 const source = read('scripts/test-windows-installer.ps1');
 assert.doesNotMatch(source, /'stop-before-uninstall'/);
 assert.ok(source.indexOf('$summary.uninstallStartedWithRunningService=$true') < source.indexOf("'uninstall' 40"));
 assert.match(source, /Expected one healthy task-owned service before uninstall/);
});

test('consent capability routing uses the real helper and fails closed on provider/action errors', () => {
 const result=ps(`
 $ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
 $tokens=$null; $errors=$null
 $ast=[Management.Automation.Language.Parser]::ParseFile('./scripts/test-windows-installer.ps1',[ref]$tokens,[ref]$errors)
 $function=$ast.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Invoke-OwnedConsentButton'},$true)
 if(-not $function){throw 'Missing capability-aware consent activation helper'}
 Invoke-Expression $function.Extent.Text
 # Mock only unavailable OS/UI capabilities; execute the actual routing helper.
 Add-Type 'namespace Windows.Automation { public class InvokePattern { public static object Pattern = new object(); } }'
 $script:events=[Collections.Generic.List[string]]::new()
 function Assert-OwnedConsentTarget { $script:events.Add('validate'); if($script:invalid){throw 'invalid target'} }
 function Get-LegacyConsentPattern { $script:events.Add('legacy-query'); if($script:legacyQueryError){throw 'legacy query failed'}; return $script:legacy }
 function Invoke-NativeConsentButton { $script:events.Add('native-action'); if($script:actionError){throw 'action failed'} }
 $pattern=[pscustomobject]@{}
 $pattern | Add-Member ScriptMethod Invoke { $script:events.Add('invoke'); if($script:actionError){throw 'action failed'} }
 $legacyPattern=[pscustomobject]@{}
 $legacyPattern | Add-Member ScriptMethod Dispose { }
 $legacyPattern | Add-Member ScriptMethod DoDefaultAction { $script:events.Add('legacy-action'); if($script:actionError){throw 'action failed'} }
 $yes=[pscustomobject]@{Current=[pscustomobject]@{NativeWindowHandle=123}}
 $yes | Add-Member ScriptMethod TryGetCurrentPattern { param($id,$output); $script:events.Add('invoke-query'); if($script:queryError){throw 'provider failed'}; $output.Value=$script:invoke; return $null -ne $script:invoke }
 function Run-Case($expected,$message='') {
  $script:events.Clear(); $caught=''; $route=''
  try {$route=Invoke-OwnedConsentButton 'dialog' $yes 'no' 42} catch {$caught=$_.ToString()}
  if($message) {if($caught -notlike ('*'+$message+'*')){throw ('Wrong failure: '+$caught)}} elseif($caught -or $route -ne $expected){throw ('Wrong route/failure: '+$route+' '+$caught)}
  return ($script:events -join ',')
 }
 $script:invalid=$false; $script:queryError=$false; $script:legacyQueryError=$false; $script:actionError=$false
 $script:invoke=$pattern; $script:legacy=$legacyPattern
 if((Run-Case 'InvokePattern') -ne 'validate,invoke-query,validate,invoke'){throw 'Invoke priority/revalidation'}
 $script:invoke=$null
 if((Run-Case 'LegacyIAccessible') -ne 'validate,invoke-query,legacy-query,validate,legacy-action'){throw 'Unsupported Invoke must use Legacy default action'}
 $script:legacy=$null
 if((Run-Case 'NativeButtonClick') -ne 'validate,invoke-query,legacy-query,native-action'){throw 'Absent UIA patterns must use the validated native Button route'}
 $script:invalid=$true
 if((Run-Case '' 'invalid target') -ne 'validate'){throw 'Invalid target queried/activated'}
 $script:invalid=$false; $script:queryError=$true
 if((Run-Case '' 'provider failed') -ne 'validate,invoke-query'){throw 'Provider errors must not fall back'}
 $script:queryError=$false; $script:legacyQueryError=$true
 if((Run-Case '' 'legacy query failed') -ne 'validate,invoke-query,legacy-query'){throw 'Legacy errors must fail closed'}
 $script:legacyQueryError=$false; $script:invoke=$pattern; $script:actionError=$true
 if((Run-Case '' 'action failed') -ne 'validate,invoke-query,validate,invoke'){throw 'Failed Invoke must not cause duplicate activation'}
 $script:invoke=$null; $script:legacy=$legacyPattern
 if((Run-Case '' 'action failed') -ne 'validate,invoke-query,legacy-query,validate,legacy-action'){throw 'Failed Legacy must fail closed'}
 $script:legacy=$null
 if((Run-Case '' 'action failed') -ne 'validate,invoke-query,legacy-query,native-action'){throw 'Failed native action must not retry'}
 Write-Output 'CONSENT_ROUTING_PASSED'
 `);
 assert.equal(result.status,0,result.stdout+result.stderr);
 assert.match(result.stdout,/CONSENT_ROUTING_PASSED/);
});

test('native consent activation requires foreground, responsiveness and fresh ownership', () => {
 const result=ps(`
 $ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
 $tokens=$null; $errors=$null
 $ast=[Management.Automation.Language.Parser]::ParseFile('./scripts/test-windows-installer.ps1',[ref]$tokens,[ref]$errors)
 $function=$ast.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Invoke-NativeConsentButton'},$true)
 if(-not $function){throw 'Missing native consent helper'}
 Invoke-Expression $function.Extent.Text
 Add-Type @'
 using System;
 namespace CloverSmoke {
  public static class Native {
   public static bool Ready=true, AllowForeground=true, FailClick=false;
   public static IntPtr Foreground=IntPtr.Zero, Clicked=IntPtr.Zero;
   public static int Clicks;
   public static bool Responsive(IntPtr h) { return Ready; }
   public static bool SetForegroundWindow(IntPtr h) { if(AllowForeground) Foreground=h; return AllowForeground; }
   public static IntPtr GetForegroundWindow() { return Foreground; }
   public static void ClickConsentButton(IntPtr dialog,IntPtr button) { Clicks++; Clicked=button; if(FailClick) throw new InvalidOperationException("native action failed"); }
  }
 }
'@
 $dialog=[pscustomobject]@{Current=[pscustomobject]@{NativeWindowHandle=100}}
 $yes=[pscustomobject]@{Current=[pscustomobject]@{NativeWindowHandle=101}}
 $script:validations=0; $script:rejectAt=0
 function Assert-OwnedConsentTarget { $script:validations++; if($script:validations -eq $script:rejectAt){throw 'invalid ownership'} }
 function Run-Case($expected='') {
  $script:validations=0; [CloverSmoke.Native]::Clicks=0; [CloverSmoke.Native]::Foreground=[IntPtr]::Zero
  $caught=''; try {Invoke-NativeConsentButton $dialog $yes 'no' 42} catch {$caught=$_.ToString()}
  if($expected){if($caught -notlike ('*'+$expected+'*')){throw ('Wrong rejection: '+$caught)}} elseif($caught){throw $caught}
 }
 Run-Case
 if([CloverSmoke.Native]::Clicks -ne 1 -or [CloverSmoke.Native]::Clicked -ne 101 -or $script:validations -lt 2){throw 'Expected one exact button activation after revalidation'}
 $script:rejectAt=1; Run-Case 'invalid ownership'
 if([CloverSmoke.Native]::Clicks){throw 'Invalid owner activated'}
 $script:rejectAt=2; Run-Case 'invalid ownership'
 if([CloverSmoke.Native]::Clicks){throw 'Stale owner activated'}
 $script:rejectAt=0; [CloverSmoke.Native]::Ready=$false; Run-Case 'hung'
 if([CloverSmoke.Native]::Clicks){throw 'Hung dialog activated'}
 [CloverSmoke.Native]::Ready=$true; [CloverSmoke.Native]::AllowForeground=$false; Run-Case 'foreground'
 if([CloverSmoke.Native]::Clicks){throw 'Inactive dialog activated'}
 [CloverSmoke.Native]::AllowForeground=$true; [CloverSmoke.Native]::FailClick=$true; Run-Case 'native action failed'
 if([CloverSmoke.Native]::Clicks -ne 1){throw 'Native action retried after failure'}
 Write-Output 'NATIVE_CONSENT_GUARDS_PASSED'
 `);
 assert.equal(result.status,0,result.stdout+result.stderr);
 assert.match(result.stdout,/NATIVE_CONSENT_GUARDS_PASSED/);
});

test('consent ownership accepts native Buttons reported as UIA Panes but rejects unsafe targets', () => {
 const result=ps(`
 $ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
 $tokens=$null; $errors=$null
 $ast=[Management.Automation.Language.Parser]::ParseFile('./scripts/test-windows-installer.ps1',[ref]$tokens,[ref]$errors)
 $function=$ast.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Assert-OwnedConsentTarget'},$true)
 if(-not $function){throw 'Missing ownership validation helper'}
 Invoke-Expression $function.Extent.Text
 $serviceExe='C:/isolated/current/Service/Clover.Service.exe'; $appExe='C:/isolated/current/Clover.Browser.exe'
 function Get-OwnedProcesses { [pscustomobject]@{ProcessId=42;ExecutablePath=$script:actualPath} }
 function Get-ConsentBrowserText { $script:browserText }
 function Get-ConsentWindowFacts($Window) { $script:facts[$Window.Current.NativeWindowHandle] }
 $dialog=[pscustomobject]@{Current=[pscustomobject]@{ProcessId=42;Name='Clover Service — Browser approval';NativeWindowHandle=100}}
 $yes=[pscustomobject]@{Current=[pscustomobject]@{ProcessId=42;AutomationId='6';IsEnabled=$true;ControlType=[pscustomobject]@{ProgrammaticName='ControlType.Button'};NativeWindowHandle=101}}
 $no=[pscustomobject]@{Current=[pscustomobject]@{ProcessId=42;AutomationId='7';IsEnabled=$true;ControlType=[pscustomobject]@{ProgrammaticName='ControlType.Button'};NativeWindowHandle=102}}
 $script:actualPath=$serviceExe; $script:browserText='Approve '+$appExe+'?'
 $script:facts=@{
  100=@{Handle=100;Exists=$true;ProcessId=42;Parent=0;ClassName='#32770';ControlId=0;Enabled=$true;Visible=$true;Title='Clover Service — Browser approval'}
  101=@{Handle=101;Exists=$true;ProcessId=42;Parent=100;ClassName='Button';ControlId=6;Enabled=$true;Visible=$true;Title='Yes'}
  102=@{Handle=102;Exists=$true;ProcessId=42;Parent=100;ClassName='Button';ControlId=7;Enabled=$true;Visible=$true;Title='No'}
 }
 Assert-OwnedConsentTarget $dialog $yes $no 42
 # Captured hosted Windows representation: UIA Pane, native Button, matching HWND/PID/parent/ID.
 $yes.Current.ControlType.ProgrammaticName='ControlType.Pane'
 $no.Current.ControlType.ProgrammaticName='ControlType.Pane'
 Assert-OwnedConsentTarget $dialog $yes $no 42
 function Must-Reject([scriptblock]$change,[scriptblock]$restore) {
  & $change; $rejected=$false
  try {Assert-OwnedConsentTarget $dialog $yes $no 42} catch {$rejected=$true} finally {& $restore}
  if(-not $rejected){throw ('Accepted unsafe target: '+$change)}
 }
 Must-Reject {$script:actualPath='C:/other/Clover.Service.exe'} {$script:actualPath=$serviceExe}
 Must-Reject {$script:browserText='C:/other/Clover.Browser.exe'} {$script:browserText=$appExe}
 Must-Reject {$dialog.Current.ProcessId=99} {$dialog.Current.ProcessId=42}
 Must-Reject {$dialog.Current.Name='Other approval'} {$dialog.Current.Name='Clover Service — Browser approval'}
 foreach($button in @($yes,$no)) {
  Must-Reject {$button.Current.ProcessId=99} {$button.Current.ProcessId=42}
  $id=$button.Current.AutomationId
  Must-Reject {$button.Current.AutomationId='8'} {$button.Current.AutomationId=$id}
  Must-Reject {$button.Current.IsEnabled=$false} {$button.Current.IsEnabled=$true}
  $controlType=$button.Current.ControlType.ProgrammaticName
  Must-Reject {$button.Current.ControlType.ProgrammaticName='ControlType.Text'} {$button.Current.ControlType.ProgrammaticName=$controlType}
  Must-Reject {$button.Current.NativeWindowHandle=0} {$button.Current.NativeWindowHandle=100+[int]$id-5}
 }
 foreach($handle in @(100,101,102)) {
  $fact=$script:facts[$handle]
  foreach($key in @('Exists','Enabled','Visible')) {Must-Reject {$fact[$key]=$false} {$fact[$key]=$true}}
  Must-Reject {$fact.ProcessId=99} {$fact.ProcessId=42}
  $class=$fact.ClassName
  Must-Reject {$fact.ClassName='NotAButtonOrDialog'} {$fact.ClassName=$class}
  Must-Reject {$fact.Handle=999} {$fact.Handle=$handle}
  if($handle -ne 100) {
   $controlId=$fact.ControlId
   Must-Reject {$fact.ControlId=8} {$fact.ControlId=$controlId}
   Must-Reject {$fact.Parent=999} {$fact.Parent=100}
  }
 }
 Must-Reject {$script:facts[100].Title='Different dialog'} {$script:facts[100].Title='Clover Service — Browser approval'}
 Write-Output 'CONSENT_OWNERSHIP_PASSED'
 `);
 assert.equal(result.status,0,result.stdout+result.stderr);
 assert.match(result.stdout,/CONSENT_OWNERSHIP_PASSED/);
});

test('consent rejection retains target properties before ownership validation fails', () => {
 const result=ps(`
 $ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
 $tokens=$null; $errors=$null
 $ast=[Management.Automation.Language.Parser]::ParseFile('./scripts/test-windows-installer.ps1',[ref]$tokens,[ref]$errors)
 $function=$ast.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Approve-OwnedService'},$true)
 Invoke-Expression $function.Extent.Text
 Add-Type 'namespace Windows.Automation { public enum TreeScope { Descendants } public class AutomationElement { public static object AutomationIdProperty=new object(); } public class PropertyCondition { public string Id; public PropertyCondition(object p,string id) {Id=id;} } }'
 $serviceExe='isolated/service.exe'; $appExe='isolated/browser.exe'; $script:evidence=@{}
 $dialog=[pscustomobject]@{}
 $dialog | Add-Member ScriptMethod FindAll {param($scope,$condition); if($condition.PSObject.Properties['Id']) { return $condition.Id }; return $condition.Value}
 function Get-OwnedProcesses { [pscustomobject]@{ProcessId=42;ExecutablePath=$serviceExe} }
 function Get-Elements { $dialog }
 function Get-ConsentElementEvidence($Element) { @{observed=$Element} }
 function Write-Evidence($Value,$Name) { $script:evidence[$Name]=$Value }
 function Assert-OwnedConsentTarget { throw 'Invalid service-owned Yes/No UIA button' }
 function Invoke-OwnedConsentButton { throw 'Invalid target must not activate' }
 $caught=''; try {Approve-OwnedService} catch {$caught=$_.ToString()}
 if($caught -notlike '*Invalid service-owned*'){throw ('Wrong failure: '+$caught)}
 if(-not $script:evidence.ContainsKey('consent-targets.json')){throw 'Missing target evidence before rejection'}
 $snapshot=$script:evidence['consent-targets.json']
 if($snapshot.servicePid -ne 42 -or $snapshot.yes.observed -ne '6' -or $snapshot.no.observed -ne '7'){throw 'Incorrect pre-validation evidence'}
 Write-Output 'CONSENT_REJECTION_EVIDENCE_PASSED'
 `);
 assert.equal(result.status,0,result.stdout+result.stderr);
 assert.match(result.stdout,/CONSENT_REJECTION_EVIDENCE_PASSED/);
});

test('consent completion does not read a destroyed dialog after the button closes it', () => {
 const result=ps(`
 $ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
 $tokens=$null; $errors=$null
 $ast=[Management.Automation.Language.Parser]::ParseFile('./scripts/test-windows-installer.ps1',[ref]$tokens,[ref]$errors)
 $function=$ast.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Approve-OwnedService'},$true)
 Invoke-Expression $function.Extent.Text
 Add-Type 'namespace Windows.Automation { public enum TreeScope { Descendants } public class AutomationElement { public static object AutomationIdProperty=new object(); } public class PropertyCondition { public string Id; public PropertyCondition(object p,string id) {Id=id;} } }'
 $serviceExe='isolated/service.exe'; $appExe='isolated/browser.exe'; $summary=@{consentVerified=$false}
 $script:closed=$false; $script:duplicate=$false; $script:evidence=@{}
 $script:dialogCurrent=[pscustomobject]@{Name='Clover Service — Browser approval';NativeWindowHandle=100}
 $script:dialog=[pscustomobject]@{}
 $script:dialog | Add-Member ScriptProperty Current {if($script:closed){throw 'ElementNotAvailable: dialog already closed'}; $script:dialogCurrent}
 $script:dialog | Add-Member ScriptMethod FindAll {param($scope,$condition); if($script:duplicate){return @('duplicate','duplicate')}; if($condition.PSObject.Properties['Id']) { return $condition.Id }; return $condition.Value}
 function Get-OwnedProcesses { [pscustomobject]@{ProcessId=42;ExecutablePath=$serviceExe} }
 function Get-Elements { if(-not $script:closed){$script:dialog} }
 function Assert-OwnedConsentTarget { }
 function Get-ConsentElementEvidence($Element) { @{observed=$Element} }
 function Invoke-OwnedConsentButton { $script:closed=$true; 'LegacyIAccessible' }
 function Write-Evidence($Value,$Name) { $script:evidence[$Name]=$Value }
 Approve-OwnedService
 if(-not $summary.consentVerified -or $script:evidence['consent-action.json'].action -ne 'LegacyIAccessible'){throw 'Consent completion evidence missing'}
 $script:closed=$false; $script:duplicate=$true; $rejected=$false
 try {Approve-OwnedService} catch {if($_ -notlike '*unique*'){throw}; $rejected=$true}
 if(-not $rejected -or $script:closed){throw 'Duplicate controls must not activate'}
 Write-Output 'CONSENT_COMPLETION_PASSED'
 `);
 assert.equal(result.status,0,result.stdout+result.stderr);
 assert.match(result.stdout,/CONSENT_COMPLETION_PASSED/);
});

test('native consent interop compiles and gate uses only validated real UI actions', () => {
 const source=read('scripts/test-windows-installer.ps1');
 assert.doesNotMatch(source,/\$yes\.GetCurrentPattern/);
 assert.match(source,/Invoke-OwnedConsentButton \$dialog \$yes \$no/);
 assert.match(source,/LegacyIAccessible/);
 assert.match(source,/consent-action\.json/);
 assert.match(source,/Consent dialog did not close/);
 const result=ps(`
 $ErrorActionPreference='Stop'; $tokens=$null; $errors=$null
 $ast=[Management.Automation.Language.Parser]::ParseFile('./scripts/test-windows-installer.ps1',[ref]$tokens,[ref]$errors)
 $literal=$ast.Find({param($n) $n -is [Management.Automation.Language.StringConstantExpressionAst] -and $n.Value.StartsWith('using System;')},$true)
 Add-Type -TypeDefinition $literal.Value
 if(-not ('CloverSmoke.LegacyAction' -as [type])){throw 'Native Legacy interop missing'}
 $rejected=$false
 try {[CloverSmoke.LegacyAction]::FromHandle([IntPtr]::Zero)} catch {if($_ -notlike '*Missing consent button HWND*'){throw}; $rejected=$true}
 if(-not $rejected){throw 'Zero HWND must fail before COM activation'}
 # Verify the COM ABI prefixes against the Windows SDK declaration order.
 $assembly=[CloverSmoke.LegacyAction].Assembly
 foreach($entry in @(
  @{name='IUIAutomation';guid='30cbe57d-d9d0-452a-ab13-7ac5ac4825ee';last='ElementFromHandle';count=4},
  @{name='IUIAutomationElement';guid='d22108aa-8ac5-49a5-837b-37bbb3d7591e';last='GetCurrentPattern';count=14},
  @{name='IUIAutomationLegacyIAccessiblePattern';guid='828055ad-355b-4435-86d5-3b51c14a9b1b';last='DoDefaultAction';count=2}
 )) {
  $type=$assembly.GetType('CloverSmoke.'+$entry.name)
  $methods=@($type.GetMethods() | Sort-Object MetadataToken)
  if($type.GUID.ToString() -ne $entry.guid -or $methods.Count -ne $entry.count -or $methods[-1].Name -ne $entry.last){throw ('Incorrect COM ABI prefix: '+$entry.name)}
 }
 # Compile only: never pretend that Linux provides COM, HWNDs or a Windows desktop.
 Write-Output 'CONSENT_INTEROP_COMPILED'
 `);
 assert.equal(result.status,0,result.stdout+result.stderr);
 assert.match(result.stdout,/CONSENT_INTEROP_COMPILED/);
});

test('UI Automation uses the matching PowerShell runtime assemblies before installation', () => {
 const source = read('scripts/test-windows-installer.ps1');
 assert.doesNotMatch(source, /Framework64\/v4\.0\.30319/);
 assert.match(source, /Join-Path \$PSHOME/);
 for (const name of ['UIAutomationTypes', 'UIAutomationProvider', 'UIAutomationClient', 'UIAutomationClientSideProviders']) assert.ok(source.includes(`'${name}'`));
 const preflight = source.indexOf('$null=[Windows.Automation.AutomationElement]::RootElement');
 assert.ok(preflight >= 0 && preflight < source.indexOf('$mutated=$true'));
});

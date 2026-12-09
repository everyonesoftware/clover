import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
const root = new URL('../apps/windows/Clover.Service/', import.meta.url);
const read = path => fs.readFileSync(new URL(path, root), 'utf8');
test('Settings uses the published shared package and one native update host without duplicate commands', () => {
  const xaml = read('Pairing/Devices.xaml');
  assert.match(read('Clover.Service.csproj'), /PackageReference Include="EveryoneSoftware.WindowsCommon" Version="\[0\.1\.15\]"/);
  assert.match(xaml, /<ContentControl[^>]*x:Name="UpdatesHost"[^>]*\/>/);
  assert.doesNotMatch(xaml, /x:Name="(?:CheckUpdates|DownloadUpdate|RestartUpdate|UpdateProgress|ApplicationVersion|UpdateStatus)"/);
  assert.doesNotMatch(xaml, /0\.1\.0|not connected to the release feed/);
});
test('the Updates card uses the Service normal palette before mounting the shared view', () => {
  const clover = read('Pairing/CloverUpdateSettings.cs').replaceAll('\r\n', '\n');
  assert.match(clover, /panel\.SetBadgeColors\(ServiceApplication\.NormalBrushColor\("AccentButtonBackground"\),\s*ServiceApplication\.NormalBrushColor\("AccentButtonForeground"\)\);/);
  const app = read('ServiceApplication.cs');
  assert.match(app, /normalTheme\s*=\s*\(ResourceDictionary\)serviceTheme\.ThemeDictionaries\["Default"\]/);
  assert.match(clover, /panel\.SetBadgeColors\([\s\S]*?Content = panel\.View/);
});
test('Clover Devices opens a Settings page with the shared current-version panel', () => {
  const xaml = read('Pairing/Devices.xaml');
  assert.match(xaml, /<Button x:Name="SettingsButton" Grid.Row="2"[^>]+Content="Settings"/);
  assert.match(xaml, /<ContentControl x:Name="UpdatesHost"/);
  const settings = read('Pairing/CloverUpdateSettings.cs');
  assert.match(settings, /new WindowsUpdatesPanel\("Clover",/);
  assert.match(settings, /CheckRequested \+= CheckClicked/);
  assert.match(settings, /Content = panel.View/);
  const window = read('Pairing/PairingWindow.cs');
  assert.match(window, /open\.Click[\s\S]*?controller\.SuspendDevices\(\);\s*view\.Clear\(\);\s*devices\.Visibility = Visibility\.Collapsed;\s*settings\.Visibility = Visibility\.Visible/);
  assert.match(window, /settings\.Visibility = Visibility\.Collapsed;\s*devices\.Visibility = Visibility\.Visible;\s*controller\.ResumeDevices\(\);\s*open\.Focus/);
  assert.match(window, /updates\?\.Dispose\(\)/);
});
test('Clover deploys its update UI library without the Browser executable', () => {
  const installer = read('../../../scripts/build-windows-installer.ps1');
  const standalone = installer.match(/function Assert-StandalonePayload[^]*?(?=\nfunction |\nif |\n\$)/)?.[0];
  assert.ok(standalone);
  assert.match(standalone, /EveryoneSoftware\.WindowsCommon\.dll/);
  assert.match(read('../build.ps1'), /EveryoneSoftware\.WindowsCommon\.dll/);
  assert.doesNotMatch(standalone, /Clover\.Browser\.exe/);
});
test('production Devices wires the shared update panel and runs actions through the controller', () => {
  const main = read('Pairing/PairingWindow.cs'), panel = read('Pairing/CloverUpdateSettings.cs');
  assert.match(main, /updates = new CloverUpdateSettings\(root, running, quit\)/);
  assert.match(main, /updates\?\.Dispose\(\)/);
  assert.match(panel, /AssemblyInformationalVersionAttribute/);
  for (const action of ['Check', 'Download', 'Restart']) {
    assert.ok(panel.includes('panel.' + action + 'Requested += ' + action + 'Clicked'));
    assert.ok(panel.includes('controller.' + action + 'Async()'));
  }
  assert.match(panel, /new WindowsUpdatesPanel\("Clover", build.Split\('\+'\)\[0\]\)/);
  assert.match(panel, /WindowsUpdatePhase\.Downloading or WindowsUpdatePhase\.Verifying => UpdatePhase\.Downloading/);
  assert.match(panel, /restartAllowed: state.Phase == WindowsUpdatePhase.Ready/);
  assert.doesNotMatch(panel, /AllowRecheckDuringDownloadOrReady|\.Parent/);
  assert.match(panel, /Render\(controller.Status\)/);
  assert.match(panel, /TryEnqueue/);
});
test('native harness includes cached-package integrity behaviors against the actual backend and SDK locator', () => {
  assert.match(read('../Clover.Update.Tests/Program.cs'), /await CachedPackageTests\.Run\(\)/);
  const behavior = read('../Clover.Update.Tests/CachedPackageTests.cs');
  assert.match(behavior, /new WindowsUpdateBackend\(new WindowsGithubSource\(Downloader\), Locator, exitGracefully\)/);
  assert.match(behavior, /RecordingLocator : TestVelopackLocator, IProcessImpl/);
  for (const behaviorName of ['ValidPackage', 'RetamperedPackage', 'RetamperedController'])
    assert.match(behavior, new RegExp(`await ${behaviorName}\\(`));
});
test('available notes use real on-demand disclosure and a separate retry without gating download', () => {
  const xaml = read('Pairing/Devices.xaml'), panel = read('Pairing/CloverUpdateSettings.cs');
  for (const [tag, name] of [['Expander', 'WhatsNew'], ['Button', 'RetryChangelog'], ['StackPanel', 'NotesGroups'], ['Expander', 'CommitDetails']]) assert.match(xaml, new RegExp(`<${tag}[^>]*x:Name="${name}"`));
  assert.match(panel, /changelog: hasOffer \? whatsNew : null/);
  assert.match(xaml, /x:Name="WhatsNew"[^>]*IsExpanded="False"/);
  assert.match(panel, /Expanding \+= NotesExpanded/);
  assert.match(panel, /await notes.LoadAsync\(\)/);
  assert.match(panel, /notes.Select\(/);
  assert.match(panel, /notes.Dispose\(\)/);
  assert.match(panel, /ApplicationBuild/);
  assert.doesNotMatch(panel, /ReleaseNotes|ReleaseBody|Version .*→/);
});
test('startup autoapply stays disabled and exact bundled-service hooks survive', () => {
  const program = read('Program.cs');
  assert.match(program, /SetAutoApplyOnStartup\(false\)/);
  assert.match(program, /OnBeforeUninstallFastCallback\(_ =>\s*\{\s*try \{ ServiceLifetime\.StopBundled\(executable\); \}/);
  assert.match(program, /OnBeforeUpdateFastCallback\(_ => ServiceLifetime\.StopBundled\(executable\)\)/);
  assert.match(read('Clover.Service.csproj'), /PackageReference Include="Velopack" Version="1.2.161"/);
});
test('the opened Clover Devices window starts update discovery without waiting for Settings', () => {
  assert.match(read('Pairing/PairingWindow.cs'), /next\.Activate\(\);\s*_ = updates!\.CheckOnStartupAsync\(\)/);
  assert.match(read('Pairing/CloverUpdateSettings.cs'), /CheckOnStartupAsync\(\) => controller\.CheckOnStartupAsync\(\)/);
});

#Requires -Version 7.2
# Disposable, unlocked Windows account only. Never extracts an installer as a substitute.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$InstallerPath, [Parameter(Mandatory)][string]$EvidenceDirectory)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Installer lifecycle requires native Windows and an unlocked interactive desktop.' }
$started=[DateTime]::UtcNow
$evidence = [IO.Path]::GetFullPath($EvidenceDirectory)
if ((Test-Path -LiteralPath $evidence) -and @(Get-ChildItem -LiteralPath $evidence -Force).Count) { throw 'EvidenceDirectory must be new/empty' }
$null = New-Item -ItemType Directory -Path $evidence -Force
$installRoot = Join-Path ([IO.Path]::GetTempPath()) ('CloverWindows-smoke-' + [guid]::NewGuid().ToString('N'))
$profile = Join-Path $env:LOCALAPPDATA 'Everyonesoftware/Clover'
$registry = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\CloverWindows'
$serviceExe = Join-Path $installRoot 'current/Clover.Service.exe'
$startupKey = 'Software\Microsoft\Windows\CurrentVersion\Run'
$startupValue = 'Everyonesoftware.Clover.Service'
$startupCommand = '"' + [IO.Path]::GetFullPath($serviceExe) + '"'
$mutated = $false
$summary = [ordered]@{ status='failed'; installRoot=$installRoot; installVerified=$false; startupFailureRelaunchVerified=$false; lifecycleVerified=$false; legacyDataRetained=$false; trayVerified=$false; devicesVerified=$false; uninstallStartedWithRunningService=$false; startupRegistrationRemoved=$false; uninstallVerified=$false; cleanupErrors=@(); failure=$null }
function Write-Evidence($Value, [string]$Name) { ConvertTo-Json -InputObject $Value -Depth 8 | Set-Content -LiteralPath (Join-Path $evidence $Name) -Encoding utf8 }
function Get-StartupRegistration {
    $key=[Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($startupKey)
    if($null -ne $key) { try { $key.GetValue($startupValue) } finally { $key.Dispose() } }
}
function Invoke-Bounded([string]$Executable, [string[]]$Arguments, [string]$Label, [int]$Seconds=35) {
    $info = [Diagnostics.ProcessStartInfo]::new($Executable)
    $info.UseShellExecute=$false; $info.WorkingDirectory=$evidence
    $info.RedirectStandardOutput=$true; $info.RedirectStandardError=$true
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $process=[Diagnostics.Process]::new(); $process.StartInfo=$info
    try {
        $null=$process.Start(); $stdout=$process.StandardOutput.ReadToEndAsync(); $stderr=$process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($Seconds*1000)) { $process.Kill($true); $null=$process.WaitForExit(3000); throw "$Label timeout" }
        if (-not $stdout.Wait(3000) -or -not $stderr.Wait(3000)) { throw "$Label logs did not close" }
        $stdout.Result | Set-Content (Join-Path $evidence "$Label-stdout.txt"); $stderr.Result | Set-Content (Join-Path $evidence "$Label-stderr.txt")
        if ($process.ExitCode -ne 0) { throw "$Label failed: $($process.ExitCode)" }
    } finally { if ($process.Id -and -not $process.HasExited) { $process.Kill($true); $null=$process.WaitForExit(3000) }; $process.Dispose() }
}
function Get-OwnedProcesses {
    Get-CimInstance Win32_Process | Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($installRoot+'\',[StringComparison]::OrdinalIgnoreCase) }
}
function Get-CloverLinks {
    $shell=New-Object -ComObject WScript.Shell
    try {
        foreach ($directory in @([Environment]::GetFolderPath('StartMenu'),[Environment]::GetFolderPath('DesktopDirectory'))) {
            foreach ($file in Get-ChildItem -LiteralPath $directory -Filter '*.lnk' -Recurse -File) {
                $shortcut=$shell.CreateShortcut($file.FullName)
                try {
                    if ($file.BaseName -in @('Clover','CloverWindows') -or $shortcut.TargetPath.StartsWith($installRoot+'\',[StringComparison]::OrdinalIgnoreCase)) {
                        [pscustomobject]@{ path=$file.FullName; target=$shortcut.TargetPath }
                    }
                } finally { $null=[Runtime.InteropServices.Marshal]::FinalReleaseComObject($shortcut) }
            }
        }
    } finally { $null=[Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell) }
}
function Get-RemainingInstallation {
    [pscustomobject]@{ files=@(if(Test-Path -LiteralPath $installRoot){Get-ChildItem -LiteralPath $installRoot -Recurse -File -Force | Select-Object -ExpandProperty FullName}); registryPresent=(Test-Path -LiteralPath $registry); shortcuts=@(Get-CloverLinks); processes=@(Get-OwnedProcesses | Select-Object ProcessId,ExecutablePath) }
}
function Get-Elements([int]$ProcessId, [string]$Title) {
    $condition=[Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$ProcessId),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$Title))
    [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,$condition)
}
function Wait-TrayMenu($Service, [DateTime]$Deadline) {
    do {
        $Service.Refresh(); if ($Service.HasExited) { throw "Installed Clover exited: $($Service.ExitCode)" }
        foreach ($candidate in @(Get-Elements $Service.Id 'Clover')) {
            if ($candidate.Current.IsOffscreen -or -not $candidate.Current.NativeWindowHandle) { continue }
            $elements=$candidate.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition)
            $shown=@($elements | Where-Object { -not $_.Current.IsOffscreen -and $_.Current.BoundingRectangle.Width -gt 0 -and $_.Current.BoundingRectangle.Height -gt 0 })
            $open=@($shown | Where-Object { $_.Current.Name -ceq 'Open Clover' -and $_.Current.IsEnabled })
            $quit=@($shown | Where-Object { $_.Current.Name -ceq 'Quit Clover' -and $_.Current.IsEnabled -and $_.Current.ControlType -eq [Windows.Automation.ControlType]::Button })
            if ($open.Count -ne 1 -or $quit.Count -ne 1) { continue }
            if (@($shown | Where-Object { $_.Current.Name -match '^(Status(:.*)?|Launch on Startup|(?:Start|Stop|Restart) service)$' }).Count) {
                throw 'A retired tray row is still visible'
            }
            $handle=[IntPtr]::new($candidate.Current.NativeWindowHandle)
            $native=[CloverSmoke.Native]::ReadWindow($handle)
            if (-not $native.Visible -or $native.ProcessId -ne $Service.Id) { continue }
            return [pscustomobject]@{ window=$candidate; open=$open[0]; quit=$quit[0]; handle=$handle }
        }
        Start-Sleep -Milliseconds 150
    } while ([DateTime]::UtcNow -lt $Deadline)
    throw 'No realized running Clover tray menu'
}
function Send-TrayCallback([IntPtr]$Receiver, [int]$ServiceProcessId, [IntPtr]$Anchor, [int]$Code) {
    $owner=[CloverSmoke.Native]::ReadWindow($Receiver)
    if (-not $owner.Exists -or $owner.ProcessId -ne $ServiceProcessId -or $owner.ClassName -cne 'Clover.Service.TrayHost') { throw 'Lost the installed Clover tray callback target' }
    if (-not [CloverSmoke.Native]::PostMessage($Receiver,0x8001,$Anchor,[IntPtr]::new($Code))) { throw 'Clover tray callback did not post' }
}
function Wait-TrayDismissal($Service, [IntPtr]$Handle) {
    $deadline=[DateTime]::UtcNow.AddSeconds(6)
    do {
        $Service.Refresh(); if ($Service.HasExited) { throw 'Clover exited instead of dismissing its popup' }
        $native=[CloverSmoke.Native]::ReadWindow($Handle)
        if (-not $native.Exists -or $native.ProcessId -ne $Service.Id) { throw 'Clover destroyed or replaced the popup instead of hiding it' }
        $visible=@(Get-Elements $Service.Id 'Clover' | Where-Object { $_.Current.NativeWindowHandle -eq $Handle.ToInt64() -and -not $_.Current.IsOffscreen })
        if (-not $native.Visible -and $visible.Count -eq 0) { return }
        Start-Sleep -Milliseconds 150
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'The realized Clover tray menu did not dismiss'
}
function Wait-Devices($Service) {
    $deadline=[DateTime]::UtcNow.AddSeconds(10)
    do {
        $windows=@(foreach ($candidate in @(Get-Elements $Service.Id 'Clover')) {
            if ($candidate.Current.IsOffscreen -or -not $candidate.Current.NativeWindowHandle) { continue }
            $devices=$candidate.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.AndCondition]::new(
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'Devices'),
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::List)))
            $local=if($devices){$devices.FindFirst([Windows.Automation.TreeScope]::Descendants,
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'This Device'))}
            if ($local -and -not $local.Current.IsOffscreen -and
                $local.GetCurrentPropertyValue([Windows.Automation.SelectionItemPattern]::IsSelectedProperty) -eq $true) {
                [IntPtr]::new($candidate.Current.NativeWindowHandle)
            }
        })
        if ($windows.Count -gt 1) { throw 'Clover opened duplicate Devices windows' }
        if ($windows.Count -eq 1) { return $windows[0] }
        Start-Sleep -Milliseconds 200
    } until ([DateTime]::UtcNow -ge $deadline)
    throw 'Clover did not open the Devices view'
}
function Measure-TrayScreenshot($Image) {
    $width=$Image.Width; $height=$Image.Height
    $colors=[Collections.Generic.HashSet[int]]::new()
    $rowColors=@(foreach ($row in 0,1) {
        $interior=[Collections.Generic.HashSet[int]]::new()
        # Inspect the middle of each action row, away from the DWM frame and divider.
        # A 19px grid misses the compact text and glyphs at the hosted runner's DPI.
        $top=[int][Math]::Floor($height*(1+4*$row)/8)
        $bottom=[int][Math]::Floor($height*(3+4*$row)/8)
        $left=[int][Math]::Floor($width/8)
        $right=[int][Math]::Floor(7*$width/8)
        for($y=$top;$y -lt $bottom;$y+=3){
            for($x=$left;$x -lt $right;$x+=3){
                $color=$Image.GetPixel($x,$y).ToArgb()
                $null=$interior.Add($color); $null=$colors.Add($color)
            }
        }
        $interior.Count
    })
    if ($colors.Count -lt 8 -or $rowColors[0] -lt 2 -or $rowColors[1] -lt 2) {
        throw "Blank screenshot: $($colors.Count) interior colors; Open/Quit counts: $($rowColors -join '/')"
    }
    return $colors.Count
}
function Save-WindowScreenshot($Window) {
    $handle=[IntPtr]::new($Window.Current.NativeWindowHandle)
    if (-not [CloverSmoke.Native]::Responsive($handle)) { throw 'Clover window is hung' }
    $null=[CloverSmoke.Native]::SetForegroundWindow($handle)
    Start-Sleep -Milliseconds 750
    if ([CloverSmoke.Native]::GetForegroundWindow() -ne $handle) { throw 'Cannot foreground Clover for screenshot' }
    $rect=[CloverSmoke.Native+RECT]::new()
    if ([CloverSmoke.Native]::DwmGetWindowAttribute($handle,9,[ref]$rect,[Runtime.InteropServices.Marshal]::SizeOf($rect)) -ne 0) { throw 'DWM frame unavailable' }
    $bounds=[Windows.Forms.SystemInformation]::VirtualScreen
    $width=$rect.Right-$rect.Left; $height=$rect.Bottom-$rect.Top
    if ($width -lt 100 -or $height -lt 100 -or $rect.Left -lt $bounds.Left -or $rect.Top -lt $bounds.Top -or $rect.Right -gt $bounds.Right -or $rect.Bottom -gt $bounds.Bottom) { throw 'Invalid/offscreen Clover bounds' }
    $image=[Drawing.Bitmap]::new($width,$height); $graphics=[Drawing.Graphics]::FromImage($image)
    try {
        $graphics.CopyFromScreen($rect.Left,$rect.Top,0,0,$image.Size)
        $image.Save((Join-Path $evidence 'window.png'),[Drawing.Imaging.ImageFormat]::Png)
        $sampledColors=Measure-TrayScreenshot $image
        Write-Evidence @{ width=$width; height=$height; sampledColors=$sampledColors; sha256=(Get-FileHash (Join-Path $evidence 'window.png')).Hash } 'screenshot.json'
    } finally { $graphics.Dispose(); $image.Dispose() }
    if (-not [CloverSmoke.Native]::Responsive($handle)) { throw 'Clover became unresponsive' }
}
try {
    if (-not [Environment]::UserInteractive -or (Get-Process -Id $PID).SessionId -eq 0) { throw 'Unlocked interactive desktop required, not assumed on CI' }
    if ($null -ne (Get-StartupRegistration)) { throw 'Existing Clover startup registration: refusing to modify it' }
    if ((Test-Path -LiteralPath $profile) -or (Test-Path -LiteralPath $registry) -or (Test-Path (Join-Path $env:LOCALAPPDATA 'CloverWindows')) -or @(Get-CloverLinks).Count -or @(Get-Process -Name Clover.Browser,Clover.Service -ErrorAction SilentlyContinue).Count) { throw 'Existing Clover installation/profile/process: refusing to alter personal repositories or other tasks' }
    $installer=(Resolve-Path -LiteralPath $InstallerPath).Path
    Add-Type -AssemblyName System.Windows.Forms,System.Drawing
    # PowerShell ships the UIA assemblies matching its own modern .NET runtime.
    # Mixing Framework 4.x assemblies with pwsh's client-side provider causes
    # UIAutomationTypes version-binding failures when RootElement is accessed.
    foreach($name in @('UIAutomationTypes','UIAutomationProvider','UIAutomationClient','UIAutomationClientSideProviders')) {
        Add-Type -Path (Join-Path $PSHOME "$name.dll")
    }
    # Resolve the actual provider before installing or launching anything.
    $null=[Windows.Automation.AutomationElement]::RootElement
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace CloverSmoke {
 public static class Native {
 [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left,Top,Right,Bottom; }
 [StructLayout(LayoutKind.Sequential)] private struct IconIdentifier { public uint Size; public IntPtr Hwnd; public uint Id; public Guid Guid; }
 [DllImport("shell32.dll")] private static extern int Shell_NotifyIconGetRect(ref IconIdentifier id,out RECT rect);
 public static bool ReadTrayIcon(IntPtr hwnd,out RECT rect) {
  var id=new IconIdentifier { Size=(uint)Marshal.SizeOf(typeof(IconIdentifier)), Hwnd=hwnd, Id=1 };
  return Shell_NotifyIconGetRect(ref id,out rect)==0 && rect.Right>rect.Left && rect.Bottom>rect.Top;
 }
  [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h,int a,out RECT r,int n);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h,int c);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h,uint m,IntPtr w,IntPtr l);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindow(string className,string title);
  [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr c);
  [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr h,uint m,UIntPtr w,IntPtr l,uint f,uint t,out UIntPtr r);
  [DllImport("user32.dll")] public static extern IntPtr OpenInputDesktop(uint f,bool i,uint a);
  [DllImport("user32.dll")] public static extern bool SwitchDesktop(IntPtr d);
  [DllImport("user32.dll")] public static extern bool CloseDesktop(IntPtr d);
  [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
  public sealed class WindowFacts {
   public uint ProcessId;
   public bool Exists,Visible;
   public string ClassName;
  }
  [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h,out uint pid);
  [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr h,System.Text.StringBuilder text,int count);
  public static WindowFacts ReadWindow(IntPtr h) {
   uint pid; GetWindowThreadProcessId(h,out pid);
   var cls=new System.Text.StringBuilder(256); GetClassName(h,cls,cls.Capacity);
   return new WindowFacts {ProcessId=pid,Exists=IsWindow(h),Visible=IsWindowVisible(h),ClassName=cls.ToString()};
  }
  public static bool Responsive(IntPtr h) { UIntPtr r; return SendMessageTimeout(h,0,UIntPtr.Zero,IntPtr.Zero,2,1000,out r)!=IntPtr.Zero; }
 }
}
'@
    $null=[CloverSmoke.Native]::SetThreadDpiAwarenessContext([IntPtr]::new(-4))
    $desktop=[CloverSmoke.Native]::OpenInputDesktop(0,$false,0x0100)
    if ($desktop -eq [IntPtr]::Zero) { throw 'No accessible input desktop' }
    try { if(-not [CloverSmoke.Native]::SwitchDesktop($desktop)){throw 'Locked desktop'} } finally { $null=[CloverSmoke.Native]::CloseDesktop($desktop) }
    $mutated=$true
    # All paths were absent at preflight. Seed only disposable old-format files
    # before Setup so installation, service startup and uninstall are covered.
    $legacyFixtures = [ordered]@{
        'repository/metadata.sqlite3' = 'legacy fixture metadata'
        'repository/blobs/aabb' = 'legacy fixture blob'
        'staging/abandoned.partial' = 'legacy fixture partial'
        'service-config/bundled-browser-grant.json' = 'legacy fixture grant'
    }
    $legacyHashes = @{}
    foreach ($relative in $legacyFixtures.Keys) {
        $fixture = Join-Path $profile $relative
        $null = New-Item -ItemType Directory -Path (Split-Path $fixture) -Force
        Set-Content -LiteralPath $fixture -Value $legacyFixtures[$relative]
        $legacyHashes[$relative] = (Get-FileHash -LiteralPath $fixture).Hash
    }
    Invoke-Bounded $installer @('--silent','--installto',$installRoot,'--log',(Join-Path $evidence 'install.log')) 'install' 45
    if ($null -ne (Get-StartupRegistration)) { throw 'Installation enabled startup without user opt-in' }
    foreach ($relative in @('Update.exe','current/Clover.Service.exe','current/Assets/Clover.ico','current/Assets/Clover.png','current/resources.pri','current/Microsoft.UI.Xaml.dll','current/Microsoft.WindowsAppRuntime.dll','current/coreclr.dll','current/hostfxr.dll','current/Velopack.dll')) {
        if ((Get-Item -LiteralPath (Join-Path $installRoot $relative)).Length -le 0) { throw "Empty installed payload: $relative" }
    }
    $registration=Get-ItemProperty -LiteralPath $registry
    if (@(Get-ChildItem -LiteralPath (Join-Path $installRoot 'current') -Recurse -File | Where-Object {
        $_.Name -match '^(?:Clover\.(?:Browser|Client)\.|.*sqlite.*\.dll$|(?:clover_core|storage_core)\.dll$)'
    }).Count) { throw 'Unexpected retired Browser, SDK, or engine payload' }
    if ($registration.InstallLocation.TrimEnd('\') -ine $installRoot.TrimEnd('\')) { throw 'Registration points at a different installation' }
    $links=@(Get-CloverLinks)
    if (-not @($links | Where-Object {$_.target.StartsWith($installRoot+'\',[StringComparison]::OrdinalIgnoreCase)}).Count) { throw 'No task-install shortcut' }
    Write-Evidence $links 'shortcuts.json'; $summary.installVerified=$true
    # Fail the real WinUI startup before the tray HWND is registered, then repair the exact install.
    $iconPath=Join-Path $installRoot 'current/Assets/Clover.ico'
    $startupBlocker=Join-Path $evidence 'clover-startup-fault.ico'
    Move-Item -LiteralPath $iconPath -Destination $startupBlocker
    $faultLog=Join-Path $evidence 'startup-fault-stderr.txt'
    try {
        $faulted=Start-Process -FilePath $serviceExe -WorkingDirectory $evidence -PassThru -RedirectStandardOutput (Join-Path $evidence 'startup-fault-stdout.txt') -RedirectStandardError $faultLog
        if (-not $faulted.WaitForExit(20000)) { throw 'Startup fault left the tray host alive and holding its singleton' }
        if ($faulted.ExitCode -ne 1 -or (Get-Content -LiteralPath $faultLog -Raw) -notmatch 'Clover tray icon could not be loaded') { throw 'Clover did not report the intended startup fault' }
    } finally { Move-Item -LiteralPath $startupBlocker -Destination $iconPath }
    $service=Start-Process -FilePath $serviceExe -WorkingDirectory $evidence -PassThru -RedirectStandardOutput (Join-Path $evidence 'service-stdout.txt') -RedirectStandardError (Join-Path $evidence 'service-stderr.txt')
    $deadline=[DateTime]::UtcNow.AddSeconds(40); $anchor=$null
    while([DateTime]::UtcNow -lt $deadline) {
        $service.Refresh(); if($service.HasExited){throw "Installed Clover exited: $($service.ExitCode)"}
        $receiver=[CloverSmoke.Native]::FindWindow('Clover.Service.TrayHost','Clover')
        $rect=[CloverSmoke.Native+RECT]::new()
        if ($receiver -ne [IntPtr]::Zero -and ([CloverSmoke.Native]::ReadWindow($receiver)).ProcessId -eq $service.Id -and
            [CloverSmoke.Native]::ReadTrayIcon($receiver,[ref]$rect)) {
            $x=[int][Math]::Floor(($rect.Left + $rect.Right) / 2); $y=[int][Math]::Floor(($rect.Top + $rect.Bottom) / 2)
            $anchor=[IntPtr]::new(($y -band 65535) * 65536L + ($x -band 65535))
            break
        }
        Start-Sleep -Milliseconds 250
    }
    if ($null -eq $anchor) { throw 'No Explorer registration for the relaunched Clover service' }
    $summary.startupFailureRelaunchVerified=$true
    Write-Evidence @{ failedPid=$faulted.Id; failedExitCode=$faulted.ExitCode; relaunchedPid=$service.Id; trayReceiverHwnd=$receiver.ToInt64() } 'startup-failure-relaunch.json'
    # Explorer may keep the icon in overflow (including while reporting a rect).
    # Prove callback handling and realized WinUI behavior, not Explorer hit-testing.
    Send-TrayCallback $receiver $service.Id $anchor 0x1007b # WM_CONTEXTMENU
    Send-TrayCallback $receiver $service.Id $anchor 0x10206 # WM_RBUTTONDBLCLK
    Send-TrayCallback $receiver $service.Id $anchor 0x1007b # repeated context callback
    $menu=Wait-TrayMenu $service ([DateTime]::UtcNow.AddSeconds(8))
    $visible=@(Get-Elements $service.Id 'Clover' | Where-Object { -not $_.Current.IsOffscreen -and $_.Current.NativeWindowHandle })
    if ($visible.Count -ne 1 -or $visible[0].Current.NativeWindowHandle -ne $menu.handle.ToInt64()) { throw 'Right click did not open only the menu' }
    $window=$menu.window
    Save-WindowScreenshot $window; $summary.trayVerified=$true
    $menu.quit.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $deadline=[DateTime]::UtcNow.AddSeconds(8); $cancel=$null
    do {
        $buttons=@($window.FindAll([Windows.Automation.TreeScope]::Descendants,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Button)) |
            Where-Object { -not $_.Current.IsOffscreen -and $_.Current.IsEnabled -and $_.Current.BoundingRectangle.Height -gt 0 })
        $confirm=@($buttons | Where-Object { $_.Current.Name -ceq 'Quit' })
        $dismiss=@($buttons | Where-Object { $_.Current.Name -ceq 'Cancel' })
        if ($confirm.Count -eq 1 -and $dismiss.Count -eq 1) { $cancel=$dismiss[0]; break }
        Start-Sleep -Milliseconds 200
    } until ([DateTime]::UtcNow -ge $deadline)
    if (-not $cancel) { throw 'Quit confirmation did not show usable Quit and Cancel buttons' }
    $cancel.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $deadline=[DateTime]::UtcNow.AddSeconds(8)
    do {
        $remainingCancel=$window.FindFirst([Windows.Automation.TreeScope]::Descendants,
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'Cancel'))
        if (-not $remainingCancel -or $remainingCancel.Current.IsOffscreen) { break }
        Start-Sleep -Milliseconds 200
    } until ([DateTime]::UtcNow -ge $deadline)
    if ($remainingCancel -and -not $remainingCancel.Current.IsOffscreen) { throw 'Quit confirmation did not dismiss on Cancel' }
    $menu=Wait-TrayMenu $service ([DateTime]::UtcNow.AddSeconds(5))
    Send-TrayCallback $receiver $service.Id $anchor 0x10202 # WM_LBUTTONUP
    Wait-TrayDismissal $service $menu.handle
    $devicesHandle=Wait-Devices $service
    Send-TrayCallback $receiver $service.Id $anchor 0x10400 # NIN_SELECT
    if ((Wait-Devices $service) -ne $devicesHandle) { throw 'Primary activation replaced the existing Devices window' }
    if ([CloverSmoke.Native]::GetForegroundWindow() -ne $devicesHandle) { throw 'Devices did not acquire foreground for the next injected context callback' }
    Send-TrayCallback $receiver $service.Id $anchor 0x1007b # WM_CONTEXTMENU
    $menu=Wait-TrayMenu $service ([DateTime]::UtcNow.AddSeconds(8))
    $pattern=$menu.open.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
    $pattern.Invoke()
    Wait-TrayDismissal $service $menu.handle
    if ((Wait-Devices $service) -ne $devicesHandle) { throw 'Open Clover did not reuse the Devices window' }
    $summary.devicesVerified=$true
    Write-Evidence @{ mode='InjectedShellCallbacksWithUIA'; explorerPointerInputVerified=$false; receiverHwnd=$receiver.ToInt64(); servicePid=$service.Id; devicesHwnd=$devicesHandle.ToInt64(); popupHwnd=$menu.handle.ToInt64(); repeatedContextWhileOpenVerified=$true; dismissed=$true } 'tray-activation.json'
    # Verify single-instance rejection and graceful --stop through the real installed executable.
    $duplicate=Start-Process -FilePath $serviceExe -WorkingDirectory $evidence -PassThru -RedirectStandardOutput (Join-Path $evidence 'duplicate-stdout.txt') -RedirectStandardError (Join-Path $evidence 'duplicate-stderr.txt')
    if (-not $duplicate.WaitForExit(10000) -or $duplicate.ExitCode -ne 3 -or $service.HasExited) { throw 'Clover singleton did not reject a duplicate' }
    Invoke-Bounded $serviceExe @('--stop') 'lifecycle-stop' 15
    if (-not $service.WaitForExit(5000) -or $service.ExitCode -ne 0 -or [CloverSmoke.Native]::IsWindow($receiver)) { throw 'Clover did not shut down gracefully through its installation signal' }
    $stoppedPid=$service.Id
    $service=Start-Process -FilePath $serviceExe -WorkingDirectory $evidence -PassThru -RedirectStandardOutput (Join-Path $evidence 'relaunch-stdout.txt') -RedirectStandardError (Join-Path $evidence 'relaunch-stderr.txt')
    $deadline=[DateTime]::UtcNow.AddSeconds(30); $ready=$false
    do {
        $service.Refresh(); if ($service.HasExited) { throw "Clover relaunch exited: $($service.ExitCode)" }
        $receiver=[CloverSmoke.Native]::FindWindow('Clover.Service.TrayHost','Clover')
        if ($receiver -ne [IntPtr]::Zero -and ([CloverSmoke.Native]::ReadWindow($receiver)).ProcessId -eq $service.Id -and
            [CloverSmoke.Native]::ReadTrayIcon($receiver,[ref]$rect)) { $ready=$true; break }
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $deadline)
    if (-not $ready) { throw 'Clover did not re-register the tray icon after graceful stop' }
    $summary.lifecycleVerified=$true
    Write-Evidence @{ initialPid=$stoppedPid; duplicateExitCode=$duplicate.ExitCode; relaunchedPid=$service.Id } 'service-lifecycle.json'
    # Leave the healthy service active: uninstall must run the real Velopack
    # shutdown hook rather than pass only because this test pre-stopped it.
    $ownedServices=@(Get-OwnedProcesses | Where-Object { $_.ExecutablePath -ieq $serviceExe })
    if($ownedServices.Count -ne 1 -or $ownedServices[0].ProcessId -ne $service.Id){throw 'Expected one healthy task-owned service before uninstall'}
    $summary.uninstallStartedWithRunningService=$true

    # Seed the exact opt-in entry to exercise the real uninstall hook; this does not test the tray gesture.
    $key=[Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($startupKey)
    try {
        if($null -ne $key.GetValue($startupValue)){throw 'Unexpected startup registration before the uninstall fixture'}
        $key.SetValue($startupValue,$startupCommand,[Microsoft.Win32.RegistryValueKind]::String)
    } finally { $key.Dispose() }
    if ((Get-StartupRegistration) -cne $startupCommand) { throw 'Startup fixture could not be read back' }
    Invoke-Bounded (Join-Path $installRoot 'Update.exe') @('--uninstall','--silent','--log',(Join-Path $evidence 'uninstall.log')) 'uninstall' 40
    $deadline=[DateTime]::UtcNow.AddSeconds(20)
    do { $remaining=Get-RemainingInstallation; if(-not $remaining.files.Count -and -not $remaining.registryPresent -and -not $remaining.shortcuts.Count -and -not $remaining.processes.Count){break}; Start-Sleep -Milliseconds 500 } while([DateTime]::UtcNow -lt $deadline)
    Write-Evidence $remaining 'uninstall-remaining.json'
    if($remaining.files.Count -or $remaining.registryPresent -or $remaining.shortcuts.Count -or $remaining.processes.Count){throw 'Uninstall left payload/registration/shortcuts/processes'}
    if($null -ne (Get-StartupRegistration)){throw 'Uninstall left the startup registration'}
    $summary.startupRegistrationRemoved=$true
    foreach ($relative in $legacyFixtures.Keys) {
        $fixture = Join-Path $profile $relative
        if (-not (Test-Path -LiteralPath $fixture -PathType Leaf) -or (Get-FileHash -LiteralPath $fixture).Hash -cne $legacyHashes[$relative]) {
            throw "Legacy profile bytes changed across service launch and uninstall: $relative"
        }
    }
    $summary.legacyDataRetained=$true
    $summary.uninstallVerified=$true; $summary.status='passed'
} catch {
    $summary.failure=$_.ToString()
    ($_ | Format-List * -Force | Out-String) | Set-Content (Join-Path $evidence 'failure.txt')
} finally {
    if($mutated) {
        # Graceful service stop first prevents native DLL locks. Forced termination is failure cleanup only.
        try { if(Test-Path -LiteralPath $serviceExe){Invoke-Bounded $serviceExe @('--stop') 'cleanup-stop' 15} } catch { $summary.cleanupErrors+="Graceful service stop: $_" }
        try {
            foreach($owned in @(Get-OwnedProcesses)) {
                $process=Get-Process -Id $owned.ProcessId -ErrorAction SilentlyContinue
                if($process -and $process.Path -ieq $owned.ExecutablePath){$summary.cleanupErrors+='Forced termination required for a task-owned process'; $process.Kill($true); if(-not $process.WaitForExit(3000)){throw 'Owned process survived cleanup'}}
            }
            if(@(Get-OwnedProcesses).Count){throw 'Orphan task-owned process'}
        } catch { $summary.cleanupErrors+="Processes: $_" }
        try {
            if((Get-StartupRegistration) -ceq $startupCommand) {
                $key=[Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($startupKey,$true)
                try { if($key.GetValue($startupValue) -ceq $startupCommand){$key.DeleteValue($startupValue,$false)} } finally { $key.Dispose() }
            }
            if($summary.status -ne 'passed' -and (Test-Path (Join-Path $installRoot 'Update.exe'))){Invoke-Bounded (Join-Path $installRoot 'Update.exe') @('--uninstall','--silent') 'cleanup-uninstall' 30}
            # Only state absent at preflight and created by this isolated test may be removed.
            if(Test-Path -LiteralPath $profile){Remove-Item -LiteralPath $profile -Recurse -Force}
            if(Test-Path -LiteralPath $profile){throw 'Task-created profile survived cleanup'}
            if(Test-Path -LiteralPath $installRoot){Remove-Item -LiteralPath $installRoot -Recurse -Force}
            if(Test-Path -LiteralPath $installRoot){throw 'Task-created install root survived cleanup'}
            $remaining=Get-RemainingInstallation
            if($remaining.registryPresent -or $remaining.shortcuts.Count -or $remaining.processes.Count){throw 'Orphans remain after cleanup'}
        } catch { $summary.cleanupErrors+="Removal: $_" }
    }
    if($summary.status -ne 'passed') {
        try {
            Write-Evidence @(Get-WinEvent -FilterHashtable @{ LogName='Application'; StartTime=$started.ToLocalTime() } -MaxEvents 30 -ErrorAction Stop |
                Where-Object { $_.ProviderName -in @('Application Error','.NET Runtime','Windows Error Reporting') } |
                Select-Object TimeCreated,Id,ProviderName,Message) 'application-events.json'
        } catch { $_.ToString() | Set-Content (Join-Path $evidence 'events-unavailable.txt') }
    }
    if($summary.cleanupErrors.Count){$summary.status='failed'}
    Write-Evidence $summary 'summary.json'
}
$summary | ConvertTo-Json -Depth 8
if($summary.status -ne 'passed'){exit 1}

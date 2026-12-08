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
$summary = [ordered]@{ status='failed'; installRoot=$installRoot; installVerified=$false; startupFailureRelaunchVerified=$false; trayVerified=$false; devicesVerified=$false; uninstallStartedWithRunningService=$false; startupRegistrationRemoved=$false; uninstallVerified=$false; cleanupErrors=@(); failure=$null }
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
            $native=[CloverSmoke.Native]::ReadConsentWindow($handle)
            if (-not $native.Visible -or $native.ProcessId -ne $Service.Id) { continue }
            return [pscustomobject]@{ window=$candidate; open=$open[0]; quit=$quit[0]; handle=$handle }
        }
        Start-Sleep -Milliseconds 150
    } while ([DateTime]::UtcNow -lt $Deadline)
    throw 'No realized running Clover tray menu'
}
function Send-TrayCallback([IntPtr]$Receiver, [int]$ServiceProcessId, [IntPtr]$Anchor, [int]$Code) {
    $owner=[CloverSmoke.Native]::ReadConsentWindow($Receiver)
    if (-not $owner.Exists -or $owner.ProcessId -ne $ServiceProcessId -or $owner.ClassName -cne 'Clover.Service.TrayHost') { throw 'Lost the installed Clover tray callback target' }
    if (-not [CloverSmoke.Native]::PostMessage($Receiver,0x8001,$Anchor,[IntPtr]::new($Code))) { throw 'Clover tray callback did not post' }
}
function Wait-TrayDismissal($Service, [IntPtr]$Handle) {
    $deadline=[DateTime]::UtcNow.AddSeconds(6)
    do {
        $Service.Refresh(); if ($Service.HasExited) { throw 'Clover exited instead of dismissing its popup' }
        $native=[CloverSmoke.Native]::ReadConsentWindow($Handle)
        if (-not $native.Exists -or $native.ProcessId -ne $Service.Id) { throw 'Clover destroyed or replaced the popup instead of hiding it' }
        $visible=@(Get-Elements $Service.Id 'Clover' | Where-Object { $_.Current.NativeWindowHandle -eq $Handle.ToInt64() -and -not $_.Current.IsOffscreen })
        if (-not $native.Visible -and $visible.Count -eq 0) { return }
        Start-Sleep -Milliseconds 150
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'Second callback did not dismiss the realized Clover tray menu'
}
function Get-ConsentBrowserText($Dialog) {
    $Dialog.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name }
}
function Get-ConsentWindowFacts($Window) {
    [CloverSmoke.Native]::ReadConsentWindow([IntPtr]::new($Window.Current.NativeWindowHandle))
}
function Get-ConsentElementEvidence($Element) {
    $current=$Element.Current
    [ordered]@{
        processId=$current.ProcessId; automationId=$current.AutomationId; name=$current.Name
        controlType=$current.ControlType.ProgrammaticName; enabled=$current.IsEnabled
        nativeWindowHandle=$current.NativeWindowHandle; native=(Get-ConsentWindowFacts $Element)
    }
}
function Assert-OwnedConsentTarget($Dialog, $Yes, $No, [int]$ServiceProcessId) {
    $owned=@(Get-OwnedProcesses | Where-Object { $_.ProcessId -eq $ServiceProcessId -and $_.ExecutablePath -ieq $serviceExe })
    if ($owned.Count -ne 1) { throw 'Consent service PID/path no longer belongs to this installation' }
    $title='Clover Service — Browser approval'
    if ($Dialog.Current.ProcessId -ne $ServiceProcessId -or $Dialog.Current.Name -cne $title) { throw 'Unexpected consent dialog owner/title' }
    if (-not @(Get-ConsentBrowserText $Dialog | Where-Object { $_.Contains($appExe) }).Count) { throw 'Service consent is not for this exact installed Browser' }
    $dialogWindow=Get-ConsentWindowFacts $Dialog
    if (-not $Dialog.Current.NativeWindowHandle -or -not $dialogWindow.Exists -or $dialogWindow.Handle -ne $Dialog.Current.NativeWindowHandle -or $dialogWindow.ProcessId -ne $ServiceProcessId -or $dialogWindow.ClassName -cne '#32770' -or $dialogWindow.Title -cne $title -or -not $dialogWindow.Enabled -or -not $dialogWindow.Visible) { throw 'Invalid native service consent dialog' }
    foreach ($entry in @(@{button=$Yes;id=6},@{button=$No;id=7})) {
        $button=$entry.button; $id=$entry.id
        # The hosted runner exposes these native MessageBox Buttons as UIA Panes.
        # Accept that proxy representation only with every native Button check below.
        if (-not $button -or $button.Current.ProcessId -ne $ServiceProcessId -or $button.Current.AutomationId -cne [string]$id -or $button.Current.ControlType.ProgrammaticName -cnotin @('ControlType.Button','ControlType.Pane') -or -not $button.Current.IsEnabled -or -not $button.Current.NativeWindowHandle) { throw 'Invalid service-owned Yes/No UIA button' }
        $native=Get-ConsentWindowFacts $button
        if (-not $native.Exists -or $native.Handle -ne $button.Current.NativeWindowHandle -or $native.ProcessId -ne $ServiceProcessId -or $native.Parent -ne $dialogWindow.Handle -or $native.ClassName -cne 'Button' -or $native.ControlId -ne $id -or -not $native.Enabled -or -not $native.Visible) { throw 'Invalid native service-owned Yes/No button' }
    }
}
function Get-LegacyConsentPattern($Button) {
    # LegacyIAccessible is a native UIA pattern, not a managed InvokePattern.
    [CloverSmoke.LegacyAction]::FromHandle([IntPtr]::new($Button.Current.NativeWindowHandle))
}
function Invoke-NativeConsentButton($Dialog, $Yes, $No, [int]$ServiceProcessId) {
    Assert-OwnedConsentTarget $Dialog $Yes $No $ServiceProcessId
    $dialogHandle=[IntPtr]::new($Dialog.Current.NativeWindowHandle)
    $buttonHandle=[IntPtr]::new($Yes.Current.NativeWindowHandle)
    if (-not [CloverSmoke.Native]::Responsive($dialogHandle)) { throw 'Consent dialog is hung' }
    # BM_CLICK requires an active dialog. Foregrounding is not an activation retry.
    # https://learn.microsoft.com/windows/win32/controls/bm-click
    $null=[CloverSmoke.Native]::SetForegroundWindow($dialogHandle)
    if ([CloverSmoke.Native]::GetForegroundWindow() -ne $dialogHandle) { throw 'Cannot foreground the owned consent dialog' }
    Assert-OwnedConsentTarget $Dialog $Yes $No $ServiceProcessId
    [CloverSmoke.Native]::ClickConsentButton($dialogHandle,$buttonHandle)
}
function Invoke-OwnedConsentButton($Dialog, $Yes, $No, [int]$ServiceProcessId) {
    Assert-OwnedConsentTarget $Dialog $Yes $No $ServiceProcessId
    $pattern=$null
    # https://learn.microsoft.com/dotnet/api/system.windows.automation.automationelement.trygetcurrentpattern
    if ($Yes.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern,[ref]$pattern)) {
        Assert-OwnedConsentTarget $Dialog $Yes $No $ServiceProcessId
        $pattern.Invoke()
        return 'InvokePattern'
    }
    # Only unsupported capability falls back. Stale elements, provider failures
    # and action errors propagate: never risk a second activation after a failure.
    $legacy=Get-LegacyConsentPattern $Yes
    if ($null -eq $legacy) {
        # A real native Button can have neither UIA action on the hosted runner.
        # Only capability absence reaches this route; provider/action errors do not.
        Invoke-NativeConsentButton $Dialog $Yes $No $ServiceProcessId
        return 'NativeButtonClick'
    }
    try {
        Assert-OwnedConsentTarget $Dialog $Yes $No $ServiceProcessId
        $legacy.DoDefaultAction()
        return 'LegacyIAccessible'
    } finally { $legacy.Dispose() }
}
function Approve-OwnedService {
    foreach ($owned in @(Get-OwnedProcesses | Where-Object { $_.ExecutablePath -ieq $serviceExe })) {
        foreach ($dialog in @(Get-Elements ([int]$owned.ProcessId) 'Clover Service — Browser approval')) {
            $yesControls=@($dialog.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,'6')))
            $noControls=@($dialog.FindAll([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,'7')))
            if ($yesControls.Count -ne 1 -or $noControls.Count -ne 1) { throw 'Expected unique service-owned Yes/No consent controls' }
            $yes=$yesControls[0]; $no=$noControls[0]
            Write-Evidence @{ servicePid=$owned.ProcessId; servicePath=$owned.ExecutablePath; browser=$appExe; dialog=(Get-ConsentElementEvidence $dialog); yes=(Get-ConsentElementEvidence $yes); no=(Get-ConsentElementEvidence $no) } 'consent-targets.json'
            Assert-OwnedConsentTarget $dialog $yes $no ([int]$owned.ProcessId)
            Write-Evidence @{ servicePid=$owned.ProcessId; servicePath=$owned.ExecutablePath; browser=$appExe; dialog=$dialog.Current.Name } 'consent.json'
            $dialogHandle=$dialog.Current.NativeWindowHandle
            $action=Invoke-OwnedConsentButton $dialog $yes $no ([int]$owned.ProcessId)
            Write-Evidence @{ action=$action; servicePid=$owned.ProcessId; dialogHwnd=$dialogHandle } 'consent-action.json'
            $consentDeadline=[DateTime]::UtcNow.AddSeconds(5)
            while (@(Get-Elements ([int]$owned.ProcessId) 'Clover Service — Browser approval').Count) {
                if ([DateTime]::UtcNow -ge $consentDeadline) { throw 'Consent dialog did not close after real button activation' }
                Start-Sleep -Milliseconds 100
            }
            $summary.consentVerified=$true
        }
    }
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
 // Native UIA COM prefixes in Windows SDK UIAutomationClient.h vtable order.
 // Only ElementFromHandle, GetCurrentPattern and DoDefaultAction are called.
 // https://learn.microsoft.com/windows/win32/api/uiautomationclient/nn-uiautomationclient-iuiautomationlegacyiaccessiblepattern
 [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
 internal interface IUIAutomation {
  void CompareElements(IntPtr a,IntPtr b,out int same);
  void CompareRuntimeIds(IntPtr a,IntPtr b,out int same);
  void GetRootElement(out IntPtr root);
  void ElementFromHandle(IntPtr hwnd,out IUIAutomationElement element);
 }
 [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
 internal interface IUIAutomationElement {
  void SetFocus();
  void GetRuntimeId(out IntPtr id);
  void FindFirst(int scope,IntPtr condition,out IntPtr found);
  void FindAll(int scope,IntPtr condition,out IntPtr found);
  void FindFirstBuildCache(int scope,IntPtr condition,IntPtr cache,out IntPtr found);
  void FindAllBuildCache(int scope,IntPtr condition,IntPtr cache,out IntPtr found);
  void BuildUpdatedCache(IntPtr cache,out IntPtr element);
  void GetCurrentPropertyValue(int id,IntPtr value);
  void GetCurrentPropertyValueEx(int id,int ignoreDefault,IntPtr value);
  void GetCachedPropertyValue(int id,IntPtr value);
  void GetCachedPropertyValueEx(int id,int ignoreDefault,IntPtr value);
  void GetCurrentPatternAs(int id,ref Guid iid,out IntPtr pattern);
  void GetCachedPatternAs(int id,ref Guid iid,out IntPtr pattern);
  [PreserveSig] int GetCurrentPattern(int id,[MarshalAs(UnmanagedType.IUnknown)] out object pattern);
 }
 [ComImport, Guid("828055ad-355b-4435-86d5-3b51c14a9b1b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
 internal interface IUIAutomationLegacyIAccessiblePattern {
  void Select(int flags);
  void DoDefaultAction();
 }
 public sealed class LegacyAction : IDisposable {
  private IUIAutomationLegacyIAccessiblePattern pattern;
  private LegacyAction(IUIAutomationLegacyIAccessiblePattern value) { pattern=value; }
  public static LegacyAction FromHandle(IntPtr hwnd) {
   if(hwnd==IntPtr.Zero) throw new InvalidOperationException("Missing consent button HWND");
   IUIAutomation automation=null; IUIAutomationElement element=null; object value=null;
   try {
    automation=(IUIAutomation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("ff48dba4-60ef-4201-aa87-54103eef594e"),true));
    automation.ElementFromHandle(hwnd,out element);
    // UIA_LegacyIAccessiblePatternId; no action if capability is absent.
    // https://learn.microsoft.com/windows/win32/api/uiautomationclient/nf-uiautomationclient-iuiautomationelement-getcurrentpattern
    int hr=element.GetCurrentPattern(10018,out value);
    if(hr==unchecked((int)0x80040204)) return null; // UIA_E_NOTSUPPORTED
    Marshal.ThrowExceptionForHR(hr);
    if(value==null) return null;
    var action=new LegacyAction((IUIAutomationLegacyIAccessiblePattern)value);
    value=null; // wrapper owns this RCW until Dispose
    return action;
   } finally {
    if(value!=null) Marshal.ReleaseComObject(value);
    if(element!=null) Marshal.ReleaseComObject(element);
    if(automation!=null) Marshal.ReleaseComObject(automation);
   }
  }
  public void DoDefaultAction() {
   if(pattern==null) throw new ObjectDisposedException(nameof(LegacyAction));
   pattern.DoDefaultAction();
  }
  public void Dispose() { if(pattern!=null) { Marshal.ReleaseComObject(pattern); pattern=null; } }
 }
 public sealed class ConsentWindow {
  public long Handle,Parent;
  public uint ProcessId;
  public int ControlId;
  public bool Exists,Enabled,Visible;
  public string ClassName,Title;
 }
 public static class Native {
 [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left,Top,Right,Bottom; }
 [StructLayout(LayoutKind.Sequential)] private struct IconIdentifier { public uint Size; public IntPtr Hwnd; public uint Id; public Guid Guid; }
 [DllImport("shell32.dll")] private static extern int Shell_NotifyIconGetRect(ref IconIdentifier id,out RECT rect);
 [DllImport("kernel32.dll", SetLastError=true)] public static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe,out uint pid);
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
  [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr h);
  [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h,out uint pid);
  [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr h);
  [DllImport("user32.dll")] private static extern int GetDlgCtrlID(IntPtr h);
  [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr h,System.Text.StringBuilder text,int count);
  [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetWindowText(IntPtr h,System.Text.StringBuilder text,int count);
  public static ConsentWindow ReadConsentWindow(IntPtr h) {
   uint pid; GetWindowThreadProcessId(h,out pid);
   var cls=new System.Text.StringBuilder(256); var title=new System.Text.StringBuilder(512);
   GetClassName(h,cls,cls.Capacity); GetWindowText(h,title,title.Capacity);
   return new ConsentWindow {Handle=h.ToInt64(),Parent=GetParent(h).ToInt64(),ProcessId=pid,ControlId=GetDlgCtrlID(h),Exists=IsWindow(h),Enabled=IsWindowEnabled(h),Visible=IsWindowVisible(h),ClassName=cls.ToString(),Title=title.ToString()};
  }
  public static bool Responsive(IntPtr h) { UIntPtr r; return SendMessageTimeout(h,0,UIntPtr.Zero,IntPtr.Zero,2,1000,out r)!=IntPtr.Zero; }
  public static void ClickConsentButton(IntPtr dialog,IntPtr button) {
   if(dialog==IntPtr.Zero || button==IntPtr.Zero) throw new InvalidOperationException("Missing consent HWND");
   if(GetForegroundWindow()!=dialog) throw new InvalidOperationException("Owned consent dialog lost foreground");
   // BM_CLICK=0x00F5. Check delivery, not the message result (which is void).
   // A timeout may already have delivered the click: propagate and never retry.
   UIntPtr result;
   if(SendMessageTimeout(button,0x00F5,UIntPtr.Zero,IntPtr.Zero,2,2000,out result)==IntPtr.Zero)
    throw new InvalidOperationException("Native consent click failed or timed out; activation will not be retried");
  }
 }
}
'@
    $null=[CloverSmoke.Native]::SetThreadDpiAwarenessContext([IntPtr]::new(-4))
    $desktop=[CloverSmoke.Native]::OpenInputDesktop(0,$false,0x0100)
    if ($desktop -eq [IntPtr]::Zero) { throw 'No accessible input desktop' }
    try { if(-not [CloverSmoke.Native]::SwitchDesktop($desktop)){throw 'Locked desktop'} } finally { $null=[CloverSmoke.Native]::CloseDesktop($desktop) }
    $mutated=$true
    Invoke-Bounded $installer @('--silent','--installto',$installRoot,'--log',(Join-Path $evidence 'install.log')) 'install' 45
    if ($null -ne (Get-StartupRegistration)) { throw 'Installation enabled startup without user opt-in' }
    foreach ($relative in @('Update.exe','current/Clover.Service.exe','current/Assets/Clover.ico','current/Assets/Clover.png','current/Microsoft.Data.Sqlite.dll','current/e_sqlite3.dll','current/resources.pri','current/Microsoft.UI.Xaml.dll','current/Microsoft.WindowsAppRuntime.dll','current/coreclr.dll','current/hostfxr.dll','current/Velopack.dll')) {
        if ((Get-Item -LiteralPath (Join-Path $installRoot $relative)).Length -le 0) { throw "Empty installed payload: $relative" }
    }
    $registration=Get-ItemProperty -LiteralPath $registry
    if (@(Get-ChildItem -LiteralPath (Join-Path $installRoot 'current') -Recurse -File -Filter 'Clover.Browser.*').Count) { throw 'Unexpected installed Browser payload' }
    if ($registration.InstallLocation.TrimEnd('\') -ine $installRoot.TrimEnd('\')) { throw 'Registration points at a different installation' }
    $links=@(Get-CloverLinks)
    if (-not @($links | Where-Object {$_.target.StartsWith($installRoot+'\',[StringComparison]::OrdinalIgnoreCase)}).Count) { throw 'No task-install shortcut' }
    Write-Evidence $links 'shortcuts.json'; $summary.installVerified=$true
    # Fail the real runner before repository health or pipe creation, without a
    # production fault switch or a pre-existing profile. Repair the same install.
    $null=New-Item -ItemType Directory -Path $profile
    $startupBlocker=Join-Path $profile 'staging'
    $null=New-Item -ItemType File -Path $startupBlocker
    $faultLog=Join-Path $evidence 'startup-fault-stderr.txt'
    $faulted=Start-Process -FilePath $serviceExe -WorkingDirectory $evidence -PassThru -RedirectStandardOutput (Join-Path $evidence 'startup-fault-stdout.txt') -RedirectStandardError $faultLog
    if (-not $faulted.WaitForExit(20000)) { throw 'Startup fault left the tray host alive and holding its singleton' }
    if ((Get-Content -LiteralPath $faultLog -Raw) -notmatch 'Clover service error:[^\r\n]*staging') { throw 'Clover did not report the intended startup fault' }
    Remove-Item -LiteralPath $startupBlocker
    $service=Start-Process -FilePath $serviceExe -WorkingDirectory $evidence -PassThru -RedirectStandardOutput (Join-Path $evidence 'service-stdout.txt') -RedirectStandardError (Join-Path $evidence 'service-stderr.txt')
    $deadline=[DateTime]::UtcNow.AddSeconds(40); $anchor=$null
    while([DateTime]::UtcNow -lt $deadline) {
        $service.Refresh(); if($service.HasExited){throw "Installed Clover exited: $($service.ExitCode)"}
        $receiver=[CloverSmoke.Native]::FindWindow('Clover.Service.TrayHost','Clover')
        $rect=[CloverSmoke.Native+RECT]::new()
        if ($receiver -ne [IntPtr]::Zero -and ([CloverSmoke.Native]::ReadConsentWindow($receiver)).ProcessId -eq $service.Id -and
            [CloverSmoke.Native]::ReadTrayIcon($receiver,[ref]$rect)) {
            $x=[int][Math]::Floor(($rect.Left + $rect.Right) / 2); $y=[int][Math]::Floor(($rect.Top + $rect.Bottom) / 2)
            $anchor=[IntPtr]::new(($y -band 65535) * 65536L + ($x -band 65535))
            break
        }
        Start-Sleep -Milliseconds 250
    }
    if ($null -eq $anchor) { throw 'No Explorer registration for the relaunched Clover service' }
    # Explorer may keep the icon in overflow (including while reporting a rect).
    # Prove callback handling and realized WinUI behavior, not Explorer hit-testing.
    $codes=[ordered]@{ 'NIN_SELECT'=0x10400; 'WM_CONTEXTMENU'=0x1007b }
    $toggles=@(foreach ($callback in $codes.GetEnumerator()) {
        Send-TrayCallback $receiver $service.Id $anchor $callback.Value
        $menu=Wait-TrayMenu $service ([DateTime]::UtcNow.AddSeconds(8))
        Send-TrayCallback $receiver $service.Id $anchor $callback.Value
        Wait-TrayDismissal $service $menu.handle
        [ordered]@{ callback=$callback.Key; packedCode=$callback.Value; popupHwnd=$menu.handle.ToInt64(); shown=$true; dismissed=$true }
    })
    Write-Evidence @{ mode='InjectedShellCallbacksWithUIA'; explorerPointerInputVerified=$false; receiverHwnd=$receiver.ToInt64(); servicePid=$service.Id; toggles=$toggles } 'tray-activation.json'
    Send-TrayCallback $receiver $service.Id $anchor 0x10401 # NIN_KEYSELECT, not a physical keystroke
    $menu=Wait-TrayMenu $service ([DateTime]::UtcNow.AddSeconds(8))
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
    $pattern=$menu.open.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
    $pattern.Invoke()
    $deadline=[DateTime]::UtcNow.AddSeconds(10)
    do {
        foreach ($candidate in @(Get-Elements $service.Id 'Clover')) {
            if ($candidate.Current.IsOffscreen) { continue }
            $devices=$candidate.FindFirst([Windows.Automation.TreeScope]::Descendants,[Windows.Automation.AndCondition]::new(
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'Devices'),
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::List)))
            $local=if($devices){$devices.FindFirst([Windows.Automation.TreeScope]::Descendants,
                [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,'This Device'))}
            if ($local -and -not $local.Current.IsOffscreen -and
                $local.GetCurrentPropertyValue([Windows.Automation.SelectionItemPattern]::IsSelectedProperty) -eq $true) { $summary.devicesVerified=$true; break }
        }
        if (-not $summary.devicesVerified) { Start-Sleep -Milliseconds 200 }
    } until ($summary.devicesVerified -or [DateTime]::UtcNow -ge $deadline)
    if (-not $summary.devicesVerified) { throw 'Clover header did not open the Devices view' }
    # Independently verify the actual per-user listener belongs to this install.
    # The production listener is only created after the repository health check.
    # No Browser approval or special service mode is required to connect.
    $sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $suffix=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($sid))).Substring(0,24)
    $pipe=[IO.Pipes.NamedPipeClientStream]::new('.','LOCAL\Everyonesoftware.Clover.v1.' + $suffix,
        [IO.Pipes.PipeDirection]::InOut,[IO.Pipes.PipeOptions]::CurrentUserOnly,[Security.Principal.TokenImpersonationLevel]::Identification)
    try {
        $pipe.Connect(5000)
        [uint32]$serverProcess=0
        if (-not [CloverSmoke.Native]::GetNamedPipeServerProcessId($pipe.SafePipeHandle,[ref]$serverProcess) -or $serverProcess -ne $service.Id) {
            throw 'The Clover listener does not belong to the task-owned service'
        }
    } finally { $pipe.Dispose() }
    $summary.startupFailureRelaunchVerified=$true
    Write-Evidence @{ failedPid=$faulted.Id; failedExitCode=$faulted.ExitCode; relaunchedPid=$service.Id; pipeServerPid=$serverProcess } 'startup-failure-relaunch.json'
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
    if(-not (Test-Path -LiteralPath (Join-Path $profile 'repository') -PathType Container)){throw 'Uninstall removed the service repository'}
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

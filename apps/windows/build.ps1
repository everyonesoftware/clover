param([string]$Dotnet = "dotnet", [string]$NativeDll = (Join-Path $PSScriptRoot "../../artifacts/native/windows-x64/storage_core.dll"),
      [string]$OutputDirectory = (Join-Path $PSScriptRoot "artifacts/Clover"))
$ErrorActionPreference = "Stop"
if (-not $IsWindows -and $PSVersionTable.PSEdition -eq "Core") { throw "Run on native Windows; Linux compile-only output is not a runnable WinUI deployment." }
if (-not (Test-Path $NativeDll)) { throw "Build the real Windows Rust storage_core.dll first: $NativeDll" }
$out = [IO.Path]::GetFullPath($OutputDirectory)
if ((Test-Path -LiteralPath $out) -and ((Get-Item -LiteralPath $out).Attributes -band [IO.FileAttributes]::ReparsePoint -or @(Get-ChildItem -LiteralPath $out -Force).Count)) { throw 'OutputDirectory must be new/empty and not linked' }
& $Dotnet publish (Join-Path $PSScriptRoot "Storage.Service/Storage.Service.csproj") -c Release -r win-x64 --self-contained true -o $out
if ($LASTEXITCODE -ne 0) { throw "Service publish failed." }
Copy-Item -LiteralPath $NativeDll -Destination (Join-Path $out "storage_core.dll") -Force
foreach ($file in @("Storage.Service.exe", "Assets/Clover.ico", "Assets/Clover.png", "storage_core.dll", "resources.pri", "Microsoft.UI.Xaml.dll", "Microsoft.WindowsAppRuntime.dll", "EveryoneSoftware.WindowsCommon.dll")) {
    if (-not (Test-Path (Join-Path $out $file))) { throw "Incomplete deployment: $file" }
}
Write-Host "Unpackaged development deployment: $out"
Write-Host "Run start-development.ps1 to open Clover in the tray. This is not an installer."

param([string]$Dotnet = "dotnet",
      [string]$OutputDirectory = (Join-Path $PSScriptRoot "artifacts/Clover"))
$ErrorActionPreference = "Stop"
if (-not $IsWindows -and $PSVersionTable.PSEdition -eq "Core") { throw "Run on native Windows; Linux compile-only output is not a runnable WinUI deployment." }

$out = [IO.Path]::GetFullPath($OutputDirectory)
if ((Test-Path -LiteralPath $out) -and ((Get-Item -LiteralPath $out).Attributes -band [IO.FileAttributes]::ReparsePoint -or @(Get-ChildItem -LiteralPath $out -Force).Count)) { throw 'OutputDirectory must be new/empty and not linked' }
& $Dotnet publish (Join-Path $PSScriptRoot "Clover.Service/Clover.Service.csproj") -c Release -r win-x64 --self-contained true -o $out
if ($LASTEXITCODE -ne 0) { throw "Service publish failed." }
foreach ($file in @("Clover.Service.exe", "Assets/Clover.ico", "Assets/Clover.png", "resources.pri", "Microsoft.UI.Xaml.dll", "Microsoft.WindowsAppRuntime.dll", "Microsoft.WindowsAppRuntime.Insights.Resource.dll", "EveryoneSoftware.WindowsCommon.dll")) {
    if (-not (Test-Path (Join-Path $out $file))) { throw "Incomplete deployment: $file" }
}
if (Get-ChildItem -LiteralPath $out -Recurse -File -Force | Where-Object { $_.Name -match '^(?:Clover\.(?:Browser|Client)\.|.*sqlite.*\.dll$|(?:clover_core|storage_core)\.dll$)' }) { throw 'Retired Browser, SDK or repository engine in deployment' }
Write-Host "Unpackaged development deployment: $out"
Write-Host "Run start-development.ps1 to open Clover in the tray. This is not an installer."

param([string]$Deployment = (Join-Path $PSScriptRoot "artifacts/Clover"))
$ErrorActionPreference = "Stop"
$service = (Resolve-Path -LiteralPath (Join-Path $Deployment "Storage.Service.exe")).Path
Start-Process -FilePath $service -WorkingDirectory (Split-Path $service)
Write-Host "Clover is starting. Open its tray menu to manage the service or open Devices."

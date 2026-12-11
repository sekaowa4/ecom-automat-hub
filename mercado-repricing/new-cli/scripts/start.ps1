$ErrorActionPreference='Stop'
$taskRoot=Split-Path $PSScriptRoot -Parent
$taskPackage=Join-Path $taskRoot 'dist/MercadoRepricing-0.07'
& (Join-Path $taskPackage '启动新版.ps1')
param([Parameter(Mandatory)][string]$OutFile)

$ErrorActionPreference = 'Stop'
$brand = Join-Path (Split-Path -Parent $PSScriptRoot) 'RCEasyControl.ico'
[System.IO.File]::Copy($brand, $OutFile, $false)

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$build = Join-Path $root 'build.ps1'
$output = Join-Path $root 'bin/compatibility'
$temp = Join-Path $output 'tmp'
$null = New-Item -ItemType Directory -Force -Path $temp
$oldTemp = $env:TEMP
$oldTmp = $env:TMP
Push-Location -LiteralPath $root
try {
    $env:TEMP = $temp
    $env:TMP = $temp
    $csv = Join-Path $output 'compatibility.csv'
    if (Test-Path -LiteralPath $csv) {
        Remove-Item -LiteralPath $csv
    }
    & $build -ManagedOnly -TestMain PrivateRun -TestSources tests/PrivateRun.cs -OutDir $output
    & $build -ManagedOnly -TestMain CompatibilityChecks -TestSources tests/CompatibilityChecks.cs -OutDir $output
    & (Join-Path $output 'PrivateRun.exe') (Join-Path $output 'CompatibilityChecks.exe')
    $result = $LASTEXITCODE
    if ($result -ne 0 -or !(Test-Path -LiteralPath $csv)) {
        throw ('兼容性检查失败（退出码 {0}）。逐项结果见 bin/compatibility/compatibility.csv。' -f $result)
    }
    & $build -ManagedOnly -TestMain SelectionChecks -TestSources @('tests/SelectionChecks.cs', 'tests/CompatibilityChecks.cs') -OutDir $output
    & (Join-Path $output 'PrivateRun.exe') (Join-Path $output 'SelectionChecks.exe')
    if ($LASTEXITCODE -ne 0) { throw ('选择回归失败（退出码 {0}）。' -f $LASTEXITCODE) }
    Write-Output 'bin/compatibility/compatibility.csv'
} finally {
    $env:TEMP = $oldTemp
    $env:TMP = $oldTmp
    Pop-Location
}

[CmdletBinding()]
param([string]$CaptureDirectory, [switch]$OfflineOnly, [switch]$Edge)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (!$OfflineOnly) {
    if (!$CaptureDirectory) { $CaptureDirectory = Join-Path $root 'bin' }
    $dlls = @('RCEasyControl.Capture.dll', 'RCEasyControl.Graphics.dll') | ForEach-Object {
        (Resolve-Path -LiteralPath (Join-Path $CaptureDirectory $_)).Path
    }
}
$output = Join-Path $root 'bin/readtiny'
if ($OfflineOnly) { $output = Join-Path $root 'bin/readtiny-offline' }
$temp = Join-Path $output 'tmp'
$null = New-Item -ItemType Directory -Force -Path $temp
$oldTemp = $env:TEMP
$oldTmp = $env:TMP
try {
    $env:TEMP = $temp
    $env:TMP = $temp
    if (!$OfflineOnly) { Copy-Item -LiteralPath $dlls -Destination $output }
    & (Join-Path $root 'build.ps1') -ManagedOnly -TestMain ReadTinyChecks -TestSources tests/ReadTinyChecks.cs -OutDir $output
    $runner = Join-Path $output 'PrivateRun.exe'
    $csc = Join-Path $env:windir 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
    & $csc /nologo /platform:x64 "/out:$runner" (Join-Path $PSScriptRoot 'PrivateRun.cs')
    if ($LASTEXITCODE -ne 0) { throw '隔离桌面启动器编译失败。' }
    $csv = Join-Path $output 'readtiny-results.csv'
    if (Test-Path -LiteralPath $csv) { Remove-Item -LiteralPath $csv }
    $exe = Join-Path $output 'ReadTinyChecks.exe'
    if ($OfflineOnly) { & $runner $exe '--offline' }
    elseif ($Edge) { & $exe '--edge' }
    else { & $runner $exe }
    $result = $LASTEXITCODE
    if (Test-Path -LiteralPath $csv) {
        if ($OfflineOnly) {
            Write-Output 'bin/readtiny-offline/readtiny-results.csv'
        } else {
            Write-Output 'bin/readtiny/readtiny-results.csv'
        }
    }
    if ($result -ne 0 -or !(Test-Path -LiteralPath $csv)) {
        throw ("框选识字检查未全部完成（退出码 {0}）。" -f $result)
    }
}
finally {
    $env:TEMP = $oldTemp
    $env:TMP = $oldTmp
}

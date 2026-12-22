#requires -Version 7.0
[CmdletBinding()]
param(
    [switch]$InputDesktop,
    [ValidateNotNullOrEmpty()]
    [string]$HeaderRoot = (Join-Path $PSScriptRoot '../..'),
    [string]$GraphicsDll,
    [ValidatePattern('^[0-9A-Fa-f]{64}$')]
    [string]$ExpectedSha256,
    [ValidateRange(20, 600)]
    [int]$TimeoutSeconds = 240
)

$ErrorActionPreference = 'Stop'
$resolved = (Resolve-Path -LiteralPath (Join-Path $HeaderRoot 'FrameApi.h')).ProviderPath
$include = [IO.Path]::GetRelativePath($PSScriptRoot, [IO.Path]::GetDirectoryName($resolved))
$PSNativeCommandUseErrorActionPreference = $false
if ($InputDesktop -and ($GraphicsDll -notmatch '^[A-Za-z]:\\' -or !$ExpectedSha256)) {
    throw '-InputDesktop 需要本地 DLL 的绝对路径和可信 SHA-256。'
}

$compiler = (Get-Command g++.exe -CommandType Application -ErrorAction Stop).Source
$build = 'build-' + [Guid]::NewGuid().ToString('N')
$temporary = Join-Path $build 'tmp'
$executable = Join-Path $build 'RcgGeometry.exe'
$oldTemp = $env:TEMP
$oldTmp = $env:TMP
$oldTmpDir = $env:TMPDIR

Push-Location -LiteralPath $PSScriptRoot
try {
    New-Item -ItemType Directory -Path $build | Out-Null
    New-Item -ItemType Directory -Path $temporary | Out-Null
    # Keep project arguments relative so GCC's narrow file APIs can use a
    # Unicode working directory. Keep compiler scratch inside this build.
    $env:TEMP = $temporary
    $env:TMP = $temporary
    $env:TMPDIR = $temporary
    & $compiler -municode -std=c++20 -O2 -Wall -Wextra -Werror -static -D_WIN32_WINNT=0x0A00 `
        -I $include GeometryVerifier.cpp -o $executable -luser32 -lgdi32 -lole32 -lruntimeobject -lbcrypt
    if ($LASTEXITCODE -ne 0) { throw "MinGW 编译失败，退出码 $LASTEXITCODE。" }
} finally {
    $env:TEMP = $oldTemp
    $env:TMP = $oldTmp
    $env:TMPDIR = $oldTmpDir
    Pop-Location
}

Write-Host "编译产物 $executable"
if (!$InputDesktop) { return }

$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = Join-Path $PSScriptRoot $executable
$start.WorkingDirectory = Join-Path $PSScriptRoot $build
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
foreach ($argument in @('--input-desktop', $GraphicsDll, $ExpectedSha256, (1000 * ($TimeoutSeconds - 5)))) {
    $start.ArgumentList.Add([string]$argument)
}

$process = [Diagnostics.Process]::Start($start)
try {
    Write-Host "CSV 记录 $(Join-Path $build 'geometry.csv')"
    if (!$process.WaitForExit(1000 * $TimeoutSeconds)) {
        if (!$process.HasExited) {
            try { $process.Kill() }
            catch [InvalidOperationException] { if (!$process.HasExited) { throw } }
        }
        $null = $process.WaitForExit(2000)
        Write-Error '测试达到硬超时。CSV 若已生成，只能作为部分结果。' -ErrorAction Continue
        exit 124
    }
    exit $process.ExitCode
} finally {
    $process.Dispose()
}

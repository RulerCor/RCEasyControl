#requires -Version 7.0
[CmdletBinding()]
param(
    [switch]$InputDesktop,
    [string]$GraphicsDll,
    [ValidatePattern('^[0-9A-Fa-f]{64}$')]
    [string]$ExpectedSha256,
    [ValidateNotNullOrEmpty()]
    [string]$HeaderRoot = (Join-Path -Path $PSScriptRoot -ChildPath '../..'),
    [ValidateRange(1, 250)]
    [int]$SamplesPerLane = 25,
    [ValidateRange(33, 2000)]
    [int]$MinIntervalMs = 50,
    [ValidateRange(20, 600)]
    [int]$TimeoutSeconds = 120
)

$ErrorActionPreference = 'Stop'
if (!$IsWindows -or ![Environment]::Is64BitProcess) {
    throw '需要 Windows x64 和 64 位 PowerShell 7。'
}
if ($InputDesktop -and ($GraphicsDll -notmatch '^[A-Za-z]:\\' -or !$ExpectedSha256)) {
    throw '-InputDesktop 需要 -GraphicsDll 本地绝对路径和 -ExpectedSha256 独立可信摘要。'
}

function New-ProcessInfo([string]$FileName, [string]$Directory, [string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $FileName
    $info.WorkingDirectory = $Directory
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    return $info
}

$header = Get-Item -LiteralPath (Join-Path -Path $HeaderRoot -ChildPath 'FrameApi.h')
if ($header -isnot [IO.FileInfo]) { throw '-HeaderRoot 必须包含公开头 FrameApi.h。' }
$compiler = Get-Command -Name 'x86_64-w64-mingw32-g++.exe' -CommandType Application -ErrorAction SilentlyContinue |
    Select-Object -First 1
if (!$compiler) {
    $compiler = Get-Command -Name 'g++.exe' -CommandType Application | Select-Object -First 1
}

$buildName = 'build-' + [Guid]::NewGuid().ToString('N')
$build = (New-Item -ItemType Directory -Path (Join-Path -Path $PSScriptRoot -ChildPath $buildName)).FullName
$include = (New-Item -ItemType Directory -Path (Join-Path -Path $build -ChildPath 'include')).FullName
$null = New-Item -ItemType Directory -Path (Join-Path -Path $build -ChildPath 'tmp')
# Stage the standalone header so MinGW sees a relative ASCII include path.
Copy-Item -LiteralPath $header.FullName -Destination (Join-Path -Path $include -ChildPath 'FrameApi.h')

$buildInfo = New-ProcessInfo $compiler.Source $PSScriptRoot @(
    '-std=c++20', '-O2', '-Wall', '-Wextra', '-Werror', '-static', '-municode',
    '-D_WIN32_WINNT=0x0A00', '-finput-charset=UTF-8', '-fexec-charset=UTF-8',
    '-I', "$buildName/include", 'RcgPlane.cpp', '-o', "$buildName/RcgPlane.exe",
    '-luser32', '-lgdi32', '-lruntimeobject', '-lbcrypt'
)
foreach ($variable in 'TMP', 'TEMP', 'TMPDIR') { $buildInfo.Environment[$variable] = "$buildName/tmp" }
$compile = [Diagnostics.Process]::Start($buildInfo)
try {
    $compile.WaitForExit()
    if ($compile.ExitCode -ne 0) { throw "MinGW-w64 x64 编译失败，退出码 $($compile.ExitCode)。" }
} finally {
    $compile.Dispose()
}

$exe = Join-Path -Path $build -ChildPath 'RcgPlane.exe'
Write-Output $exe
if (!$InputDesktop) { return }

$runInfo = New-ProcessInfo $exe $build @(
    '--input-desktop', $GraphicsDll, $ExpectedSha256,
    [string]$SamplesPerLane, [string]$MinIntervalMs, [string]$TimeoutSeconds
)
$process = [Diagnostics.Process]::Start($runInfo)
try {
    $timedOut = !$process.WaitForExit($TimeoutSeconds * 1000)
    if ($timedOut) {
        try { $process.Kill() }
        catch [InvalidOperationException] { if (!$process.HasExited) { throw } }
        $null = $process.WaitForExit(2000)
    }
    $code = if ($timedOut) { 124 } else { $process.ExitCode }
} finally {
    $process.Dispose()
}

foreach ($name in 'checks.csv', 'first-frames.csv', 'samples.csv') {
    $file = Join-Path -Path $build -ChildPath $name
    if (Test-Path -LiteralPath $file -PathType Leaf) { Write-Output $file }
}
if ($timedOut) {
    Write-Warning '达到硬超时。已生成的 CSV 只覆盖部分测试。'
} elseif ($code -eq 0) {
    $checkFile = Join-Path -Path $build -ChildPath 'checks.csv'
    $suite = Import-Csv -LiteralPath $checkFile | Where-Object test -eq 'suite' | Select-Object -Last 1
    if ($suite.status -ne 'pass') {
        Write-Warning 'CSV 缺少通过的 suite 记录。'
        $code = 1
    }
}
exit $code

[CmdletBinding()]
param(
    [ValidateRange(1000, 60000)]
    [int]$IdleMs = 45000,
    [string]$IncludeDirectory = (Split-Path -Parent $PSScriptRoot),
    [string]$PluginDirectory = (Join-Path $PSScriptRoot '../bin'),
    [string]$PrivateRunSource,
    [ValidatePattern('^[0-9A-Fa-f]{64}$')][string]$ExpectedSha256,
    [switch]$InputDesktop
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if (!$PrivateRunSource) { $PrivateRunSource = Join-Path $PSScriptRoot 'PrivateRun.cs' }
$PrivateRunSource = (Resolve-Path -LiteralPath $PrivateRunSource).Path
$IncludeDirectory = (Resolve-Path -LiteralPath $IncludeDirectory).Path
if (!$ExpectedSha256) {
    $source = Join-Path $PSScriptRoot '../GraphicsBridge.cs'
    $manifest = Join-Path $PSScriptRoot '../graphics.sha256'
    if (Test-Path -LiteralPath $source -PathType Leaf) {
        $pin = [regex]::Match([IO.File]::ReadAllText($source), 'const string Expected\s*=\s*"([0-9A-Fa-f]{64})"\s*;')
        if ($pin.Success) { $ExpectedSha256 = $pin.Groups[1].Value }
    } elseif (Test-Path -LiteralPath $manifest -PathType Leaf) {
        $ExpectedSha256 = [IO.File]::ReadAllText($manifest).Trim()
    }
    if ($ExpectedSha256 -notmatch '^[0-9A-Fa-f]{64}
}
$bin = (New-Item -ItemType Directory -Force -Path (Join-Path $PSScriptRoot '../bin/rcg-test')).FullName
Copy-Item -LiteralPath (Join-Path $PluginDirectory 'RCEasyControl.Graphics.dll') -Destination $bin -Force

$compiler = (Get-Command g++.exe -ErrorAction Stop).Source
$csc = Join-Path $env:windir 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$launcher = Join-Path $bin 'PrivateRun.exe'
$test = Join-Path $bin 'RcgApiV2Tests.exe'
$dll = Join-Path $bin 'RCEasyControl.Graphics.dll'
$scratch = Join-Path $bin 'scratch'
foreach ($inputFile in @($csc, $PrivateRunSource, $dll, (Join-Path $IncludeDirectory 'FrameApi.h'))) {
    if (!(Test-Path -LiteralPath $inputFile -PathType Leaf)) {
        throw '缺少测试依赖。请核对公开头文件、DLL、隔离启动器源码和 .NET Framework x64 编译器。'
    }
}

New-Item -ItemType Directory -Path $scratch -Force | Out-Null
$previousTemp = $env:TEMP
$previousTmp = $env:TMP
$stream = [IO.File]::Open($dll, 'Open', 'Read', 'Read')
try {
    if ((Get-FileHash -InputStream $stream -Algorithm SHA256).Hash -ne $ExpectedSha256) {
        throw '图形模块 SHA-256 与该版本不匹配，已停止测试。'
    }
    $env:TEMP = $scratch
    $env:TMP = $scratch
    & $csc /nologo /target:exe /platform:x64 ("/out:$launcher") $PrivateRunSource
    if ($LASTEXITCODE -ne 0) { throw '编译隔离桌面启动器失败。' }

    & $compiler -std=c++20 -O2 -Wall -Wextra -Werror -D_WIN32_WINNT=0x0A00 -static -municode `
        -I $IncludeDirectory (Join-Path $PSScriptRoot 'RcgApiV2Tests.cpp') -o $test -luser32 -lgdi32 -lole32 -lpsapi
    if ($LASTEXITCODE -ne 0) { throw '编译 C++ 测试失败。' }

    if (!$InputDesktop) {
        & $launcher $test "$IdleMs"
        exit $LASTEXITCODE
    }

    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $test
    $start.Arguments = "$IdleMs --input-desktop"
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $process = [Diagnostics.Process]::Start($start)
    try {
        $outputTask = $process.StandardOutput.ReadToEndAsync()
        if (!$process.WaitForExit(90000)) {
            $process.Kill()
            $process.WaitForExit()
            Write-Output ($outputTask.GetAwaiter().GetResult())
            throw '测试超出 90 秒，已结束本次测试进程。'
        }
        Write-Output ($outputTask.GetAwaiter().GetResult())
        exit $process.ExitCode
    } finally {
        $process.Dispose()
    }
} finally {
    $stream.Dispose()
    $env:TEMP = $previousTemp
    $env:TMP = $previousTmp
}
) {
        throw '请从可信来源取得当前图形模块的 SHA-256。'
    }
}
$bin = (New-Item -ItemType Directory -Force -Path (Join-Path $PSScriptRoot '../bin/rcg-test')).FullName
Copy-Item -LiteralPath (Join-Path $PluginDirectory 'RCEasyControl.Graphics.dll') -Destination $bin -Force

$compiler = (Get-Command g++.exe -ErrorAction Stop).Source
$csc = Join-Path $env:windir 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$launcher = Join-Path $bin 'PrivateRun.exe'
$test = Join-Path $bin 'RcgApiV2Tests.exe'
$dll = Join-Path $bin 'RCEasyControl.Graphics.dll'
$scratch = Join-Path $bin 'scratch'
foreach ($inputFile in @($csc, $PrivateRunSource, $dll, (Join-Path $IncludeDirectory 'FrameApi.h'))) {
    if (!(Test-Path -LiteralPath $inputFile -PathType Leaf)) {
        throw '缺少测试依赖。请核对公开头文件、DLL、隔离启动器源码和 .NET Framework x64 编译器。'
    }
}

New-Item -ItemType Directory -Path $scratch -Force | Out-Null
$previousTemp = $env:TEMP
$previousTmp = $env:TMP
$stream = [IO.File]::Open($dll, 'Open', 'Read', 'Read')
try {
    if ((Get-FileHash -InputStream $stream -Algorithm SHA256).Hash -ne $ExpectedSha256) {
        throw '图形模块 SHA-256 与该版本不匹配，已停止测试。'
    }
    $env:TEMP = $scratch
    $env:TMP = $scratch
    & $csc /nologo /target:exe /platform:x64 ("/out:$launcher") $PrivateRunSource
    if ($LASTEXITCODE -ne 0) { throw '编译隔离桌面启动器失败。' }

    & $compiler -std=c++20 -O2 -Wall -Wextra -Werror -D_WIN32_WINNT=0x0A00 -static -municode `
        -I $IncludeDirectory (Join-Path $PSScriptRoot 'RcgApiV2Tests.cpp') -o $test -luser32 -lgdi32 -lole32 -lpsapi
    if ($LASTEXITCODE -ne 0) { throw '编译 C++ 测试失败。' }

    if (!$InputDesktop) {
        & $launcher $test "$IdleMs"
        exit $LASTEXITCODE
    }

    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $test
    $start.Arguments = "$IdleMs --input-desktop"
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $process = [Diagnostics.Process]::Start($start)
    try {
        $outputTask = $process.StandardOutput.ReadToEndAsync()
        if (!$process.WaitForExit(90000)) {
            $process.Kill()
            $process.WaitForExit()
            Write-Output ($outputTask.GetAwaiter().GetResult())
            throw '测试超出 90 秒，已结束本次测试进程。'
        }
        Write-Output ($outputTask.GetAwaiter().GetResult())
        exit $process.ExitCode
    } finally {
        $process.Dispose()
    }
} finally {
    $stream.Dispose()
    $env:TEMP = $previousTemp
    $env:TMP = $previousTmp
}

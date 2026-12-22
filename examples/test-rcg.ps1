[CmdletBinding(DefaultParameterSetName = 'Capture')]
param(
    [Parameter(ParameterSetName = 'Capture')]
    [string]$GraphicsDll,
    [Parameter(ParameterSetName = 'Capture')]
    [ValidatePattern('^[0-9A-Fa-f]{64}$')]
    [string]$ExpectedSha256,
    [Parameter(ParameterSetName = 'Capture')]
    [switch]$CurrentDesktop,
    [Parameter(Mandatory, ParameterSetName = 'BuildOnly')]
    [switch]$BuildOnly,
    [Parameter(Mandatory, ParameterSetName = 'Offline')]
    [switch]$Offline
)

$ErrorActionPreference = 'Stop'
if (![Environment]::Is64BitOperatingSystem) { throw '示例需要 Windows x64。' }
$root = Split-Path -Parent $PSScriptRoot
$stream = $null
$saved = @{}
try {
    if ($PSCmdlet.ParameterSetName -eq 'Capture') {
        if (!$ExpectedSha256) {
            $source = Join-Path $root 'GraphicsBridge.cs'
            $manifest = Join-Path $root 'graphics.sha256'
            if (Test-Path -LiteralPath $source -PathType Leaf) {
                $pin = [regex]::Match([IO.File]::ReadAllText($source), 'const string Expected\s*=\s*"([0-9A-Fa-f]{64})"\s*;')
                if ($pin.Success) { $ExpectedSha256 = $pin.Groups[1].Value }
            } elseif (Test-Path -LiteralPath $manifest -PathType Leaf) {
                $ExpectedSha256 = [IO.File]::ReadAllText($manifest).Trim()
            }
            if ($ExpectedSha256 -notmatch '^[0-9A-Fa-f]{64}$') {
                throw '请通过 -ExpectedSha256 提供由可信发行清单确认的 SHA-256。'
            }
        }
        if (!$GraphicsDll) { $GraphicsDll = Join-Path $root 'bin\RCEasyControl.Graphics.dll' }
        $dll = Get-Item -LiteralPath $GraphicsDll
        if ($dll -isnot [IO.FileInfo] -or $dll.FullName -notmatch '^[A-Za-z]:\\') {
            throw '请提供 RCG DLL 的本地文件路径。'
        }
        $stream = [IO.File]::Open($dll.FullName, 'Open', 'Read', 'Read')
        if ((Get-FileHash -InputStream $stream -Algorithm SHA256).Hash -ne $ExpectedSha256) {
            throw 'RCG DLL 的 SHA-256 与可信摘要不匹配，请核对 DLL 的来源和版本。'
        }
    }

    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (!(Test-Path -LiteralPath $vswhere)) { throw '缺少 Visual Studio Installer 的 vswhere.exe。' }
    $vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (!$vs) { throw '请安装 Visual Studio 2022 或 Build Tools，并选中 x64 C++ 工具与 Windows SDK。' }
    $vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'
    if (!(Test-Path -LiteralPath $vcvars)) { throw '请安装 MSVC x64 工具。' }

    $outDir = Join-Path $root ('bin\rcg-sdk\' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    $childEnv = @{
        RCG_SDK_ROOT = $root
        RCG_SDK_VCVARS = $vcvars
        VSCMD_SKIP_SENDTELEMETRY = '1'
        TMP = $outDir
        TEMP = $outDir
    }
    if ($stream) { $childEnv.RCG_SDK_VERIFIED_DLL = $dll.FullName }
    foreach ($entry in $childEnv.GetEnumerator()) {
        $saved[$entry.Key] = [Environment]::GetEnvironmentVariable($entry.Key, 'Process')
        [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value, 'Process')
    }
    $build = @'
@echo off
setlocal DisableDelayedExpansion
call "%RCG_SDK_VCVARS%" >nul || exit /b 1
cl /nologo /std:c++17 /utf-8 /EHsc /O2 /MT /W4 "%RCG_SDK_ROOT%\examples\RcgWindow.cpp" /Fe:RcgWindow.exe /link user32.lib gdi32.lib ole32.lib runtimeobject.lib
exit /b %errorlevel%
'@
    Set-Content -LiteralPath (Join-Path $outDir 'build.cmd') -Value $build -Encoding Ascii
    Push-Location -LiteralPath $outDir
    try {
        & $env:ComSpec /d /c build.cmd
        if ($LASTEXITCODE -ne 0) { throw '无法构建 x64 C++ 示例。' }
        $example = Join-Path $outDir 'RcgWindow.exe'
        if ($PSCmdlet.ParameterSetName -eq 'BuildOnly') {
            Write-Host "已构建 x64 示例：$example"
            return
        }
        $start = New-Object Diagnostics.ProcessStartInfo
        if ($CurrentDesktop) {
            $start.FileName = $example
            $start.ArgumentList.Add('--current-desktop')
        } else {
            $csc = Join-Path $vs 'MSBuild\Current\Bin\Roslyn\csc.exe'
            $launcher = Join-Path $root 'tests\PrivateRun.cs'
            if (!(Test-Path -LiteralPath $csc) -or !(Test-Path -LiteralPath $launcher)) {
                throw '隔离桌面模式需要 Roslyn 编译器和 tests/PrivateRun.cs。'
            }
            & $csc /nologo /platform:x64 /target:exe /out:PrivateRun.exe $launcher
            if ($LASTEXITCODE -ne 0) { throw '无法构建隔离桌面启动器 PrivateRun。' }
            $start.FileName = Join-Path $outDir 'PrivateRun.exe'
            $start.ArgumentList.Add($example)
            if ($PSCmdlet.ParameterSetName -eq 'Offline') { $start.ArgumentList.Add('--offline') }
        }
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.StandardOutputEncoding = [Text.Encoding]::UTF8
        $start.StandardErrorEncoding = [Text.Encoding]::UTF8
        $process = [Diagnostics.Process]::Start($start)
        try {
            $stdout = $process.StandardOutput.ReadToEndAsync()
            $stderr = $process.StandardError.ReadToEndAsync()
            if (!$process.WaitForExit(30000)) {
                $process.Kill()
                $process.WaitForExit()
                throw 'RCG 示例超时，已结束本次测试。'
            }
            if ($stdout.Result) { Write-Host ($stdout.Result.TrimEnd()) }
            if ($stderr.Result) { Write-Host ($stderr.Result.TrimEnd()) }
            if ($process.ExitCode -ne 0) { throw "RCG 示例检查失败，退出码 $($process.ExitCode)。" }
        } finally {
            $process.Dispose()
        }
    } finally {
        Pop-Location
    }
} finally {
    foreach ($name in $saved.Keys) {
        [Environment]::SetEnvironmentVariable($name, $saved[$name], 'Process')
    }
    if ($stream) { $stream.Dispose() }
}

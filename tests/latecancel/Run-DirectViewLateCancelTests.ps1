[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$SourceDirectory,
    [string]$CompilerPath
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$source = Get-Item -LiteralPath (Join-Path $SourceDirectory 'DirectView.cs')
if ($source.PSIsContainer) { throw 'DirectView.cs must be a file.' }

if (!$CompilerPath) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    if (Test-Path -LiteralPath $vswhere -PathType Leaf) {
        $CompilerPath = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild `
            -find 'MSBuild\Current\Bin\Roslyn\csc.exe' | Select-Object -First 1
    }
}
if (!$CompilerPath -or !(Test-Path -LiteralPath $CompilerPath -PathType Leaf)) {
    throw 'Install Visual Studio Build Tools with MSBuild or pass -CompilerPath to Roslyn csc.exe.'
}
$compiler = (Resolve-Path -LiteralPath $CompilerPath).ProviderPath

$root = (Resolve-Path -LiteralPath $PSScriptRoot).ProviderPath
$build = New-Item -ItemType Directory -Path (Join-Path $root ('test-build-' + [guid]::NewGuid().ToString('N')))
$executable = Join-Path $build.FullName 'DirectViewLateCancelTests.exe'
$oldTemp = $env:TEMP
$oldTmp = $env:TMP
Push-Location -LiteralPath $build.FullName
try {
    $env:TEMP = $build.FullName
    $env:TMP = $build.FullName
    & $compiler /nologo /noconfig /deterministic+ /platform:x64 /langversion:latest `
        /optimize+ /codepage:65001 /r:System.dll /target:exe "/out:$executable" $source.FullName `
        (Join-Path $source.DirectoryName 'GraphicsBridge.cs') (Join-Path $source.DirectoryName 'CaptureLifetime.cs') `
        (Join-Path $root 'DirectViewTestDoubles.cs') (Join-Path $root 'DirectViewLateCancelTests.cs')
    if ($LASTEXITCODE -ne 0) { throw "DirectView test compilation failed (exit $LASTEXITCODE)." }

    & $executable
    if ($LASTEXITCODE -ne 0) { throw "DirectView regression failed (exit $LASTEXITCODE)." }
} finally {
    Pop-Location
    $env:TEMP = $oldTemp
    $env:TMP = $oldTmp
    $resolved = Get-Item -LiteralPath $build.FullName
    if ($resolved.Parent.FullName -ne $root -or ($resolved.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Refusing to clean up a build directory outside the test directory.'
    }
    Remove-Item -LiteralPath $resolved.FullName -Recurse -Force
}

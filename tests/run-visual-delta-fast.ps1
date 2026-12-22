[CmdletBinding()]
param(
    [string]$Baseline = (Join-Path $PSScriptRoot 'VisualDelta.reference.txt'),
    [ValidateRange(20, 401)][int]$Pairs = 61,
    [switch]$ChecksOnly
)

$ErrorActionPreference = 'Stop'
$baselinePath = (Resolve-Path -LiteralPath $Baseline).Path
$root = Split-Path -Parent $PSScriptRoot
$originalTemp = $env:TEMP
$originalTmp = $env:TMP
Push-Location -LiteralPath $root
try {
    $build = New-Item -ItemType Directory -Force -Path 'bin/deltafast'
    $tempDir = New-Item -ItemType Directory -Force -Path (Join-Path $build.FullName 'tmp')
    $env:TEMP = $tempDir.FullName
    $env:TMP = $tempDir.FullName
    if ([IO.Path]::GetExtension($baselinePath) -ieq '.zip') {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $archive = [IO.Compression.ZipFile]::OpenRead($baselinePath)
        try {
            $entry = $archive.GetEntry('VisualDelta.cs')
            if ($null -eq $entry) { throw '对照压缩包的根目录须包含 VisualDelta.cs。' }
            $reader = [IO.StreamReader]::new($entry.Open())
            try { $source = $reader.ReadToEnd() }
            finally { $reader.Dispose() }
        }
        finally { $archive.Dispose() }
    }
    else {
        $source = [IO.File]::ReadAllText($baselinePath)
    }
    $classDeclaration = '\binternal static class VisualDelta\b'
    if ([regex]::Matches($source, $classDeclaration).Count -ne 1) {
        throw '对照源码须有且仅有一个 internal static class VisualDelta 声明。'
    }
    $renamed = [regex]::Replace($source, $classDeclaration, 'internal static class VisualDeltaOriginal')
    $baselineForBuild = Join-Path $build.FullName 'VisualDeltaOriginal.cs'
    [IO.File]::WriteAllText($baselineForBuild, $renamed, [Text.UTF8Encoding]::new($false))

    & .\build.ps1 -ManagedOnly -OutDir $build.FullName -TestMain VisualDeltaChecks -TestSources tests/VisualDeltaChecks.cs
    & (Join-Path $build.FullName 'VisualDeltaChecks.exe')
    if ($LASTEXITCODE -ne 0) { throw 'VisualDeltaChecks 测试失败。' }

    $testSources = @('tests/VisualDeltaFastChecks.cs', $baselineForBuild)
    & .\build.ps1 -ManagedOnly -OutDir $build.FullName -TestMain VisualDeltaFastChecks -TestSources $testSources
    $arguments = @()
    if (!$ChecksOnly) { $arguments = @($build.FullName, $Pairs) }
    & (Join-Path $build.FullName 'VisualDeltaFastChecks.exe') @arguments
    if ($LASTEXITCODE -ne 0) { throw 'VisualDeltaFastChecks 测试失败。' }
}
finally {
    Pop-Location
    $env:TEMP = $originalTemp
    $env:TMP = $originalTmp
}

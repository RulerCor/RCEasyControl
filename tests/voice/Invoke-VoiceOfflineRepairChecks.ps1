[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SourceRoot,
    [string]$RuntimeArchive,
    [string]$ModelArchive,
    [switch]$CompileOnly
)

$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath $SourceRoot).ProviderPath
if (!$CompileOnly) {
    if (!$RuntimeArchive -or !$ModelArchive) {
        throw 'Specify both -RuntimeArchive and -ModelArchive to run the offline checks.'
    }
    $runtime = (Get-Item -LiteralPath $RuntimeArchive).FullName
    $model = (Get-Item -LiteralPath $ModelArchive).FullName
}

. (Join-Path $source 'setup/compiler.ps1')
$compiler = Get-SetupCompiler
$buildName = 'out-' + [guid]::NewGuid().ToString('N').Substring(0, 12)
$build = (New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot $buildName)).FullName
$exe = Join-Path $build 'VoiceOfflineRepairChecks.exe'
$files = @(
    (Join-Path $source 'VoicePack.cs')
    (Join-Path $source 'VoiceSources.cs')
    (Join-Path $source 'UpdateFeed.cs')
    (Join-Path $PSScriptRoot 'VoiceOfflineRepairChecks.cs')
)

& $compiler /nologo /deterministic+ /platform:x64 /langversion:latest /optimize+ /codepage:65001 `
    /target:exe /main:VoiceOfflineRepairChecks "/out:$exe" `
    /r:System.IO.Compression.dll /r:System.Net.Http.dll @files
if ($LASTEXITCODE -ne 0) { throw "Offline checks compilation failed ($LASTEXITCODE)." }
Write-Host "Built $exe"

if (!$CompileOnly) {
    & $exe $runtime $model
    if ($LASTEXITCODE -ne 0) { throw "Offline repair checks failed ($LASTEXITCODE)." }
}

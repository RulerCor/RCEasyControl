[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Pack,
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_-]{0,39}$')][string]$RunName,
    [ValidateRange(1, 6)][int]$Pairs = 4,
    [switch]$IncludeThree
)

$ErrorActionPreference = 'Stop'
$packDirectory = Get-Item -LiteralPath $Pack
if (!$packDirectory.PSIsContainer) { throw '请传入已解包的增强语音目录。' }
$project = Split-Path -Parent $PSScriptRoot
$output = Join-Path $project "threadvoice-results\$RunName"
$build = Join-Path $output 'build'
$scratch = Join-Path $output 'tmp'
if (Test-Path -LiteralPath $output) { throw '同名测量目录已存在，请换用新的 RunName。' }
$null = New-Item -ItemType Directory -Force -Path $build, $scratch

$priorTemp = $env:TEMP
$priorTmp = $env:TMP
$priorVc = $env:RC_VC_HOME
Push-Location -LiteralPath $project
try {
    $env:TEMP = $scratch
    $env:TMP = $scratch
    & .\build.ps1 -ManagedOnly -OutDir $build -TestMain ThreadVoiceChecks -TestSources @(
        'tests/ThreadVoiceChecks.cs', 'tests/VoiceLatency.cs', 'tests/VoiceChecks.cs'
    )
    $profiles = if ($IncludeThree) { '1,2,3' } else { '1,2' }
    & (Join-Path $build 'ThreadVoiceChecks.exe') $packDirectory.FullName $output $Pairs $profiles
    if ($LASTEXITCODE) { throw "线程测量退出码 $LASTEXITCODE。" }
}
finally {
    Pop-Location
    $env:TEMP = $priorTemp
    $env:TMP = $priorTmp
    $env:RC_VC_HOME = $priorVc
}

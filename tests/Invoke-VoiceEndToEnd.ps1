[CmdletBinding()]
param([string]$CapturePath)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$bin = Join-Path $root 'bin/voice-e2e'
$scratch = Join-Path $bin 'temp'
$null = New-Item -ItemType Directory -Path $bin, $scratch -Force
if ($CapturePath) { $CapturePath = (Resolve-Path -LiteralPath $CapturePath).Path }
$priorTemp = $env:TEMP
$priorTmp = $env:TMP
$env:TEMP = $scratch
$env:TMP = $scratch
Push-Location -LiteralPath $root
try {
    if ($CapturePath) {
        Copy-Item -LiteralPath $CapturePath -Destination (Join-Path $bin 'RCEasyControl.Capture.dll')
    }
    $runner = Join-Path $bin 'PrivateRun.exe'
    $runnerSource = Join-Path $root 'tests\PrivateRun.cs'
    & "$env:windir/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /platform:x64 "/out:$runner" $runnerSource
    if ($LASTEXITCODE) { throw '隔离桌面启动器编译失败。' }
    $sources = @('tests/VoiceEndToEndChecks.cs', 'tests/DictationChecks.cs')
    & .\build.ps1 -ManagedOnly -OutDir $bin -TestMain VoiceEndToEndChecks -TestSources $sources
    & $runner (Join-Path $bin 'VoiceEndToEndChecks.exe')
    if ($LASTEXITCODE) { throw "语音端到端基准失败（退出码 $LASTEXITCODE），请查看本轮 CSV。" }
}
finally {
    Pop-Location
    $env:TEMP = $priorTemp
    $env:TMP = $priorTmp
}

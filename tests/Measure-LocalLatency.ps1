#Requires -Version 5.1
[CmdletBinding()]
param(
    [ValidateRange(1,200)][int]$Rounds = 50,
    [ValidateRange(1,100)][int]$FeedbackRounds = 30,
    [switch]$WindowCapture,
    [ValidatePattern('^[a-zA-Z0-9_-]{1,32}$')][string]$Run = [guid]::NewGuid().ToString('N').Substring(0,10)
)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$folder = Join-Path $project ("bin/latency-" + $Run)
$beforeTemp = $env:TEMP
$beforeTmp = $env:TMP
$beforeRoot = $env:RC_VC_HOME
function Assert-LatencyExit([string]$Stage) {
    if ($LASTEXITCODE -ne 0) { throw "$Stage returned $LASTEXITCODE. See $folder" }
}
Push-Location -LiteralPath $project
try {
    if (!(Test-Path -LiteralPath 'bin/RCEasyControl.Capture.dll')) { throw 'Run build.ps1 first.' }
    if (Test-Path -LiteralPath $folder) { throw 'Choose an unused run name.' }
    $null = New-Item -ItemType Directory -Path $folder
    $env:TEMP = $env:TMP = (New-Item -ItemType Directory -Path (Join-Path $folder 'tmp')).FullName
    foreach ($entry in 'PrivateRun', 'LocalBench', 'LatencyChecks', 'ReactionBench') {
        $sources = @("tests/$entry.cs")
        if ($entry -eq 'LocalBench') {
            $sources += 'tests/LocalBenchDisplay.cs', 'tests/LocalBenchFixture.cs', 'tests/LocalBenchUia.cs'
        }
        & ./build.ps1 -ManagedOnly -TestMain $entry -TestSources $sources -OutDir $folder
    }
    Copy-Item -LiteralPath 'bin/RCEasyControl.Capture.dll' -Destination $folder
    if (Test-Path -LiteralPath 'bin/RCEasyControl.Graphics.dll') {
        Copy-Item -LiteralPath 'bin/RCEasyControl.Graphics.dll' -Destination $folder
    }
    $launch = Join-Path $folder 'PrivateRun.exe'
    $local = Join-Path $folder 'LocalBench.exe'
    $react = Join-Path $folder 'ReactionBench.exe'
    & $local display $folder
    Assert-LatencyExit 'Display settings'
    & $launch $local "immediate $Rounds ."
    Assert-LatencyExit 'Write and read'
    & $launch $local "feedback $FeedbackRounds ."
    Assert-LatencyExit 'Result notification'
    & $launch $react "labels $Rounds 4"
    Assert-LatencyExit 'Prompt in a control'
    if ($WindowCapture) {
        # The child creates its own nonactivating test surface on the input desktop.
        & $react pixels-input $Rounds 4
        Assert-LatencyExit 'Prompt in an image'
    }
    $original = [Console]::OutputEncoding
    try {
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        $rows = & $launch (Join-Path $folder 'LatencyChecks.exe') "$Rounds"
        Assert-LatencyExit 'Control validation'
        if ($rows.Count -ne 1 + $Rounds * 10) { throw 'Incomplete control measurements.' }
        [IO.File]::WriteAllLines((Join-Path $folder 'controls.csv'), [string[]]$rows, [Text.UTF8Encoding]::new($true))
    } finally { [Console]::OutputEncoding = $original }
    Get-ChildItem -LiteralPath $folder -Filter '*.csv' | Select-Object Name,Length
    Write-Output $folder
} finally {
    Pop-Location
    $env:TEMP = $beforeTemp
    $env:TMP = $beforeTmp
    $env:RC_VC_HOME = $beforeRoot
}

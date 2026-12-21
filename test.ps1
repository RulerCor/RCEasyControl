[CmdletBinding()]
param(
    [switch]$ManagedOnly,
    [switch]$Codex,
    [switch]$Installer,
    [switch]$Benchmark,
    [string]$SpeechPack,
    [string[]]$Only
)

$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$bin = (New-Item -ItemType Directory -Force -Path 'bin').FullName
$scratch = (New-Item -ItemType Directory -Force -Path (Join-Path $bin ('qa-' + [guid]::NewGuid().ToString('N').Substring(0,12)))).FullName
$failed = [Collections.Generic.List[string]]::new()
$passed = [Collections.Generic.List[string]]::new()
function Invoke-CheckGroup([string]$Name, [scriptblock]$Block) {
    if ($Only -and $Name -notin $Only) { return }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    Write-Host "====== $Name ======" -ForegroundColor Cyan
    try {
        $global:LASTEXITCODE = 0
        & $Block
        if ($LASTEXITCODE -ne 0) { throw "$Name returned $LASTEXITCODE" }
        $passed.Add($Name)
        Write-Host ("OK {0} ({1:n2} s)" -f $Name,$timer.Elapsed.TotalSeconds) -ForegroundColor Green
    } catch {
        $failed.Add($Name)
        Write-Host ("FAILED {0} | {1}" -f $Name,$_.Exception.Message) -ForegroundColor Red
    }
}
function Build-Check([string]$Name) {
    $sources = @("tests/$Name.cs")
    if ($Name -in 'SpeechBench','StreamingChecks') { $sources += 'tests/VoiceChecks.cs' }
    if ($Name -in 'WorkspaceChecks','WorkflowChecks','CodexPanelChecks') { $sources += 'tests/DictationChecks.cs' }
    & .\build.ps1 -ManagedOnly -TestMain $Name -TestSources $sources -OutDir $scratch
    Copy-Item -LiteralPath (Join-Path $bin 'RCEasyControl.Capture.dll') -Destination $scratch -Force
    $plugin = Join-Path $bin 'RCEasyControl.Graphics.dll'
    if (Test-Path -LiteralPath $plugin) { Copy-Item -LiteralPath $plugin -Destination $scratch -Force }
}
& .\build.ps1 -ManagedOnly:$ManagedOnly
foreach ($name in 'PlannerChecks','StorageChecks','VoiceChecks','VoicePackChecks','VoiceSourcesChecks','SapiCommandsChecks','SpokenChecks','DictationChecks','CodexPanelChecks','WorkspaceChecks','WorkflowChecks','OcrChecks','DesktopChecks','PointerChecks','RunbookChecks','GrantChecks','RangeChecks','RadioChecks','ParallelChecks','BackgroundChecks','CapturePolicyChecks','GraphicsChecks') {
    Invoke-CheckGroup $name {
        Build-Check $name
        $exe = Join-Path $scratch "$name.exe"
        if ($name -in 'RunbookChecks','StorageChecks') { & $exe --store-root $scratch }
        elseif ($name -in 'RangeChecks','RadioChecks','WorkflowChecks') {
            Build-Check 'PrivateRun'
            & (Join-Path $scratch 'PrivateRun.exe') $exe
        }
        elseif ($name -eq 'BackgroundChecks') { & $exe --require-capture }
        elseif ($name -in 'GrantChecks','DictationChecks','CodexPanelChecks','WorkspaceChecks') { & $exe $scratch }
        else { & $exe }
    }
}
Invoke-CheckGroup 'TargetSignalsChecks' {
    Build-Check 'TargetSignalsChecks'
    Build-Check 'PrivateRun'
    & (Join-Path $scratch 'PrivateRun.exe') (Join-Path $scratch 'TargetSignalsChecks.exe')
}
if ($SpeechPack) {
    Invoke-CheckGroup 'StreamingChecks' {
        Build-Check 'StreamingChecks'
        & (Join-Path $scratch 'StreamingChecks.exe') (Resolve-Path -LiteralPath $SpeechPack).Path
    }
}
Invoke-CheckGroup 'MCP' {
    Build-Check 'McpHarness'
    Build-Check 'DeltaChecks'
    $delta = Join-Path $scratch 'DeltaChecks.exe'
    & node tests/mcp-checks.cjs (Join-Path $scratch 'McpHarness.exe') --ocr --require-batch "--delta-exe=$delta"
}
Invoke-CheckGroup 'Integration' {
    Build-Check 'Integration'
    & node tests/run.cjs (Join-Path $scratch 'Integration.exe') --watch --scratch $scratch
    if ($LASTEXITCODE) { throw 'Private desktop integration failed' }
    & node tests/run.cjs (Join-Path $scratch 'Integration.exe') --require-capture --watch --scratch $scratch
}
if ($Codex) {
    Invoke-CheckGroup 'CodexLinkChecks' {
        Build-Check 'CodexLinkChecks'
        & (Join-Path $scratch 'CodexLinkChecks.exe')
    }
    Invoke-CheckGroup 'Codex' { & node tests/codex.cjs --exe (Join-Path $bin 'RCEasyControl.exe') --require-batch }
    Invoke-CheckGroup 'Connect' { & .\tests\connect-checks.ps1 }
}
if ($Installer) {
    Invoke-CheckGroup 'Setup' { & .\setup\test.ps1 -Payload $bin -WorkDirectory $bin }
}
if ($Benchmark) {
    Invoke-CheckGroup 'SpeechBench' {
        Build-Check 'SpeechBench'
        & (Join-Path $scratch 'SpeechBench.exe')
    }
    Invoke-CheckGroup 'Benchmark' {
        Build-Check 'DesktopChecks'
        & (Join-Path $scratch 'DesktopChecks.exe') --benchmark
    }
}
Write-Host "$($passed.Count) groups passed, $($failed.Count) failed."
if ($failed.Count -gt 0) { throw ('Failed groups: ' + ($failed -join ', ')) }
if ($passed.Count -eq 0) { throw 'No test group selected.' }

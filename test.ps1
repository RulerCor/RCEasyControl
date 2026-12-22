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
    if ($Name -eq 'VoiceRepairChecks') { $sources += 'tests/VoicePackChecks.cs' }
    if ($name -eq 'SpeechAimChecks') { $sources += 'tests/CaptureLifetimeChecks.cs' }
    if ($Name -in 'VisionChecks','WatchBoxChecks') { $sources += 'tests/GraphicsChecks.cs' }
    if ($Name -eq 'LivePanelChecks') { $sources += 'tests/LiveCalloutChecks.cs' }
    if ($Name -eq 'LivePicturesChecks') { $sources += @('tests/LivePicturesWindow.cs','tests/RealtimeChecks.cs') }
    if ($Name -eq 'VoiceWarmthChecks') { $sources += @('tests/StreamingChecks.cs','tests/VoiceChecks.cs') }
    if ($Name -in 'LiveSessionChecks','LivePanelChecks','LivePictureFollowChecks','LessonChannelChecks','LessonPanelChecks') { $sources += 'tests/RealtimeChecks.cs' }
    if ($Name -in 'SpeechBench','StreamingChecks') { $sources += 'tests/VoiceChecks.cs' }
    if ($Name -in 'WorkspaceChecks','WorkflowChecks','CodexPanelChecks','SpeechChoiceChecks','WordReviewChecks') { $sources += 'tests/DictationChecks.cs' }
    & .\build.ps1 -ManagedOnly -TestMain $Name -TestSources $sources -OutDir $scratch
    Copy-Item -LiteralPath (Join-Path $bin 'RCEasyControl.Capture.dll') -Destination $scratch -Force
    $plugin = Join-Path $bin 'RCEasyControl.Graphics.dll'
    if (Test-Path -LiteralPath $plugin) { Copy-Item -LiteralPath $plugin -Destination $scratch -Force }
}
& .\build.ps1 -ManagedOnly:$ManagedOnly
foreach ($name in 'InstalledAppChecks','TaskbarButtonChecks','ForegroundTurnChecks','VoiceMemoryChecks','ParallelRequestChecks','AppRequestChecks','TraceBookChecks','SpeechRouteChecks','IdleVoiceChecks','SpeechIntakeChecks','SpokenNameChecks','SpeechTurnChecks','SpeechTransportChecks','VoiceTapChecks','SpeechBarStateChecks','GeminiSpeechProtocolChecks','OpenAiSpeechProtocolChecks','FrameContractChecks','JpegMemoryChecks','LiveQueueChecks','PlannerChecks','ModelCatalogChecks','ProviderProxyChecks','RealtimeProxyChecks','UpdateFeedChecks','StorageChecks','VoiceChecks','VoicePackChecks','VoiceRepairChecks','VoiceSourcesChecks','SapiCommandsChecks','SpokenChecks','DictationChecks','CodexPanelChecks','WorkspaceChecks','WorkflowChecks','OcrChecks','DesktopChecks','PointerChecks','RunbookChecks','GrantChecks','RangeChecks','RadioChecks','ParallelChecks','BackgroundChecks','CapturePolicyChecks','GraphicsChecks','VisionChecks','NarratorChecks','JournalChecks','VisualDeltaChecks','LeaseChecks','KeyChecks','GuideChecks','GuideMotionChecks','AuxVisualChecks','SharingPanelChecks','ContextHintChecks','GlassBackdropChecks','AcrylicCompanionChecks','LocalGuideChecks','TrayChecks','ProfileChecks','LeadChecks','LiveMicChecks','RealtimeChecks','LiveSessionChecks','ConnectPanelChecks','LatencyChecks','LivePanelChecks','CompanionChecks','LivePictureFollowChecks','GuidePanelChecks','ContextSpeechChecks','SpeechChoiceChecks','McpManualChecks','CompanionContextChecks','AutoFlowChecks','SpeechCorpusChecks','LivePicturesChecks','CompactRawChecks','LessonChannelChecks','SpeechDisambiguationChecks','LessonPanelChecks','WatchBoxChecks','WordReviewChecks','ExpansionPanelChecks','BranchPairChecks','VisualPointerChecks','SpeechAimChecks','FollowPointChecks','FollowSwitchChecks') {
    Invoke-CheckGroup $name {
        Build-Check $name
        $exe = Join-Path $scratch "$name.exe"
        if ($name -in 'RunbookChecks','StorageChecks') { & $exe --store-root $scratch }
        elseif ($name -in 'SpeechBarStateChecks','ModelCatalogChecks','UpdateFeedChecks','LiveQueueChecks','RangeChecks','RadioChecks','WorkflowChecks','LeaseChecks','KeyChecks','GuideChecks','GuideMotionChecks','AuxVisualChecks','SharingPanelChecks','ContextHintChecks','GlassBackdropChecks','AcrylicCompanionChecks','ConnectPanelChecks','LatencyChecks','LivePanelChecks','CompanionChecks','GuidePanelChecks','CompanionContextChecks','AutoFlowChecks','LessonPanelChecks','ExpansionPanelChecks','BranchPairChecks','VisualPointerChecks','SpeechAimChecks','FollowPointChecks','FollowSwitchChecks') {
            Build-Check 'PrivateRun'
            & (Join-Path $scratch 'PrivateRun.exe') $exe
        }
        elseif ($name -in 'LivePicturesChecks','WatchBoxChecks') { & $exe --input-desktop }
        elseif ($name -eq 'JpegMemoryChecks') { & $exe --checks-only }
        elseif ($name -eq 'CompactRawChecks') { & $exe pixels }
        elseif ($name -eq 'SpeechCorpusChecks') { & $exe --verify }
        elseif ($name -eq 'McpManualChecks') {
            Build-Check 'PrivateRun'
            & (Join-Path $scratch 'PrivateRun.exe') $exe ('"' + (Resolve-Path -LiteralPath docs/mcp.md).Path + '"')
        }
        elseif ($name -in 'SpeechChoiceChecks','WordReviewChecks') {
            Build-Check 'PrivateRun'
            & (Join-Path $scratch 'PrivateRun.exe') $exe ('"' + $scratch + '"')
        }
        elseif ($name -in 'TaskbarButtonChecks','ForegroundTurnChecks') {
            & $exe
            if ($LASTEXITCODE) { throw "$name failed" }
            Build-Check 'PrivateRun'
            & (Join-Path $scratch 'PrivateRun.exe') $exe --desktop
        }
        elseif ($name -eq 'LiveSessionChecks') {
            & $exe
            if($LASTEXITCODE){throw 'Live loopback regression failed'}
            Build-Check 'PrivateRun'
            & (Join-Path $scratch 'PrivateRun.exe') $exe --desktop
        }
        elseif ($name -eq 'BackgroundChecks') { & $exe --require-capture }
        elseif ($name -in 'GrantChecks','DictationChecks','CodexPanelChecks','WorkspaceChecks') { & $exe $scratch }
        else { & $exe }
    }
}
foreach ($name in 'MinimizedTargetChecks','NavigationChecks','ConsumerChecks','ListeningChecks','UpdateUiChecks','TargetResolverChecks','AdaptiveChecks','DirectRequestChecks','AdaptiveFlowChecks','MixedWindowChecks') {
    Invoke-CheckGroup $name {
        $managed = Join-Path $scratch $name
        $inputs = @("tests/$name.cs")
        if ($name -in 'AdaptiveFlowChecks','MixedWindowChecks') { $inputs += 'tests/CaptureLifetimeChecks.cs' }
        & .\build.ps1 -ManagedOnly -TestMain $name -TestSources $inputs -OutDir $managed
        & .\build.ps1 -ManagedOnly -TestMain PrivateRun -TestSources 'tests/PrivateRun.cs' -OutDir $managed
        & (Join-Path $managed 'PrivateRun.exe') (Join-Path $managed "$name.exe")
        if ($name -eq 'ListeningChecks' -and $LASTEXITCODE -eq 0) {
            foreach ($mode in '--parallel-input', '--parallel-stop') {
                & (Join-Path $managed 'PrivateRun.exe') (Join-Path $managed "$name.exe") $mode
                if ($LASTEXITCODE -ne 0) { throw "ListeningChecks $mode failed with $LASTEXITCODE" }
            }
        }
    }
}
Invoke-CheckGroup 'FollowWpfSwitchChecks' {
    Build-Check 'FollowPointChecks'
    Build-Check 'PrivateRun'
    & (Join-Path $scratch 'PrivateRun.exe') (Join-Path $scratch 'FollowPointChecks.exe') --wpf
}
Invoke-CheckGroup 'XprocToggleChecks' {
    Build-Check 'XprocToggleChecks'
    Build-Check 'PrivateRun'
    & (Join-Path $scratch 'PrivateRun.exe') (Join-Path $scratch 'XprocToggleChecks.exe')
}
Invoke-CheckGroup 'PrivacyPerfChecks' {
    Build-Check 'PrivateRun'
    Build-Check 'PrivacyPerfChecks'
    & (Join-Path $scratch 'PrivateRun.exe') (Join-Path $scratch 'PrivacyPerfChecks.exe') 'production 120'
}
Invoke-CheckGroup 'FormPrivacyChecks' {
    $plain = Join-Path $scratch 'controls-only'
    & .\build.ps1 -ManagedOnly -TestMain FormPrivacyChecks -TestSources tests/FormPrivacyChecks.cs -OutDir $plain
    Build-Check 'PrivateRun'
    & (Join-Path $scratch 'PrivateRun.exe') (Join-Path $plain 'FormPrivacyChecks.exe')
}
Invoke-CheckGroup 'PickedSurfaceChecks' {
    $checks = Join-Path $scratch 'picked-surface'
    $prior = $env:CL
    try {
        $env:CL = "$prior /DRCE_PICKED_CHECKS=1".Trim()
        & .\build.ps1 -OutDir $checks -TestMain PickedSurfaceChecks -TestSources tests/PickedSurfaceChecks.cs
        & (Join-Path $checks 'PickedSurfaceChecks.exe')
    } finally { $env:CL = $prior }
}
Invoke-CheckGroup 'CaptureLifetimeChecks' {
    $offline = Join-Path $scratch 'capture-lifetime'
    & .\build.ps1 -ManagedOnly -TestMain CaptureLifetimeChecks -TestSources tests/CaptureLifetimeChecks.cs -OutDir $offline
    & .\build.ps1 -ManagedOnly -TestMain PrivateRun -TestSources tests/PrivateRun.cs -OutDir $scratch
    & (Join-Path $scratch 'PrivateRun.exe') (Join-Path $offline 'CaptureLifetimeChecks.exe')
}
Invoke-CheckGroup 'CaptureStressLifeChecks' {
    $offline = Join-Path $scratch 'capture-stress-life'
    & .\build.ps1 -ManagedOnly -TestMain CaptureStressLifeChecks -TestSources @('tests/CaptureStressLifeChecks.cs', 'tests/CaptureLifetimeChecks.cs') -OutDir $offline
    & .\build.ps1 -ManagedOnly -TestMain PrivateRun -TestSources tests/PrivateRun.cs -OutDir $scratch
    foreach ($mode in 'offline', '--watch', '--read', '--close', '--idle') {
        & (Join-Path $scratch 'PrivateRun.exe') (Join-Path $offline 'CaptureStressLifeChecks.exe') $mode
        if ($LASTEXITCODE -ne 0) { throw "CaptureStressLifeChecks $mode returned $LASTEXITCODE" }
    }
}
Invoke-CheckGroup 'VoiceFlowChecks' {
    Build-Check 'VoiceFlowChecks'
    if($SpeechPack){ & (Join-Path $scratch 'VoiceFlowChecks.exe') (Resolve-Path -LiteralPath $SpeechPack).Path }
    else { & (Join-Path $scratch 'VoiceFlowChecks.exe') }
}
Invoke-CheckGroup 'TargetSignalsChecks' {
    Build-Check 'TargetSignalsChecks'
    Build-Check 'PrivateRun'
    & (Join-Path $scratch 'PrivateRun.exe') (Join-Path $scratch 'TargetSignalsChecks.exe')
}
if ($SpeechPack) {
    Invoke-CheckGroup 'VoiceWarmthChecks' {
        Build-Check 'VoiceWarmthChecks'
        Build-Check 'PrivateRun'
        $testFolders = '"{0}" "{1}"' -f (Resolve-Path -LiteralPath $SpeechPack).Path, $scratch
        & (Join-Path $scratch 'PrivateRun.exe') (Join-Path $scratch 'VoiceWarmthChecks.exe') $testFolders
    }
    Invoke-CheckGroup 'StreamingChecks' {
        Build-Check 'StreamingChecks'
        & (Join-Path $scratch 'StreamingChecks.exe') (Resolve-Path -LiteralPath $SpeechPack).Path
    }
}
Invoke-CheckGroup 'MCP' {
    Build-Check 'McpHarness'
    Build-Check 'DeltaChecks'
    Build-Check 'McpPictureChecks'
    $delta = Join-Path $scratch 'DeltaChecks.exe'
    $image = Join-Path $scratch 'McpPictureChecks.exe'
    & $image --codec
    if ($LASTEXITCODE) { throw 'Image encoding test failed' }
    & node tests/mcp-checks.cjs (Join-Path $scratch 'McpHarness.exe') --ocr --require-batch "--delta-exe=$delta" "--image-exe=$image" --image-edge
}
Invoke-CheckGroup 'DirectViewLateCancel' {
    & ./tests/latecancel/Run-DirectViewLateCancelTests.ps1 -SourceDirectory $PSScriptRoot
}
Invoke-CheckGroup 'VoiceSettingsChoice' {
    $out = Join-Path $scratch 'voice-choice'
    & ./tests/Build-VoiceSettingsChoiceChecks.ps1 -OutDir $out
    & (Join-Path $out 'PrivateRun.exe') (Join-Path $out 'VoiceSettingsChoiceChecks.exe')
}
Invoke-CheckGroup 'McpDetailOcr' {
    Build-Check 'McpHarness'
    Build-Check 'McpPictureChecks'
    Build-Check 'PrivateRun'
    $image = Join-Path $scratch 'McpPictureChecks.exe'
    $runner = Join-Path $scratch 'PrivateRun.exe'
    # WGC can report a zero-sized surface on an inactive desktop. Only the synthetic
    # image fixture intersects one screen pixel. The controls fixture stays isolated.
    & node tests/mcp-checks.cjs (Join-Path $scratch 'McpHarness.exe') --detail-ocr-only "--image-exe=$image" "--private-run=$runner" --image-edge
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
if ($Only) {
    $missing = @($Only | Where-Object { $_ -notin $passed })
    if ($missing.Count) { throw ('Unknown or disabled test groups: ' + ($missing -join ', ')) }
}
if ($passed.Count -eq 0) { throw 'No test group selected.' }

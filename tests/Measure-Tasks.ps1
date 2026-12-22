[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][ValidateSet('Parallel','Planning','Graphics')][string]$Test,
    [ValidateRange(1,30)][int]$Rounds=20,
    [ValidateRange(1,10)][int]$Batches=1,
    [ValidateRange(1,200)][int]$DelayMs=80,
    [ValidateSet(3,6)][int]$Windows=6,
    [switch]$InputDesktop,
    [ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9_-]{0,32}$')][string]$Name
)
$ErrorActionPreference='Stop'
if ($Test -eq 'Graphics' -and !$InputDesktop) {
    throw 'Graphical measurements require -InputDesktop for the synthetic windows.'
}
if ($Test -ne 'Graphics' -and $InputDesktop) { throw 'Input desktop is only used for graphics.' }
if (!$Name) { $Name=$Test+'-'+[guid]::NewGuid().ToString('N').Substring(0,8) }
$project=Split-Path -Parent $PSScriptRoot
$working=Get-Location
$root=Join-Path $project ('bin/tasks-'+$Name)
$dir=(New-Item -ItemType Directory -Path $root).FullName
$tool=@{Parallel='JobLoad';Planning='ModelTurnChecks';Graphics='MultiGraphicsChecks'}[$Test]
$prior=$env:RC_VC_HOME
try {
    Set-Location -LiteralPath $project
    & .\build.ps1 -ManagedOnly -TestMain $tool -TestSources ("tests/$tool.cs") -OutDir $dir
    $exe=Join-Path $dir "$tool.exe"
    if ($Test -eq 'Graphics') {
        foreach ($module in 'RCEasyControl.Graphics.dll','RCEasyControl.Capture.dll') {
            Copy-Item -LiteralPath (Join-Path $project "bin/$module") -Destination $dir
        }
        # The order is mirrored so each condition is sampled near both ends of a run.
        $order='rcg-preview','standard-preview','standard-exact','rcg-exact',
            'rcg-exact','standard-exact','standard-preview','rcg-preview'
        foreach ($batch in 1..$Batches) {
            foreach ($mode in $order) {
                $backend,$capture=$mode.Split('-')
                & $exe $backend $capture $Windows $Rounds --edge
                if ($LASTEXITCODE) { throw "$mode $Windows windows, batch $batch, exit $LASTEXITCODE" }
            }
        }
    } else {
        & .\build.ps1 -ManagedOnly -TestMain PrivateRun -TestSources tests/PrivateRun.cs -OutDir $dir
        foreach ($batch in 1..$Batches) {
            $folder=(New-Item -ItemType Directory -Path (Join-Path $dir "group-$batch")).FullName
            $child=Join-Path $folder "$tool.exe"
            Copy-Item -LiteralPath $exe -Destination $child
            $options=if ($Test -eq 'Parallel') { "$batch $Rounds" } else { "$Rounds $DelayMs" }
            & (Join-Path $dir 'PrivateRun.exe') $child $options
            if ($LASTEXITCODE) { throw "Isolated $Test batch $batch, exit $LASTEXITCODE" }
            if ($Test -eq 'Parallel') {
                $batchesReport=@(Import-Csv -Encoding UTF8 -LiteralPath (Join-Path $folder 'batches.csv'))
                $tasks=@(Import-Csv -Encoding UTF8 -LiteralPath (Join-Path $folder 'tasks.csv'))
                if ($batchesReport.Count -ne ($Rounds+2)*5 -or $tasks.Count -ne $batchesReport.Count*6) {
                    throw 'Missing tasks'
                }
                if (@($tasks | Where-Object {$_.verified -ne 1 -or $_.approvals -ne 1 -or $_.steps -ne 2}).Count) {
                    throw 'Verification failed'
                }
            } else {
                $samples=@(Import-Csv -Encoding UTF8 -LiteralPath (Join-Path $folder 'samples.csv'))
                if ($samples.Count -ne ($Rounds+3)*3 -or
                    @($samples | Where-Object {$_.readback_ok -ne 1 -or $_.clicks -ne 1 -or $_.observed -ne $_.expected}).Count) {
                    throw 'Model loopback measurement did not match'
                }
            }
            Write-Output "PASS $Test batch $batch"
        }
    }
    Write-Output "Results $dir"
} finally {
    $env:RC_VC_HOME=$prior
    Set-Location -LiteralPath $working.Path
}

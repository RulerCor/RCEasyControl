[CmdletBinding()]
param(
    [ValidateSet('both','windows','enhanced')][string]$Engine = 'both',
    [ValidateRange(-5,5)][int[]]$Rates = @(-2, 0, 2),
    [string]$PackPath = (Join-Path $PSScriptRoot '../bin/speech-pack'),
    [string]$CapturePath = (Join-Path $PSScriptRoot '../bin/RCEasyControl.Capture.dll'),
    [switch]$Smoke
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$run = Join-Path $root ('.scratch/choosevoice-' + [Guid]::NewGuid().ToString('N').Substring(0, 12))
$bin = Join-Path $run 'bin'
$temp = Join-Path $run 'temp'
$engines = if ($Engine -eq 'both') { @('windows', 'enhanced') } else { @($Engine) }
$batches = if ($Smoke) { @('smoke') } else { @('first', 'second') }
$capture = (Resolve-Path -LiteralPath $CapturePath).Path
$pack = if ($engines -contains 'enhanced') { (Resolve-Path -LiteralPath $PackPath).Path }
$null = New-Item -ItemType Directory -Path $bin, $temp -Force
$priorTemp = $env:TEMP
$priorTmp = $env:TMP
$env:TEMP = $temp
$env:TMP = $temp

function Check-Exit([string]$Stage) {
    if ($LASTEXITCODE -ne 0) { throw "$Stage 返回退出码 $LASTEXITCODE。" }
}

function Review-Totals([object[]]$Rows, [string]$Backend, [string]$Rate, [string]$Corpus) {
    $positive = @($Rows | Where-Object { $_.预期控件 -ne '' })
    $negative = @($Rows | Where-Object { $_.预期控件 -eq '' })
    $covered = @($positive | Where-Object { $_.首选草稿正确 -eq '1' -or $_.手动候选正确 -eq '1' }).Count
    [pscustomobject][ordered]@{
        '引擎' = $Backend
        '合成语速' = $Rate
        '语料范围' = $Corpus
        '正例总数' = $positive.Count
        '反例总数' = $negative.Count
        '正例首选文本正确' = @($positive | Where-Object { $_.首选文本正确 -eq '1' }).Count
        '正例无上下文首选绑定正确' = @($positive | Where-Object { $_.无上下文首选绑定正确 -eq '1' }).Count
        '正例首选草稿正确' = @($positive | Where-Object { $_.首选草稿正确 -eq '1' }).Count
        '正例手动候选正确' = @($positive | Where-Object { $_.手动候选正确 -eq '1' }).Count
        '正例仅手动候选正确' = @($positive | Where-Object { $_.仅手动候选正确 -eq '1' }).Count
        '正例正确草稿合计' = $covered
        '反例有手动候选' = @($negative | Where-Object { $_.有手动候选 -eq '1' }).Count
        '首选草稿有意外动作' = @($Rows | Where-Object { $_.首选草稿有意外动作 -eq '1' }).Count
        '手动候选有意外动作' = @($Rows | Where-Object { $_.手动候选有意外动作 -eq '1' }).Count
        '审批或执行' = @($Rows | Where-Object { $_.审批或执行 -eq '1' }).Count
        '试次错误' = @($Rows | Where-Object { $_.错误 -ne '' }).Count
    }
}

Push-Location -LiteralPath $root
try {
    & (Join-Path $root 'build.ps1') -ManagedOnly -OutDir $bin -TestMain ChooseVoiceChecks -TestSources @('tests/ChooseVoiceChecks.cs', 'tests/SpeechCorpusChecks.cs', 'tests/DictationChecks.cs')
    Check-Exit '构建语音测试'
    $runner = Join-Path $bin 'PrivateRun.exe'
    & "$env:windir/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /platform:x64 "/out:$runner" (Join-Path $root 'tests\PrivateRun.cs')
    Check-Exit '构建隔离桌面启动器'
    Copy-Item -LiteralPath $capture -Destination (Join-Path $bin 'RCEasyControl.Capture.dll')
    $exe = Join-Path $bin 'ChooseVoiceChecks.exe'
    $failedRuns = @()
    $records = @(foreach ($rate in ($Rates | Select-Object -Unique)) {
        foreach ($engineName in $engines) {
            foreach ($batch in $batches) {
                $caseName = "$engineName-$rate-$batch"
                $csv = Join-Path $run "$caseName.csv"
                $childArgs = '"{0}" {1} {2} {3} "{4}"' -f $temp, $engineName, $rate, $batch, $csv
                if ($engineName -eq 'enhanced') { $childArgs += ' "{0}"' -f $pack }
                & $runner $exe $childArgs | Out-Host
                if ($LASTEXITCODE -ne 0) { $failedRuns += $caseName }
                if (Test-Path -LiteralPath $csv) { Import-Csv -LiteralPath $csv -Encoding UTF8 }
            }
        }
    })
    $records | Export-Csv -LiteralPath (Join-Path $run 'choosevoice.csv') -NoTypeInformation -Encoding UTF8
    $expectedCases = if ($Smoke) { 5 } else { 28 }
    $groups = @($records | Group-Object 引擎,合成语速)
    $expectedGroups = @($Rates | Select-Object -Unique).Count * $engines.Count
    $incomplete = @(foreach ($group in $groups) {
        if ($group.Count -ne $expectedCases -or @($group.Group.语料 | Select-Object -Unique).Count -ne $expectedCases) {
            $group.Name
        }
    })
    $summary = foreach ($engineGroup in ($records | Group-Object 引擎)) {
        foreach ($rateGroup in ($engineGroup.Group | Group-Object 合成语速)) {
            Review-Totals $rateGroup.Group $engineGroup.Name $rateGroup.Name '全部'
        }
        Review-Totals $engineGroup.Group $engineGroup.Name '全部' '全部'
        Review-Totals @($engineGroup.Group | Where-Object { $_.语料 -eq 'P00' }) $engineGroup.Name '全部' '历史对照'
        Review-Totals @($engineGroup.Group | Where-Object { $_.语料 -notin @('P00', 'P01') }) $engineGroup.Name '全部' '去掉两条已知短指令'
    }
    $summary | Export-Csv -LiteralPath (Join-Path $run 'choosevoice-summary.csv') -NoTypeInformation -Encoding UTF8
    Write-Host ('明细和汇总已写入 .scratch/' + (Split-Path -Leaf $run))
    if ($failedRuns.Count -gt 0 -or $groups.Count -ne $expectedGroups -or $incomplete.Count -gt 0) {
        throw ('有失败或不完整的批次 ' + (($failedRuns + $incomplete | Select-Object -Unique) -join ', '))
    }
}
finally {
    Pop-Location
    $env:TEMP = $priorTemp
    $env:TMP = $priorTmp
}

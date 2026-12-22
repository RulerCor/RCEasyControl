[CmdletBinding()]
param(
    [string[]]$CsvPath = @(),
    [string]$CapturePath = (Join-Path $PSScriptRoot '../bin/RCEasyControl.Capture.dll'),
    [switch]$SkipUi
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$results = Join-Path $root ('bin/disambiguation-' + [guid]::NewGuid().ToString('N').Substring(0, 10))
$bin = Join-Path $results 'bin'
$scratch = Join-Path $results 'scratch'
$null = New-Item -ItemType Directory -Path $bin, $scratch -Force
$inputs = @($CsvPath | ForEach-Object { (Resolve-Path -LiteralPath $_).Path })
$priorTemp = $env:TEMP
$priorTmp = $env:TMP
$env:TEMP = $scratch
$env:TMP = $scratch
$build = Join-Path $root 'build.ps1'

function Test-Exit([string]$Stage) {
    if ($LASTEXITCODE -ne 0) { throw "$Stage 失败（退出码 $LASTEXITCODE）。" }
}

Push-Location -LiteralPath $root
try {
    foreach ($suite in @('ContextSpeechChecks', 'SpeechDisambiguationChecks', 'SpeechCorpusChecks', 'VoiceFlowChecks')) {
        & $build -ManagedOnly -OutDir $bin -TestMain $suite -TestSources "tests/$suite.cs"
        $exe = Join-Path $bin "$suite.exe"
        $suiteArgs = @()
        if ($suite -eq 'SpeechCorpusChecks') { $suiteArgs = @('--verify') }
        if ($suite -eq 'VoiceFlowChecks') { $suiteArgs = @('--fixture-only') }
        & $exe @suiteArgs 2>&1 | Tee-Object -FilePath (Join-Path $results "$suite.txt")
        Test-Exit $suite
    }

    for ($index = 0; $index -lt $inputs.Count; $index++) {
        $records = @(Import-Csv -LiteralPath $inputs[$index] -Encoding UTF8)
        $replay = @(foreach ($row in $records) {
            $alternatives = @($row.备选1, $row.备选2, $row.备选3, $row.备选4, $row.备选5 | Where-Object { $_ -ne '' })
            if ($row.单段证据 -eq '可用' -and $alternatives.Count -ne [int]$row.备选数) {
                throw ('备选列数量不符 ' + $row.语料)
            }
            [ordered]@{
                Engine = $row.引擎; Id = $row.语料; Category = $row.类别; Rate = [int]$row.语速
                Expected = $row.预期改动; Words = $row.朗读文本; Primary = $row.转写首选
                Evidence = $row.单段证据; Alternatives = $alternatives
                Error = $row.错误; BaselineConclusion = $row.结论
            }
        })
        $json = Join-Path $scratch "replay-$index.json"
        ConvertTo-Json -InputObject $replay -Depth 4 -Compress | Set-Content -LiteralPath $json -Encoding UTF8
        & (Join-Path $bin 'SpeechCorpusChecks.exe') --replay-json $json (Join-Path $results "replay-$index.csv") 2>&1 |
            Tee-Object -FilePath (Join-Path $results "replay-$index.txt")
        Test-Exit '离线复盘'
    }

    if (!$SkipUi) {
        Copy-Item -LiteralPath $CapturePath -Destination (Join-Path $bin 'RCEasyControl.Capture.dll')
        $runner = Join-Path $bin 'PrivateRun.exe'
        & "$env:windir/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /platform:x64 "/out:$runner" (Join-Path $root 'tests\PrivateRun.cs')
        Test-Exit '隔离桌面启动器'
        & $build -ManagedOnly -OutDir $bin -TestMain SpeechChoiceChecks -TestSources @('tests/SpeechChoiceChecks.cs', 'tests/DictationChecks.cs')
        & $build -ManagedOnly -OutDir $bin -TestMain DictationChecks -TestSources 'tests/DictationChecks.cs'
        & $build -ManagedOnly -OutDir $bin -TestMain CompanionChecks -TestSources 'tests/CompanionChecks.cs'
        foreach ($suite in @('SpeechChoiceChecks', 'DictationChecks', 'CompanionChecks')) {
            $suiteArgs = if ($suite -eq 'CompanionChecks') { '' } elseif ($suite -eq 'SpeechChoiceChecks') {
                '--fixture-only "' + $scratch + '"'
            } else { '"' + $scratch + '"' }
            & $runner (Join-Path $bin "$suite.exe") $suiteArgs 2>&1 | Tee-Object -FilePath (Join-Path $results "$suite.txt")
            Test-Exit $suite
        }
    }
    Write-Output ('测试结果目录 ' + (Split-Path -Leaf $results))
}
finally {
    Pop-Location
    $env:TEMP = $priorTemp
    $env:TMP = $priorTmp
}

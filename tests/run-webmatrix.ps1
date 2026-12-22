[CmdletBinding()]
param([string]$CaptureDll, [ValidateRange(1, 3)][int]$Runs = 1)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$bin = New-Item -ItemType Directory -Force -Path (Join-Path $root 'bin')
if ($bin.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'bin 指向其他目录。' }
$scratchName = 'webmatrix-run-' + [Guid]::NewGuid().ToString('N')
$scratch = (New-Item -ItemType Directory -Path (Join-Path $bin.FullName $scratchName)).FullName
$report = Join-Path $bin.FullName 'webmatrix-results.csv'
$savedTemp = $env:TEMP
$savedTmp = $env:TMP
$savedVc = $env:RC_VC_HOME
try {
    $env:TEMP = (New-Item -ItemType Directory -Path (Join-Path $scratch 'temp')).FullName
    $env:TMP = $env:TEMP
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'WebMatrixFixture.html') -Destination $scratch
    if ($CaptureDll) {
        Copy-Item -LiteralPath $CaptureDll -Destination (Join-Path $scratch 'RCEasyControl.Capture.dll')
    }
    $build = Join-Path $root 'build.ps1'
    & $build -ManagedOnly -TestMain PrivateRun -TestSources tests/PrivateRun.cs -OutDir $scratch
    & $build -ManagedOnly -TestMain WebMatrixChecks -TestSources @('tests/WebMatrixChecks.cs', 'tests/WebMatrixCases.cs') -OutDir $scratch
    $launcher = Join-Path $scratch 'PrivateRun.exe'
    $runner = Join-Path $scratch 'WebMatrixChecks.exe'
    $exitCodes = @()
    $header = $null
    $lines = for ($round = 1; $round -le $Runs; $round++) {
        foreach ($mode in @('normal', 'password', 'late-password', 'pre-password', 'pending-password')) {
            $csv = Join-Path $scratch ('webmatrix-' + $mode + '.csv')
            if (Test-Path -LiteralPath $csv) { Remove-Item -LiteralPath $csv }
            & $launcher $runner $mode | Write-Host
            $exitCodes += $LASTEXITCODE
            if (!(Test-Path -LiteralPath $csv)) { continue }

            $content = Get-Content -LiteralPath $csv -Encoding UTF8
            if ($null -eq $header) { $header = '"轮次",' + $content[0]; $header }
            $content | Select-Object -Skip 1 | ForEach-Object { [string]$round + ',' + $_ }
        }
    }
    if ($null -ne $header) {
        [IO.File]::WriteAllLines($report, [string[]]$lines, [Text.UTF8Encoding]::new($true))
        Write-Output 'bin/webmatrix-results.csv'
    }
    if ($null -eq $header -or ($exitCodes | Where-Object { $_ -ne 0 })) {
        throw ('夹具运行或断言未全部通过。各次启动的退出码为 {0}。' -f ($exitCodes -join '、'))
    }
}
finally {
    $env:TEMP = $savedTemp
    $env:TMP = $savedTmp
    $env:RC_VC_HOME = $savedVc
    $entry = Get-Item -LiteralPath $scratch
    $resolved = (Resolve-Path -LiteralPath $scratch).ProviderPath
    if ($entry.Name -ne $scratchName -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        ![string]::Equals($resolved, (Join-Path $bin.FullName $scratchName), [StringComparison]::OrdinalIgnoreCase)) {
        throw '临时目录的实际路径与预期不符。'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}

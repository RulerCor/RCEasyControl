#requires -Version 7.0
[CmdletBinding()]
param(
    [switch]$InputDesktop,
    [ValidateNotNullOrEmpty()]
    [string]$HeaderRoot = (Join-Path $PSScriptRoot '../..'),
    [string]$GraphicsDll,
    [ValidatePattern('^[0-9A-Fa-f]{64}$')]
    [string]$ExpectedSha256,
    [ValidateRange(4, 12)]
    [int]$Rounds = 5
)

$ErrorActionPreference = 'Stop'
$resolved = (Resolve-Path -LiteralPath (Join-Path $HeaderRoot 'FrameApi.h')).ProviderPath
$include = [IO.Path]::GetRelativePath($PSScriptRoot, [IO.Path]::GetDirectoryName($resolved))
if (!$IsWindows -or ![Environment]::Is64BitProcess) { throw '需要 Windows x64 和 PowerShell 7 x64。' }
if ($InputDesktop) {
    if ($GraphicsDll -notmatch '^[A-Za-z]:\\' -or !$ExpectedSha256) {
        throw '运行需要 -GraphicsDll 本地绝对路径及 -ExpectedSha256 可信 SHA-256。'
    }
    $GraphicsDll = [IO.Path]::GetFullPath($GraphicsDll)
}

function New-ProcessInfo([string]$File, [string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $File
    $info.WorkingDirectory = $PSScriptRoot
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    return $info
}

function Measure-Latency([string]$Metric, [string]$Scenario, [long[]]$Samples) {
    $ordered = @($Samples | Sort-Object)
    $p95 = if ($ordered.Count) { $ordered[[int][Math]::Ceiling(0.95 * $ordered.Count) - 1] }
    $max = if ($ordered.Count) { $ordered[-1] }
    [pscustomobject]@{ metric = $Metric; scenario = $Scenario; n = $ordered.Count; p95_us = $p95; max_us = $max }
}

function Summarize([object[]]$Rows) {
    $reads = @($Rows | Where-Object { $_.event -eq 'read' -and $_.detail -eq 'ok' })
    $planes = @($Rows | Where-Object { $_.event -eq 'watch_plane' -and $_.detail -eq 'ok' })
    $gaps = @(foreach ($group in ($planes | Group-Object target, round)) {
        $times = @($group.Group | ForEach-Object { [long]$_.at_us } | Sort-Object)
        for ($i = 1; $i -lt $times.Count; $i++) {
            [pscustomobject]@{ target = $group.Group[0].target; begin = $times[$i - 1]; end = $times[$i] }
        }
    })

    $baseline = @{}
    foreach ($read in ($reads | Where-Object scenario -eq baseline)) {
        $baseline[$read.round] = [long]$read.elapsed_us
    }
    Measure-Latency 'peer_read' 'baseline' @($baseline.Values)
    foreach ($target in 'A', 'B') {
        Measure-Latency 'watch_gap' $target @($gaps | Where-Object target -eq $target |
            ForEach-Object { $_.end - $_.begin })
    }
    foreach ($mode in 'stop', 'reject', 'cancel') {
        Measure-Latency 'watch_stop_to_return' $mode @($Rows | Where-Object {
            $_.event -eq 'watch_stop' -and $_.target -eq 'A' -and
                $_.scenario -eq $mode -and [long]$_.elapsed_us -ge 0
        } | ForEach-Object elapsed_us)
    }
    Measure-Latency 'watch_stop_to_return' 'peer_cancel' @($Rows | Where-Object {
        $_.event -eq 'watch_stop' -and $_.target -eq 'B' -and [long]$_.elapsed_us -ge 0
    } | ForEach-Object elapsed_us)
    foreach ($case in 'stop', 'reject', 'cancel', 'post_visit_reject', 'post_pair_reject', 'post_pair_cancel') {
        Measure-Latency 'peer_read_after_primary' $case @($reads | Where-Object scenario -eq $case |
            ForEach-Object elapsed_us)
    }
    Measure-Latency 'pair_signal_to_return' 'pair_cancel' @($Rows | Where-Object event -eq pair_cancel |
        ForEach-Object elapsed_us)

    $peerGaps = @($gaps | Where-Object target -eq B)
    foreach ($case in 'visit_ok', 'visit_reject', 'pair_ok', 'pair_reject_preview', 'pair_cancel') {
        $overlaps = @($Rows | Where-Object {
            $_.event -eq 'peer_overlap' -and $_.scenario -eq $case -and $_.count -eq '1'
        })
        $roundsWithOverlap = @($overlaps | ForEach-Object round)
        $inHold = @($reads | Where-Object {
            $_.scenario -eq $case -and $_.round -in $roundsWithOverlap
        })
        Measure-Latency 'peer_read_in_hold' $case @($inHold | ForEach-Object elapsed_us)
        Measure-Latency 'peer_read_delta_from_baseline' $case @($inHold |
            Where-Object { $baseline.ContainsKey($_.round) } |
            ForEach-Object { [long]$_.elapsed_us - $baseline[$_.round] })
        Measure-Latency 'peer_return_relative_to_hold_end' $case @($overlaps | ForEach-Object elapsed_us)

        $crossing = foreach ($hold in ($Rows | Where-Object { $_.event -eq 'hold' -and $_.scenario -eq $case })) {
            $begin = [long]$hold.at_us
            $end = $begin + [long]$hold.elapsed_us
            $max = ($peerGaps | Where-Object { $_.begin -lt $end -and $_.end -gt $begin } |
                ForEach-Object { $_.end - $_.begin } | Measure-Object -Maximum).Maximum
            if ($null -ne $max) { $max }
        }
        Measure-Latency 'max_peer_watch_gap_crossing_hold' $case @($crossing | Where-Object { $null -ne $_ })
    }
}

$compiler = (Get-Command g++.exe -CommandType Application | Select-Object -First 1).Source
$relative = '.build/' + [guid]::NewGuid().ToString('N')
$dir = (New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot $relative) -Force).FullName
$build = New-ProcessInfo $compiler @(
    '-municode', '-std=c++20', '-O2', '-Wall', '-Wextra', '-Werror',
    '-D_WIN32_WINNT=0x0A00', '-static', '-I', $include, 'RcgInterleave.cpp',
    '-o', "$relative/RcgInterleave.exe", '-luser32', '-lgdi32', '-lole32', '-lruntimeobject', '-lbcrypt'
)
foreach ($variable in 'TMP', 'TEMP', 'TMPDIR') { $build.Environment[$variable] = $relative }
$compileProcess = [Diagnostics.Process]::Start($build)
try {
    $compileProcess.WaitForExit()
    if ($compileProcess.ExitCode -ne 0) { throw 'MinGW x64 编译失败。' }
} finally { $compileProcess.Dispose() }

$exe = Join-Path $dir 'RcgInterleave.exe'
if (!$InputDesktop) {
    Write-Output "仅编译，未运行图形测试。$exe"
    return
}

$start = New-ProcessInfo $exe @('--input-desktop', $GraphicsDll, $ExpectedSha256, [string]$Rounds)
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$process = [Diagnostics.Process]::Start($start)
try {
    $stdout = $process.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
    $stderr = $process.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
    $timedOut = !$process.WaitForExit(70000)
    if ($timedOut) {
        try { $process.Kill() }
        catch [InvalidOperationException] { if (!$process.HasExited) { throw } }
        $null = $process.WaitForExit(1000)
    }
    $code = if ($timedOut) { 124 } else { $process.ExitCode }
} finally {
    $process.Dispose()
}

$raw = Join-Path $dir 'interleave.csv'
$summary = Join-Path $dir 'summary.csv'
if (Test-Path -LiteralPath $raw -PathType Leaf) {
    $rows = @(Import-Csv -LiteralPath $raw)
    if (!($rows | Where-Object event -eq result)) {
        if (!$code) { $code = 1 }
        $status = if ($code -eq 124) { 'timeout' } else { 'failed' }
        $detail = if ($code -eq 124) { 'hard_deadline' } else { 'no_child_result' }
        [IO.File]::AppendAllText($raw, "$([Environment]::NewLine)result,0,all,Run,$status,-1,-1,0x00000000,-1,-1,$detail" +
            [Environment]::NewLine)
        $rows = @(Import-Csv -LiteralPath $raw)
    }
    Summarize $rows | Export-Csv -LiteralPath $summary -Encoding utf8
    Write-Output $raw, $summary
} else {
    if (!$code) { $code = 1 }
    Write-Warning "测试进程未生成 CSV，退出码 $code。"
}
exit $code

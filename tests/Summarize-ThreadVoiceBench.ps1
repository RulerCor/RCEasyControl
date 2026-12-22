[CmdletBinding()]
param([Parameter(Mandatory)][string]$RunDirectory)

$ErrorActionPreference = 'Stop'
$run = Get-Item -LiteralPath $RunDirectory
$trials = @(Import-Csv -LiteralPath (Join-Path $run.FullName 'trials.csv'))
$idle = @(Import-Csv -LiteralPath (Join-Path $run.FullName 'idle.csv'))
if (!$trials.Count -or !$idle.Count) { throw '缺少完整的试验或热态空闲数据。' }

function Get-Stats($Values) {
    $ordered = @($Values | Sort-Object)
    $size = $ordered.Count
    if (!$size) { throw '统计组缺少样本。' }
    $middle = [int][Math]::Floor($size / 2)
    $median = if ($size % 2) { $ordered[$middle] } else { ($ordered[$middle - 1] + $ordered[$middle]) / 2 }
    [pscustomobject]@{
        Median = [Math]::Round($median, 3)
        P95 = [Math]::Round($ordered[[int][Math]::Ceiling(0.95 * $size) - 1], 3)
        Max = [Math]::Round($ordered[-1], 3)
    }
}

$profiles = @($trials.threads | Sort-Object -Unique)
$pairs = @($trials.pair | Sort-Object -Unique)
$keys = @($trials | ForEach-Object { '{0}/{1}' -f $_.case_id, $_.gap_ms } | Sort-Object -Unique)
if ($trials.Count -ne ($profiles.Count * $pairs.Count * $keys.Count) -or
    $idle.Count -ne ($profiles.Count * $pairs.Count * 2) -or $keys.Count -ne 8 -or $profiles -notcontains '1') {
    throw '试验矩阵不完整。'
}
$baseline = @{}
foreach ($t in $trials | Where-Object threads -eq '1') {
    $baseline.Add(('{0}/{1}/{2}' -f $t.pair, $t.case_id, $t.gap_ms), $t)
}

$byProfile = foreach ($threads in $profiles) {
    foreach ($gap in 'all', '100', '850') {
        $rows = @($trials | Where-Object { $_.threads -eq $threads -and ($gap -eq 'all' -or $_.gap_ms -eq $gap) })
        $final = Get-Stats ($rows | ForEach-Object { [double]$_.release_to_final_ms })
        $cpu = ($rows | Measure-Object -Property group_cpu_ms -Sum).Sum
        $cooldownCpu = ($rows | Measure-Object -Property cooldown_group_cpu_ms -Sum).Sum
        $pcm = ($rows | Measure-Object -Property pcm_ms -Sum).Sum
        [pscustomobject]@{
            threads = $threads
            gap_ms = $gap
            n = $rows.Count
            final_median_ms = $final.Median
            final_p95_ms = $final.P95
            final_max_ms = $final.Max
            cpu_total_ms = [Math]::Round($cpu, 3)
            worker_cpu_total_ms = [Math]::Round(($rows | Measure-Object -Property worker_cpu_ms -Sum).Sum, 3)
            cooldown_cpu_total_ms = [Math]::Round($cooldownCpu, 3)
            group_cpu_ms_per_pcm_second = [Math]::Round(1000 * $cpu / $pcm, 3)
            working_after_median_mib = (Get-Stats ($rows | ForEach-Object { [double]$_.group_working_mib_after })).Median
            private_after_median_mib = (Get-Stats ($rows | ForEach-Object { [double]$_.group_private_mib_after })).Median
            release_lag_p95_ms = (Get-Stats ($rows | ForEach-Object { [double]$_.release_lag_ms })).P95
            text_matches = @($rows | Where-Object text_match -eq 'True').Count
            script_matches = @($rows | Where-Object script_match -eq 'True').Count
        }
    }
}

$paired = foreach ($threads in $profiles | Where-Object { $_ -ne '1' }) {
    foreach ($gap in 'all', '100', '850') {
        $seen = @{}
        $deltas = foreach ($t in $trials | Where-Object {
                $_.threads -eq $threads -and ($gap -eq 'all' -or $_.gap_ms -eq $gap)
            }) {
            $key = '{0}/{1}/{2}' -f $t.pair, $t.case_id, $t.gap_ms
            $seen.Add($key, $true)
            $b = $baseline[$key]
            if (!$b -or $b.pcm_sha256 -ne $t.pcm_sha256 -or $b.position -ne $t.position -or $b.expected -cne $t.expected) {
                throw '对应试验的 PCM、组内顺序或预期文字不一致。'
            }
            [pscustomobject]@{
                Final = [double]$t.release_to_final_ms - [double]$b.release_to_final_ms
                Cpu = [double]$t.group_cpu_ms - [double]$b.group_cpu_ms
                Same = $t.transcript -ceq $b.transcript
                BothCorrect = $t.text_match -eq 'True' -and $b.text_match -eq 'True' -and
                    $t.script_match -eq 'True' -and $b.script_match -eq 'True'
            }
        }
        [pscustomobject]@{
            threads_vs_one = $threads
            gap_ms = $gap
            n = $deltas.Count
            final_delta_median_ms = (Get-Stats $deltas.Final).Median
            final_delta_mean_ms = [Math]::Round(($deltas | Measure-Object -Property Final -Average).Average, 3)
            over_5ms_faster = @($deltas | Where-Object Final -lt -5).Count
            over_5ms_slower = @($deltas | Where-Object Final -gt 5).Count
            cpu_delta_median_ms = (Get-Stats $deltas.Cpu).Median
            cpu_delta_total_ms = [Math]::Round(($deltas | Measure-Object -Property Cpu -Sum).Sum, 3)
            exact_same_transcript = @($deltas | Where-Object Same -eq $true).Count
            both_correct_text_and_script = @($deltas | Where-Object BothCorrect -eq $true).Count
        }
    }
}

$byIdle = foreach ($g in $idle | Group-Object threads, phase) {
    $first = $g.Group[0]
    $wall = ($g.Group | Measure-Object -Property wall_ms -Sum).Sum
    $cpu = ($g.Group | Measure-Object -Property group_cpu_ms -Sum).Sum
    $worker = ($g.Group | Measure-Object -Property worker_cpu_ms -Sum).Sum
    [pscustomobject]@{
        threads = $first.threads
        phase = $first.phase
        epochs = $g.Count
        wall_ms = [Math]::Round($wall, 3)
        group_cpu_ms = [Math]::Round($cpu, 3)
        worker_cpu_ms = [Math]::Round($worker, 3)
        group_one_core_pct = [Math]::Round(100 * $cpu / $wall, 3)
        working_median_mib = (Get-Stats ($g.Group | ForEach-Object { [double]$_.group_working_mib })).Median
        private_median_mib = (Get-Stats ($g.Group | ForEach-Object { [double]$_.group_private_mib })).Median
    }
}

$exportOptions = @{ Encoding = 'ASCII' }
if ($PSVersionTable.PSVersion.Major -lt 6) { $exportOptions.NoTypeInformation = $true }
$byProfile | Export-Csv -LiteralPath (Join-Path $run.FullName 'summary.csv') @exportOptions
$paired | Export-Csv -LiteralPath (Join-Path $run.FullName 'paired.csv') @exportOptions
$byIdle | Export-Csv -LiteralPath (Join-Path $run.FullName 'idle-summary.csv') @exportOptions
$byProfile | Format-Table threads, gap_ms, n, final_median_ms, final_p95_ms, cpu_total_ms, cooldown_cpu_total_ms, text_matches
$paired | Format-Table threads_vs_one, gap_ms, n, final_delta_median_ms, over_5ms_faster, over_5ms_slower, both_correct_text_and_script
$byIdle | Format-Table threads, phase, epochs, wall_ms, group_cpu_ms, worker_cpu_ms, group_one_core_pct

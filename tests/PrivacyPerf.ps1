[CmdletBinding()]
param(
    [ValidateSet('all', 'safety', 'production', 'fill4', 'click4', 'click16', 'click24', 'batch16')]
    [string]$Case = 'all',
    [ValidateRange(100, 250)][int]$Pairs = 120
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$stage = Join-Path $root ('bin\privacy-ab-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $stage | Out-Null
Get-ChildItem -LiteralPath $root -File -Filter '*.cs' | Copy-Item -Destination $stage
foreach ($file in 'build.ps1', 'app.manifest', 'Panel.xaml', 'Lesson.xaml') {
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination $stage
}
foreach ($file in 'PrivacyPerfChecks.cs', 'PrivateRun.cs') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $stage
}

# 对照构建只替换确认前复查的路数。production 使用原样的交付源码。
if ($Case -ne 'production') {
    $desktopFile = Join-Path $stage 'Desktop.cs'
    $code = [IO.File]::ReadAllText($desktopFile)
    $line = 'int privacyWorkers = forConfirmation && read == FormsRead.Privacy ? 2 : 1;'
    if ([regex]::Matches($code, [regex]::Escape($line)).Count -ne 1) {
        throw '候选源码与实验替换位置不匹配，请核对 ReadForms 的并发条件。'
    }
    [IO.File]::WriteAllText($desktopFile, $code.Replace($line, $line.Replace('? 2 :', '? PrivacyPerfChecks.Workers :')))
}

Push-Location -LiteralPath $stage
try {
    & .\build.ps1 -ManagedOnly -TestMain PrivateRun
    if ($LASTEXITCODE) { throw '隔离桌面运行器编译失败。' }
    & .\build.ps1 -ManagedOnly -TestMain PrivacyPerfChecks
    if ($LASTEXITCODE) { throw '确认前复查实验编译失败。' }
    Write-Host ('实验目录 bin/' + (Split-Path -Leaf $stage) + '/bin')
    $cases = if ($Case -eq 'all') { 'safety', 'fill4', 'click4', 'click16', 'click24', 'batch16' } else { $Case }
    foreach ($name in $cases) {
        & .\bin\PrivateRun.exe .\bin\PrivacyPerfChecks.exe "$name $Pairs"
        if ($LASTEXITCODE) { throw "实验 $name 失败。" }
    }
}
finally { Pop-Location }

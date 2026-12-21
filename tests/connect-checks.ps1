[CmdletBinding()]
param([string]$CodexExe)

$ErrorActionPreference = 'Stop'
$pilot = Split-Path -Parent $PSScriptRoot
$work = Join-Path $pilot 'bin'
$root = Join-Path $work ('connect-checks-' + [Guid]::NewGuid().ToString('N'))
$codexHome = Join-Path $root 'codex-home'
$appData = Join-Path $root 'appdata'
$profileDir = Join-Path $root 'profile'
$temp = Join-Path $root 'temp'
$install = Join-Path $root ('Apps & (' + [char]0x7a97 + [char]0x4f34 + ') %CD% !')
foreach ($dir in $codexHome, $appData, $profileDir, $temp, $install) {
    [void][IO.Directory]::CreateDirectory($dir)
}
$systemDir = [Environment]::SystemDirectory
$minimalPath = "$systemDir;$env:SystemRoot"
$msixExe = $null
if (Get-Command Get-AppxPackage -ErrorAction SilentlyContinue) {
    $msixExe = Get-AppxPackage -Name OpenAI.Codex -ErrorAction SilentlyContinue |
        Where-Object InstallLocation |
        ForEach-Object { Join-Path $_.InstallLocation 'app\resources\codex.exe' } |
        Where-Object { [IO.File]::Exists($_) } | Select-Object -First 1
}
if (!$CodexExe) {
    $native = Get-Command codex.exe -CommandType Application -ErrorAction SilentlyContinue
    $CodexExe = if ($native) { $native.Source } else { $msixExe }
}
if (!$CodexExe -or [IO.Path]::GetFileName($CodexExe) -ine 'codex.exe' -or
    ![IO.File]::Exists($CodexExe)) {
    throw 'Provide the path to the installed native Codex CLI with -CodexExe.'
}
$CodexExe = [IO.Path]::GetFullPath($CodexExe)
$cliPath = [IO.Path]::GetDirectoryName($CodexExe) + ';' + $minimalPath

function Assert($condition, [string]$message) {
    if (!$condition) { throw $message }
}

function Start-Isolated([string]$exe, [string]$arguments, [string]$path) {
    $start = [Diagnostics.ProcessStartInfo]::new($exe, $arguments)
    $start.WorkingDirectory = $root
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $start.StandardErrorEncoding = [Text.Encoding]::UTF8
    $start.EnvironmentVariables['CODEX_HOME'] = $codexHome
    $start.EnvironmentVariables['APPDATA'] = $appData
    $start.EnvironmentVariables['LOCALAPPDATA'] = $appData
    $start.EnvironmentVariables['USERPROFILE'] = $profileDir
    $start.EnvironmentVariables['TEMP'] = $temp
    $start.EnvironmentVariables['TMP'] = $temp
    $start.EnvironmentVariables['PATH'] = $path
    $start.EnvironmentVariables['RCE_CONNECT_TEST_MENU'] = Join-Path $install 'Connect-Codex.cmd'
    $start.EnvironmentVariables.Remove('OPENAI_API_KEY')
    $start.EnvironmentVariables.Remove('CODEX_API_KEY')
    return [Diagnostics.Process]::Start($start)
}

function Read-Result([Diagnostics.Process]$process) {
    try {
        $out = $process.StandardOutput.ReadToEndAsync()
        $err = $process.StandardError.ReadToEndAsync()
        Assert ($process.WaitForExit(20000)) 'Isolated test process timed out.'
        [pscustomobject]@{ Code = $process.ExitCode; Out = $out.Result; Err = $err.Result }
    } finally {
        $process.Dispose()
    }
}

function Run-Codex([string]$arguments) {
    $process = Start-Isolated $CodexExe $arguments $cliPath
    $process.StandardInput.Close()
    $result = Read-Result $process
    Assert ($result.Code -eq 0) 'An isolated Codex CLI command failed.'
    return $result.Out
}

function Start-Menu([string]$path) {
    Start-Isolated (Join-Path $systemDir 'cmd.exe') '/d /v:off /s /c ""%RCE_CONNECT_TEST_MENU%""' $path
}

function Run-Menu([string[]]$choices, [string]$path = $cliPath) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $process = Start-Menu $path
    foreach ($choice in $choices) { $process.StandardInput.WriteLine($choice) }
    $process.StandardInput.Close()
    $result = Read-Result $process
    Assert ($result.Code -eq 0 -and !$result.Err) 'The menu did not exit cleanly.'
    return [pscustomobject]@{ Out = $result.Out; Milliseconds = $timer.ElapsedMilliseconds }
}

$scriptPath = Join-Path $pilot 'Connect-Codex.cmd'
$source = [IO.File]::ReadAllText($scriptPath, [Text.Encoding]::GetEncoding(28591))
Assert ($source -cnotmatch '[^\x00-\x7f]|(?<!\r)\n|\r(?!\n)' -and $source.EndsWith("`r`n")) 'Expected ASCII with CRLF.'
Copy-Item -LiteralPath $scriptPath -Destination $install
$app = Join-Path $install 'RCEasyControl.exe'
# Only registration is under test. The menu must never start this fixture.
Copy-Item -LiteralPath (Join-Path $systemDir 'where.exe') -Destination $app
$config = Join-Path $codexHome 'config.toml'
function Read-Config { [Convert]::ToBase64String([IO.File]::ReadAllBytes($config)) }

$version = (Run-Codex '--version').Trim()
Assert ($version -match '^codex-cli ') 'The test requires a real Codex CLI.'
$null = Run-Menu -choices @('4')
Assert (![IO.File]::Exists($config)) 'Exiting the menu wrote a configuration.'
$empty = Run-Menu -choices @('2', '4')
Assert ($empty.Out.Contains('rceasycontrol is not registered.')) 'Empty check failed.'
Assert (![IO.File]::Exists($config)) 'Checking a missing entry wrote a configuration.'

$foreign = Join-Path $root 'foreign-PRIVATE-TEST.exe'
$null = Run-Codex ('mcp add unrelated -- "' + $foreign + '" --other')
$unrelated = Run-Codex 'mcp get --json unrelated'
$connect = Run-Menu -choices @('1', '4')
Assert ($connect.Out.Contains('Connected rceasycontrol.')) 'Connect did not register the server.'
$entry = Run-Codex 'mcp get --json rceasycontrol' | ConvertFrom-Json
Assert ($entry.transport.command -ceq $app -and $entry.transport.args.Count -eq 1 -and
        $entry.transport.args[0] -ceq '--mcp') 'Codex did not store the path and argument verbatim.'
$connected = Read-Config
$duplicate = Run-Menu -choices @('1', '2', '4')
Assert (([regex]::Matches($duplicate.Out, 'Registered for this copy of RCEasyControl\.')).Count -eq 2 -and
        (Read-Config) -ceq $connected) 'Connecting the same copy was not idempotent.'

$cancel = Run-Menu -choices @('3', 'n', '4')
Assert ($cancel.Out.Contains('Removal cancelled.') -and (Read-Config) -ceq $connected) 'Cancelling removal changed the configuration.'
$remove = Run-Menu -choices @('3', 'y', '2', '4')
Assert ($remove.Out.Contains('Removed rceasycontrol.') -and
        $remove.Out.Contains('rceasycontrol is not registered.')) 'Confirmed removal failed.'
Assert ((Run-Codex 'mcp get --json unrelated') -ceq $unrelated) 'Removal changed the unrelated service.'
Write-Output "PASS empty, connect, duplicate, check, cancelled and confirmed removal ($version)"
Write-Output "Menu timings, including process launch (ms) - empty check $($empty.Milliseconds), connect $($connect.Milliseconds), remove and check $($remove.Milliseconds)"

foreach ($launcher in @(
    ('-- "' + $foreign + '" --mcp'),
    ('-- "' + $app + '" --other'),
    ('--env RCE_SAMPLE=PRIVATE-TEST -- "' + $app + '" --mcp'),
    '--url https://PRIVATE-TEST.invalid/mcp --bearer-token-env-var RCE_SAMPLE'
)) {
    $null = Run-Codex ('mcp add rceasycontrol ' + $launcher)
    $conflict = Read-Config
    $refusal = Run-Menu -choices @('1', '2', '3', '4')
    Assert (([regex]::Matches($refusal.Out, 'different launcher')).Count -eq 3 -and
            !$refusal.Out.Contains('[y/N]') -and !$refusal.Out.Contains('PRIVATE-TEST') -and
            (Read-Config) -ceq $conflict) 'A conflicting launcher was displayed or changed.'
}
Write-Output 'PASS conflicts for another path, argument, environment and HTTP transport'

$null = Run-Codex ('mcp add rceasycontrol -- "' + $app + '" --mcp')
$waiting = Start-Menu $cliPath
try {
    $waiting.StandardInput.WriteLine('3')
    do {
        $line = $waiting.StandardOutput.ReadLineAsync()
        Assert ($line.Wait(15000) -and $null -ne $line.Result) 'Removal prompt was not shown.'
    } until ($line.Result.Contains('[y/N]'))
    $null = Run-Codex ('mcp add rceasycontrol -- "' + $foreign + '" --mcp')
    $replacement = Read-Config
    $waiting.StandardInput.WriteLine('y')
    $waiting.StandardInput.WriteLine('4')
} finally {
    $waiting.StandardInput.Close()
}
$recheck = Read-Result $waiting
Assert ($recheck.Code -eq 0 -and !$recheck.Err -and
        $recheck.Out.Contains('Removal cancelled.') -and (Read-Config) -ceq $replacement) 'Removal failed to recheck the launcher after confirmation.'
Write-Output 'PASS second check protects a replacement made while the prompt is open'

$null = Run-Codex ('mcp add rceasycontrol -- "' + $app + '" --mcp')
$configLines = [IO.File]::ReadAllText($config)
$configLines = $configLines.Replace('[mcp_servers.rceasycontrol]', "[mcp_servers.rceasycontrol]`nenabled = false")
[IO.File]::WriteAllText($config, $configLines)
$disabledConfig = Read-Config
$disabled = Run-Menu -choices @('1', '2', '4')
Assert (([regex]::Matches($disabled.Out, 'disabled in Codex')).Count -eq 2 -and
        (Read-Config) -ceq $disabledConfig) 'A disabled registration was not preserved.'
Write-Output 'PASS disabled registration stays disabled'

if ($msixExe) {
    $null = Run-Codex 'mcp remove rceasycontrol'
    $msix = Run-Menu -choices @('1', '2', '3', 'y', '4') -path $minimalPath
    Assert ($msix.Out.Contains('Connected rceasycontrol.') -and
            $msix.Out.Contains('Registered for this copy of RCEasyControl.') -and
            $msix.Out.Contains('Removed rceasycontrol.')) 'MSIX discovery without Codex on PATH failed.'
    Write-Output 'PASS MSIX discovery with Codex removed from PATH'
}

[IO.File]::WriteAllText($config, '[PRIVATE-TEST] [broken')
$invalid = Read-Config
$failure = Run-Menu -choices @('1', '2', '3', '4')
Assert (([regex]::Matches($failure.Out, 'Could not verify')).Count -eq 3 -and
        !$failure.Out.Contains('PRIVATE-TEST') -and (Read-Config) -ceq $invalid) 'An invalid config failed open or leaked CLI output.'
Write-Output 'PASS malformed configuration is preserved and diagnostic details stay private'

@echo off
setlocal EnableExtensions DisableDelayedExpansion
set "RCE_CONNECT_SCRIPT=%~f0"
set "RCE_CONNECT_PS=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if exist "%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe" set "RCE_CONNECT_PS=%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe"
"%RCE_CONNECT_PS%" -NoLogo -NoProfile -NonInteractive -Command "$src = [IO.File]::ReadAllText($env:RCE_CONNECT_SCRIPT); $body = [regex]::Match($src, '(?m)^# RCEasyControl menu\r?$'); if (!$body.Success) { exit 1 }; & ([scriptblock]::Create($src.Substring($body.Index)))"
exit /b %errorlevel%

# RCEasyControl menu
$ErrorActionPreference = 'Stop'
$appExe = [IO.Path]::Combine([IO.Path]::GetDirectoryName($env:RCE_CONNECT_SCRIPT), 'RCEasyControl.exe')

function Find-CodexCli {
    $windowsApps = $env:LOCALAPPDATA + '\Microsoft\WindowsApps'
    $entries = Get-Command -Name codex.exe,codex.cmd -CommandType Application -All -ErrorAction SilentlyContinue
    foreach ($entry in $entries) {
        $dir = [IO.Path]::GetDirectoryName($entry.Source)
        if ($entry.Name -ieq 'codex.exe') {
            # Use the real package binary below instead of an app execution alias.
            if ($dir -ine $windowsApps -and [IO.File]::Exists($entry.Source)) { return $entry.Source }
            continue
        }
        # Resolve the native binary from a standard npm install without running the shim.
        $npmRoots = 'node_modules\@openai\codex\node_modules\@openai\codex-win32-x64',
                    'node_modules\@openai\codex-win32-x64', 'node_modules\@openai\codex'
        foreach ($npmRoot in $npmRoots) {
            $vendor = [IO.Path]::Combine($dir, $npmRoot, 'vendor\x86_64-pc-windows-msvc')
            foreach ($relativeExe in 'bin\codex.exe', 'codex\codex.exe') {
                $path = [IO.Path]::Combine($vendor, $relativeExe)
                if ([IO.File]::Exists($path)) { return $path }
            }
        }
    }
    foreach ($path in @(
        "$env:LOCALAPPDATA\OpenAI\Codex\bin\codex.exe"
        "$env:LOCALAPPDATA\Programs\Codex\resources\codex.exe"
        "$env:USERPROFILE\.local\bin\codex.exe"
    )) {
        if ([IO.File]::Exists($path)) { return $path }
    }
    if (Get-Command -Name Get-AppxPackage -ErrorAction SilentlyContinue) {
        $packages = Get-AppxPackage -Name OpenAI.Codex -ErrorAction SilentlyContinue |
            Sort-Object -Property Version -Descending
        foreach ($package in $packages) {
            if (!$package.InstallLocation) { continue }
            $path = [IO.Path]::Combine($package.InstallLocation, 'app\resources\codex.exe')
            if ([IO.File]::Exists($path)) { return $path }
        }
    }
}

function Invoke-CodexMcp([string]$cli, [string]$operation) {
    $startInfo = [Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = $cli
    # Use native argv quoting for this absolute .exe path. No command shell parses it.
    $startInfo.Arguments = switch ($operation) {
        'get'    { 'mcp get --json rceasycontrol' }
        'add'    { 'mcp add rceasycontrol -- "' + $appExe + '" --mcp' }
        'remove' { 'mcp remove rceasycontrol' }
    }
    # Keep workspace config out of global registration checks.
    $startInfo.WorkingDirectory = [Environment]::SystemDirectory
    if ($env:CODEX_HOME) {
        $startInfo.EnvironmentVariables['CODEX_HOME'] =
            $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($env:CODEX_HOME)
    }
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.StandardOutputEncoding = [Text.Encoding]::UTF8
    $startInfo.StandardErrorEncoding = [Text.Encoding]::UTF8
    $process = [Diagnostics.Process]::Start($startInfo)
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        $errors = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        [pscustomobject]@{
            ExitCode = $process.ExitCode
            Output = $output.GetAwaiter().GetResult().Trim()
            Errors = $errors.GetAwaiter().GetResult().Trim()
        }
    } finally {
        $process.Dispose()
    }
}

function Get-Registration([string]$cli) {
    $result = Invoke-CodexMcp $cli 'get'
    if ($result.ExitCode -eq 1 -and !$result.Output -and
        $result.Errors -ceq "Error: No MCP server named 'rceasycontrol' found.") {
        return @{ State = 'Missing' }
    }
    if ($result.ExitCode -ne 0 -or !$result.Output -or $result.Errors) {
        return @{ State = 'Unknown' }
    }

    $entry = ConvertFrom-Json -InputObject $result.Output
    if ($entry.name -cne 'rceasycontrol' -or $entry.enabled -isnot [bool]) {
        return @{ State = 'Unknown' }
    }
    $transport = $entry.transport
    if ($transport.type -cne 'stdio' -or $transport.command -cne $appExe -or
        $transport.args -isnot [array] -or $transport.args.Count -ne 1 -or
        $transport.args[0] -cne '--mcp' -or $null -ne $transport.env -or
        $transport.env_vars.Count -gt 0 -or $null -ne $transport.cwd) {
        return @{ State = 'Conflict' }
    }
    return @{ State = 'Match'; Enabled = $entry.enabled; Snapshot = $result.Output }
}

function Show-Registration($registration) {
    switch ($registration.State) {
        'Match' {
            if (!$registration.Enabled) {
                [Console]::WriteLine('Registered for this copy, but disabled in Codex.')
            } elseif (![IO.File]::Exists($appExe)) {
                [Console]::WriteLine('Registered for this copy, but RCEasyControl.exe is missing.')
            } else {
                [Console]::WriteLine('Registered for this copy of RCEasyControl.')
            }
        }
        'Missing'  { [Console]::WriteLine('rceasycontrol is not registered.') }
        'Conflict' { [Console]::WriteLine('rceasycontrol already exists with a different launcher. No changes made.') }
        'Unknown'  { [Console]::WriteLine('Could not verify the rceasycontrol registration.') }
    }
}

function Update-Registration([string]$choice, [string]$cli, $registration) {
    if ($choice -eq '1' -and $registration.State -eq 'Missing') {
        $operation = 'add'
        $expected = 'Match'
        $success = 'Connected rceasycontrol.'
    } elseif ($choice -eq '3' -and $registration.State -eq 'Match') {
        [Console]::WriteLine('Remove rceasycontrol for this copy (RCEasyControl.exe --mcp)? [y/N]')
        $answer = [Console]::ReadLine()
        if (!$answer -or $answer.Trim() -ine 'y') {
            [Console]::WriteLine('Removal cancelled.')
            return
        }
        $recheck = Get-Registration $cli
        if ($recheck.State -ne 'Match' -or $recheck.Snapshot -cne $registration.Snapshot) {
            [Console]::WriteLine('The registration could not be confirmed again. Removal cancelled.')
            return
        }
        $operation = 'remove'
        $expected = 'Missing'
        $success = 'Removed rceasycontrol.'
    } else {
        Show-Registration $registration
        return
    }

    $result = Invoke-CodexMcp $cli $operation
    if ($result.ExitCode -ne 0 -or (Get-Registration $cli).State -ne $expected) {
        [Console]::WriteLine('Codex could not confirm the change. Choose Check to see the current status.')
        return
    }
    [Console]::WriteLine($success)
    [Console]::WriteLine('Reopen Codex Desktop or start a new CLI session to apply the change.')
}

while ($true) {
    [Console]::WriteLine()
    [Console]::WriteLine('RCEasyControl - Codex connection')
    [Console]::WriteLine('1. Connect')
    [Console]::WriteLine('2. Check')
    [Console]::WriteLine('3. Remove')
    [Console]::WriteLine('4. Exit')
    [Console]::Write('Choose 1-4: ')
    $choice = [Console]::ReadLine()
    if ($null -eq $choice -or $choice.Trim() -eq '4') { break }
    $choice = $choice.Trim()
    if ($choice -notin '1', '2', '3') {
        [Console]::WriteLine('Choose a number from 1 to 4.')
        continue
    }
    if ($choice -eq '1' -and ![IO.File]::Exists($appExe)) {
        [Console]::WriteLine('Place Connect-Codex.cmd beside RCEasyControl.exe.')
        continue
    }

    try {
        $cli = Find-CodexCli
        if (!$cli) {
            [Console]::WriteLine('Codex CLI was not found. Install Codex Desktop or put Codex CLI on PATH.')
            continue
        }
        if ($choice -eq '2') {
            Show-Registration (Get-Registration $cli)
            continue
        }

        $mutex = [Threading.Mutex]::new($false, 'Local\RCEasyControl.ConnectCodex')
        try {
            if (!$mutex.WaitOne(0)) {
                [Console]::WriteLine('Another connection menu is changing the registration. Try again.')
                continue
            }
        } catch [Threading.AbandonedMutexException] {
            # The previous menu closed before releasing the lock. Check the state again.
        }
        try {
            Update-Registration $choice $cli (Get-Registration $cli)
        } finally {
            $mutex.ReleaseMutex()
        }
    } catch {
        [Console]::WriteLine('Could not complete the Codex operation. Choose Check to see the current status.')
    } finally {
        if ($mutex) {
            $mutex.Dispose()
            $mutex = $null
        }
    }
}

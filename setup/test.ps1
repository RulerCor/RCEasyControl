[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Payload,
    [Parameter(Mandatory)][string]$WorkDirectory
)

$ErrorActionPreference = 'Stop'
$workParent = (Resolve-Path -LiteralPath $WorkDirectory).ProviderPath
$source = (Resolve-Path -LiteralPath $Payload).ProviderPath
if ($workParent -notmatch '^[A-Za-z]:\\' -or [IO.DriveInfo]::new($workParent.Substring(0, 3)).DriveType -ne 'Fixed') {
    throw 'Setup tests need a WorkDirectory on a local fixed drive.'
}
for ($directory = $workParent; $directory; $directory = [IO.Path]::GetDirectoryName($directory)) {
    $attributes = [IO.File]::GetAttributes($directory)
    if (($attributes -band [IO.FileAttributes]::ReparsePoint) -or !($attributes -band [IO.FileAttributes]::Directory)) {
        throw "Setup tests need ordinary directory ancestors. Path is $directory"
    }
}
$work = Join-Path $workParent ('t-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$build = Join-Path $PSScriptRoot 'build.ps1'
$captureName = 'RCEasyControl.Capture.dll'
$graphicsName = 'RCEasyControl.Graphics.dll'
$brandName = 'RCEasyControl.Brand.ico'
$uninstallerName = 'RCEasyControl-Uninstall.exe'
$maxUninstallerPath = 252
$timings = [Collections.Generic.List[object]]::new()

function Assert([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
}

function New-TestRoot([string]$Name) {
    return (New-Item -ItemType Directory -Path (Join-Path $work $Name)).FullName
}

function Get-AppRoot([string]$TestRoot) {
    return (Join-Path $TestRoot 'RCEasyControl-Isolated\LocalAppData\Programs\RCEasyControl')
}

function Get-Registration([string]$TestRoot) {
    $file = Join-Path $TestRoot 'RCEasyControl-Isolated\Uninstall.xml'
    return ([xml][IO.File]::ReadAllText($file)).RCEasyControl
}

function Assert-AppVersion([string]$TestRoot, [string]$Expected) {
    $receiptFile = Join-Path (Get-AppRoot $TestRoot) '.setup\current.xml'
    $receipt = ([xml][IO.File]::ReadAllText($receiptFile)).image
    Assert ($receipt.version -eq $Expected) "Expected receipt version $Expected"
    Assert ((Get-Registration $TestRoot).DisplayVersion -eq $Expected) "Expected registration version $Expected"
    Assert ($receipt.file.name -ccontains $captureName) 'The receipt does not list the standard capture DLL.'
    foreach ($file in $receipt.file) {
        $installed = Join-Path (Get-AppRoot $TestRoot) $file.name
        Assert ((Get-FileHash -LiteralPath $installed).Hash -eq $file.sha256) "Wrong installed hash for $($file.name)"
    }
}

function Assert-Graphics([string]$TestRoot, [string]$ExpectedHash) {
    $appRoot = Get-AppRoot $TestRoot
    $dll = Join-Path $appRoot $graphicsName
    $receipt = ([xml][IO.File]::ReadAllText((Join-Path $appRoot '.setup\current.xml'))).image
    $entry = @($receipt.file | Where-Object { $_.name -ceq $graphicsName })
    if ($ExpectedHash) {
        Assert ($entry.Count -eq 1 -and $entry[0].sha256 -ceq $ExpectedHash) 'Wrong graphics receipt entry.'
        Assert ((Get-FileHash -LiteralPath $dll).Hash -ceq $ExpectedHash) 'Wrong installed graphics DLL.'
    } else {
        Assert ($entry.Count -eq 0) 'A standard package claimed the graphics DLL.'
        Assert (!(Test-Path -LiteralPath $dll)) 'A standard package left an installed graphics DLL.'
    }
}

function Assert-Resources([string]$Exe, [string[]]$Names) {
    $expected = @('Setup.xaml', 'UiText.tsv') + @($Names | ForEach-Object { "Payload.$_" })
    $assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($Exe))
    $manifest = $assembly.GetManifestResourceNames()
    $difference = Compare-Object -ReferenceObject $expected -DifferenceObject $manifest -CaseSensitive
    Assert (!$difference) "Unexpected embedded resource list in $Exe."
    $translations = $assembly.GetManifestResourceStream('UiText.tsv')
    try {
        $embedded = (Get-FileHash -InputStream $translations).Hash
        Assert ($embedded -ceq $translationHash) "Unexpected embedded translations in $Exe."
    } finally { $translations.Dispose() }
}

function Invoke-Isolated([string]$Exe, [string]$TestRoot, [string]$Arguments, [int]$Expected, [string]$Case, [string]$ErrorPattern) {
    $info = [Diagnostics.ProcessStartInfo]::new($Exe, "--quiet --test-root `"$TestRoot`" $Arguments")
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardError = $true
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $process = [Diagnostics.Process]::Start($info)
    try {
        $errors = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(20000)) {
            $process.Kill()
            $process.WaitForExit()
            throw "$Case timed out."
        }
        $watch.Stop()
        $code = $process.ExitCode
        $stderr = $errors.Result
        if ($Expected -eq -2) { Assert ($code -ne 0) "$Case unexpectedly completed." }
        else { Assert ($code -eq $Expected) "$Case returned $code, expected $Expected. $stderr" }
        if ($ErrorPattern) { Assert ($stderr -match $ErrorPattern) "$Case returned an unexpected diagnostic. $stderr" }
        $timings.Add([pscustomobject]@{ Case = $Case; Exit = $code; Milliseconds = $watch.ElapsedMilliseconds })
    } finally { $process.Dispose() }
}

$longRootNameLength = $maxUninstallerPath - (Join-Path (Get-AppRoot $work) $uninstallerName).Length - 1
if ($longRootNameLength -lt 'foreign-gfx'.Length) {
    throw 'WorkDirectory is too deep for the setup fixtures. Pass a shorter local path to -WorkDirectory.'
}
[void](New-Item -ItemType Directory -Path $work)

$firstPayload = New-TestRoot 'payload-100-graphics'
$standardPayload = New-TestRoot 'payload-100-standard'
$secondPayload = New-TestRoot 'payload-101-standard'
$secondGraphicsPayload = New-TestRoot 'payload-101-graphics'
foreach ($directory in @($firstPayload, $standardPayload, $secondPayload, $secondGraphicsPayload)) {
    foreach ($name in @('RCEasyControl.exe', $captureName)) {
        Copy-Item -LiteralPath (Join-Path $source $name) -Destination $directory
    }
}
$sourceGraphics = Join-Path $source $graphicsName
$firstGraphics = Join-Path $firstPayload $graphicsName
if (Test-Path -LiteralPath $sourceGraphics -PathType Leaf) {
    Copy-Item -LiteralPath $sourceGraphics -Destination $firstGraphics
} else {
    [IO.File]::WriteAllText($firstGraphics, 'Optional graphics payload fixture')
}
$graphicsHash = (Get-FileHash -LiteralPath $firstGraphics).Hash
$secondGraphics = Join-Path $secondGraphicsPayload $graphicsName
[IO.File]::WriteAllText($secondGraphics, 'Optional graphics payload fixture, second version')
$secondGraphicsHash = (Get-FileHash -LiteralPath $secondGraphics).Hash
[IO.File]::WriteAllText((Join-Path $firstPayload 'README.md'), 'RCEasyControl release fixture 1.0.0')
[IO.File]::WriteAllText((Join-Path $secondPayload 'README.md'), 'RCEasyControl release fixture 1.0.1')
[IO.File]::WriteAllText((Join-Path $secondPayload 'THIRD-PARTY-NOTICES.txt'), 'License fixture')
Copy-Item -LiteralPath (Join-Path (Split-Path -Parent $PSScriptRoot) 'RCEasyControl.ico') -Destination (Join-Path $secondPayload $brandName)
[IO.File]::WriteAllText((Join-Path $firstPayload 'Connect-Codex.cmd'), '@rem RCEasyControl fixture')
[IO.File]::WriteAllText((Join-Path $firstPayload 'ignore.bin'), 'Unlisted fixture')
[IO.File]::WriteAllText((Join-Path $firstPayload 'RCEasyControl.Graphics.pdb'), 'Unlisted graphics companion fixture')

$first = Join-Path $work 'RCEasyControl-Setup-1.0.0-graphics-x64.exe'
$standard = Join-Path $work 'RCEasyControl-Setup-1.0.0-x64.exe'
$second = Join-Path $work 'RCEasyControl-Setup-1.0.1-x64.exe'
$secondWithGraphics = Join-Path $work 'RCEasyControl-Setup-1.0.1-graphics-x64.exe'
& $build -Payload $firstPayload -OutFile $first -Version 1.0.0 -WorkDirectory $work | Out-Null
& $build -Payload $standardPayload -OutFile $standard -Version 1.0.0 -WorkDirectory $work | Out-Null
& $build -Payload $secondPayload -OutFile $second -Version 1.0.1 -WorkDirectory $work | Out-Null
& $build -Payload $secondGraphicsPayload -OutFile $secondWithGraphics -Version 1.0.1 -WorkDirectory $work | Out-Null
$translationHash = (Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $PSScriptRoot) 'UiText.tsv')).Hash
Assert-Resources $first @('RCEasyControl.exe', $captureName, $graphicsName, 'README.md', 'Connect-Codex.cmd')
Assert-Resources $standard @('RCEasyControl.exe', $captureName)
Assert-Resources $second @('RCEasyControl.exe', $captureName, $brandName, 'README.md', 'THIRD-PARTY-NOTICES.txt')
Assert-Resources $secondWithGraphics @('RCEasyControl.exe', $captureName, $graphicsName)
$bytes = [IO.File]::ReadAllBytes($first)
$pe = [BitConverter]::ToInt32($bytes, 60)
Assert ([BitConverter]::ToUInt16($bytes, $pe + 4) -eq 0x8664) 'The installer must be Windows x64.'
Assert ([Diagnostics.FileVersionInfo]::GetVersionInfo($first).ProductVersion -eq '1.0.0') 'Wrong build version.'

$invalidGraphics = Join-Path $standardPayload $graphicsName
[IO.File]::WriteAllBytes($invalidGraphics, [byte[]]@())
$invalid = Join-Path $work 'RCEasyControl-Setup-InvalidFixture-x64.exe'
try {
    & $build -Payload $standardPayload -OutFile $invalid -WorkDirectory $work | Out-Null
    throw 'Build accepted an empty graphics DLL.'
} catch {
    if ($_.Exception.Message -ne "Empty payload file: $graphicsName") { throw }
}
Assert (!(Test-Path -LiteralPath $invalid)) 'Invalid build wrote an installer.'

$sandbox = New-TestRoot 'rt & cfg'
$app = Get-AppRoot $sandbox
$start = Join-Path $sandbox 'RCEasyControl-Isolated\StartMenu\Programs\RCEasyControl.lnk'
$desktop = Join-Path $sandbox 'RCEasyControl-Isolated\Desktop\RCEasyControl.lnk'
$pinned = (New-Item -ItemType Directory -Path (Join-Path $sandbox 'RCEasyControl-Isolated\TaskBar') -Force).FullName
$pin = Join-Path $pinned 'RCEasyControl pinned.lnk'
$foreignPin = Join-Path $pinned 'Windows Notepad.lnk'
$hive = Join-Path $sandbox 'RCEasyControl-Isolated\Uninstall.xml'
$uninstaller = Join-Path $app $uninstallerName
$settings = Join-Path $app 'settings.keep'
$graphics = Join-Path $app $graphicsName

Invoke-Isolated $first $sandbox '--desktop' 0 'Fresh install with graphics and desktop shortcut'
Assert-AppVersion $sandbox '1.0.0'
Assert-Graphics $sandbox $graphicsHash
Assert ((Test-Path -LiteralPath $start) -and (Test-Path -LiteralPath $desktop)) 'Shortcut missing.'
Assert (!(Test-Path -LiteralPath (Join-Path $app 'ignore.bin'))) 'An unlisted file was installed.'
Assert (!(Test-Path -LiteralPath (Join-Path $app 'RCEasyControl.Graphics.pdb'))) 'An unlisted graphics companion was installed.'
Assert ((Get-FileHash -LiteralPath $uninstaller).Hash -eq (Get-FileHash -LiteralPath $first).Hash) 'Wrong uninstall image.'
function Use-Link([string]$Path, [scriptblock]$Call) {
    $shell = New-Object -ComObject WScript.Shell
    try {
        $link = $shell.CreateShortcut($Path)
        try { & $Call $link }
        finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($link) }
    } finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell) }
}
function Assert-LinkIcon([string]$Path, [string]$Name) {
    Use-Link $Path { param($link)
        Assert ($link.TargetPath -ieq (Join-Path $app 'RCEasyControl.exe')) 'Wrong shortcut target.'
        Assert (($link.IconLocation -replace ',\s*0$', '') -ieq (Join-Path $app $Name)) "Wrong icon for $Path."
        if ($Path -eq $pin) { Assert ($link.Description -eq 'My pinned RCEasyControl') 'Pin metadata changed.' }
    }
}
foreach ($path in @($start, $desktop)) { Assert-LinkIcon $path 'RCEasyControl.exe' }
Copy-Item -LiteralPath $start -Destination $pin
Use-Link $pin { param($link) $link.Description = 'My pinned RCEasyControl'; $link.Save() }
Use-Link $foreignPin { param($link) $link.TargetPath = (Join-Path $env:WINDIR 'notepad.exe'); $link.Save() }
$foreignPinHash = (Get-FileHash -LiteralPath $foreignPin).Hash
[IO.File]::WriteAllText($settings, 'RCEasyControl user settings fixture')

[IO.File]::Delete($graphics)
Invoke-Isolated $first $sandbox '' 0 'Repair a missing graphics DLL'
Assert-Graphics $sandbox $graphicsHash

$lock = [IO.File]::Open($graphics, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
try {
    Invoke-Isolated $second $sandbox '' 3 'Block update while graphics DLL is in use'
} finally { $lock.Dispose() }

Invoke-Isolated $second $sandbox '--no-desktop --test-fault after-files' 1 'Recover after injected write failure'
Assert-AppVersion $sandbox '1.0.0'
Assert-Graphics $sandbox $graphicsHash
Assert (Test-Path -LiteralPath $desktop) 'Failure removed the old desktop shortcut.'
Invoke-Isolated $second $sandbox '--test-fault interrupt' -2 'Interrupt after applying files and registrations'
Assert (Test-Path -LiteralPath (Join-Path $app '.setup\pending\journal.xml')) 'Interrupted transaction journal missing.'
Invoke-Isolated $first $sandbox '' 0 'Recover interrupted transaction and repair'
Assert-AppVersion $sandbox '1.0.0'
Assert-Graphics $sandbox $graphicsHash

Invoke-Isolated $second $sandbox '' 0 'Update while preserving desktop choice'
Assert-AppVersion $sandbox '1.0.1'
Assert-Graphics $sandbox
Assert (!(Test-Path -LiteralPath (Join-Path $app 'Connect-Codex.cmd'))) 'Stale optional file survived the update.'
Assert ([IO.File]::ReadAllText((Join-Path $app 'THIRD-PARTY-NOTICES.txt')) -ceq 'License fixture') 'The update lost the third-party notice.'
Assert (Test-Path -LiteralPath $desktop) 'Update changed desktop choice.'
foreach ($path in @($start, $desktop, $pin)) { Assert-LinkIcon $path $brandName }
Assert ((Get-FileHash -LiteralPath $foreignPin).Hash -eq $foreignPinHash) 'Update changed an unrelated taskbar pin.'
Assert ((Get-Registration $sandbox).DisplayIcon -eq ('"{0}",0' -f (Join-Path $app $brandName))) 'Wrong uninstall entry icon.'
Invoke-Isolated $first $sandbox '' 4 'Reject accidental downgrade'
Invoke-Isolated $second $sandbox '--no-desktop' 0 'Same-version repair without desktop shortcut'
Assert (!(Test-Path -LiteralPath $desktop)) 'Desktop shortcut was not removed.'
Assert-Graphics $sandbox
Copy-Item -LiteralPath $firstGraphics -Destination $graphics
Invoke-Isolated $second $sandbox '--rollback' 4 'Reject rollback over an unowned graphics DLL with matching bytes'
Assert-AppVersion $sandbox '1.0.1'
Assert ((Get-FileHash -LiteralPath $graphics).Hash -ceq $graphicsHash) 'Rollback changed an unowned graphics DLL.'
[IO.File]::Delete($graphics)
Invoke-Isolated $second $sandbox '--rollback' 0 'Rollback to previous version'
Assert-AppVersion $sandbox '1.0.0'
Assert-Graphics $sandbox $graphicsHash
Assert (Test-Path -LiteralPath (Join-Path $app 'Connect-Codex.cmd')) 'Rollback did not restore the optional file.'
Assert (!(Test-Path -LiteralPath (Join-Path $app 'THIRD-PARTY-NOTICES.txt'))) 'Rollback kept a notice from a different build.'
Assert (!(Test-Path -LiteralPath $desktop)) 'Rollback changed desktop choice.'
foreach ($path in @($start, $pin)) { Assert-LinkIcon $path 'RCEasyControl.exe' }
Invoke-Isolated $second $sandbox '--rollback' 0 'Swap back to version 1.0.1'
Assert-AppVersion $sandbox '1.0.1'
Assert-Graphics $sandbox

$registered = Get-Registration $sandbox
Assert ($registered.UninstallString -eq "`"$uninstaller`" --uninstall --test-root `"$sandbox`"") 'Non-isolated uninstall command.'
Assert ($registered.QuietUninstallString -eq ($registered.UninstallString + ' --quiet')) 'Wrong quiet uninstall command.'
$wrongRoot = New-TestRoot 'wrong-root'
Invoke-Isolated $uninstaller $wrongRoot '' 4 'Reject installed uninstaller in a different isolation scope'
Invoke-Isolated $uninstaller $sandbox '' 0 'Uninstall from installed executable'
foreach ($expectedGone in @($start, $desktop, $hive, $uninstaller, (Join-Path $app 'RCEasyControl.exe'),
        (Join-Path $app $captureName), $graphics, (Join-Path $app $brandName), (Join-Path $app 'README.md'), (Join-Path $app '.setup\current.xml'),
        (Join-Path $app '.setup\previous\manifest.xml'))) {
    Assert (!(Test-Path -LiteralPath $expectedGone)) "Uninstall left $expectedGone"
}
function Assert-NoRetiredFiles([string]$AppRoot) {
    $control = Join-Path $AppRoot '.setup'
    for ($attempt = 0; $attempt -lt 40; $attempt++) {
        if (!(Get-ChildItem -LiteralPath $control -Filter 'retired-*' -File -Force | Select-Object -First 1)) { return }
        Start-Sleep -Milliseconds 100
    }
    throw 'Uninstall executable was not cleaned up.'
}
Assert-NoRetiredFiles $app
Assert ([IO.File]::ReadAllText($settings) -eq 'RCEasyControl user settings fixture') 'User settings changed.'
Invoke-Isolated $first $sandbox '' 0 'Reinstall beside retained settings'
Assert-AppVersion $sandbox '1.0.0'
Assert-Graphics $sandbox $graphicsHash
Assert (!(Test-Path -LiteralPath $desktop)) 'Fresh install must default to no desktop shortcut.'

$variants = New-TestRoot 'gfx-types'
$variantGraphics = Join-Path (Get-AppRoot $variants) $graphicsName
Invoke-Isolated $standard $variants '' 0 'Fresh install without graphics'
Assert-Graphics $variants
Invoke-Isolated $first $variants '--test-fault after-files' 1 'Recover failed addition of graphics DLL'
Assert-AppVersion $variants '1.0.0'
Assert-Graphics $variants
Invoke-Isolated $first $variants '' 0 'Add graphics with the same-version package'
Assert-Graphics $variants $graphicsHash
Invoke-Isolated $standard $variants '' 0 'Remove graphics with the same-version package'
Assert-Graphics $variants
Invoke-Isolated $secondWithGraphics $variants '' 0 'Add graphics during an update from the standard package'
Assert-AppVersion $variants '1.0.1'
Assert-Graphics $variants $secondGraphicsHash
Invoke-Isolated $secondWithGraphics $variants '--rollback' 0 'Rollback from graphics to the standard package'
Assert-AppVersion $variants '1.0.0'
Assert-Graphics $variants
Invoke-Isolated $first $variants '' 0 'Reinstall the optional graphics DLL'
Invoke-Isolated $secondWithGraphics $variants '' 0 'Replace the owned graphics DLL during update'
Assert-AppVersion $variants '1.0.1'
Assert-Graphics $variants $secondGraphicsHash
Invoke-Isolated $secondWithGraphics $variants '--rollback' 0 'Restore the previous graphics DLL during rollback'
Assert-AppVersion $variants '1.0.0'
Assert-Graphics $variants $graphicsHash
Invoke-Isolated $first $variants '--uninstall' 0 'Uninstall the owned graphics DLL'
Assert (!(Test-Path -LiteralPath $variantGraphics)) 'Uninstall left an owned graphics DLL.'

$foreignGraphicsRoot = New-TestRoot 'foreign-gfx'
$foreignGraphics = Join-Path (Get-AppRoot $foreignGraphicsRoot) $graphicsName
Invoke-Isolated $standard $foreignGraphicsRoot '' 0 'Install standard package for collision checks'
Copy-Item -LiteralPath $firstGraphics -Destination $foreignGraphics
Invoke-Isolated $first $foreignGraphicsRoot '' 4 'Refuse to adopt an unowned graphics DLL with matching bytes'
Invoke-Isolated $standard $foreignGraphicsRoot '' 0 'Repair standard installation beside an unowned graphics DLL'
Invoke-Isolated $second $foreignGraphicsRoot '' 0 'Update standard installation beside an unowned graphics DLL'
Invoke-Isolated $second $foreignGraphicsRoot '--uninstall' 0 'Uninstall standard package beside an unowned graphics DLL'
Assert ((Get-FileHash -LiteralPath $foreignGraphics).Hash -ceq $graphicsHash) 'Standard setup changed an unowned graphics DLL.'
Assert (!(Test-Path -LiteralPath (Join-Path (Get-AppRoot $foreignGraphicsRoot) $captureName))) 'Standard setup did not uninstall the owned capture DLL.'

$tampered = New-TestRoot 'changed-gfx'
$tamperedGraphics = Join-Path (Get-AppRoot $tampered) $graphicsName
Invoke-Isolated $first $tampered '' 0 'Install graphics package for checksum checks'
[IO.File]::WriteAllText($tamperedGraphics, 'Replaced graphics file fixture')
Invoke-Isolated $first $tampered '' 4 'Refuse to repair over a replaced graphics DLL'
Invoke-Isolated $second $tampered '' 4 'Refuse to remove a replaced graphics DLL during update'
Invoke-Isolated $first $tampered '--uninstall' 4 'Refuse to uninstall a replaced graphics DLL'
Assert ([IO.File]::ReadAllText($tamperedGraphics) -ceq 'Replaced graphics file fixture') 'Setup changed a replaced graphics DLL.'

$previousGraphics = New-TestRoot 'prev-gfx'
Invoke-Isolated $first $previousGraphics '' 0 'Install graphics package for rollback checksum checks'
Invoke-Isolated $second $previousGraphics '' 0 'Save graphics in previous-version snapshot'
$snapshotGraphics = Join-Path (Get-AppRoot $previousGraphics) ".setup\previous\$graphicsName"
[IO.File]::WriteAllText($snapshotGraphics, 'Replaced graphics snapshot fixture')
Invoke-Isolated $second $previousGraphics '--rollback' 4 'Reject replaced graphics DLL in rollback snapshot'
Assert ([IO.File]::ReadAllText($snapshotGraphics) -ceq 'Replaced graphics snapshot fixture') 'Setup changed the replaced snapshot DLL.'
[IO.File]::Delete($snapshotGraphics)
Invoke-Isolated $second $previousGraphics '--rollback' 4 'Reject missing graphics DLL in rollback snapshot'
Assert-AppVersion $previousGraphics '1.0.1'
Assert-Graphics $previousGraphics

$foreign = New-TestRoot 'foreign'
$foreignApp = Get-AppRoot $foreign
[void][IO.Directory]::CreateDirectory($foreignApp)
$foreignFile = Join-Path $foreignApp 'RCEasyControl.exe'
[IO.File]::WriteAllText($foreignFile, 'Foreign executable fixture')
Invoke-Isolated $first $foreign '' 4 'Reject foreign application directory'
Assert ([IO.File]::ReadAllText($foreignFile) -eq 'Foreign executable fixture') 'Foreign file changed.'

$junction = New-TestRoot 'junction'
$outside = New-TestRoot 'junction-to'
$parent = Join-Path $junction 'RCEasyControl-Isolated\LocalAppData'
[void][IO.Directory]::CreateDirectory($parent)
New-Item -ItemType Junction -Path (Join-Path $parent 'Programs') -Target $outside | Out-Null
Invoke-Isolated $first $junction '' 4 'Reject junction in install path'
Assert (@(Get-ChildItem -LiteralPath $outside -Force).Count -eq 0) 'Junction target was modified.'

$linked = New-TestRoot 'hardlink'
Invoke-Isolated $first $linked '' 0 'Prepare hard-link fixture'
$linkedApp = Join-Path (Get-AppRoot $linked) 'RCEasyControl.exe'
$anchor = Join-Path $linked 'anchor.exe'
[IO.File]::Move($linkedApp, $anchor)
New-Item -ItemType HardLink -Path $linkedApp -Target $anchor | Out-Null
Invoke-Isolated $first $linked '--uninstall' 4 'Reject hard-linked installed file'
Assert ((Test-Path -LiteralPath $linkedApp) -and (Test-Path -LiteralPath $anchor)) 'Hard link fixture changed.'

$collision = New-TestRoot 'link-clash'
$foreignLink = Join-Path $collision 'RCEasyControl-Isolated\StartMenu\Programs\RCEasyControl.lnk'
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($foreignLink))
[IO.File]::WriteAllText($foreignLink, 'Foreign shortcut fixture')
Invoke-Isolated $first $collision '' 4 'Reject foreign Start menu shortcut'
Assert ([IO.File]::ReadAllText($foreignLink) -eq 'Foreign shortcut fixture') 'Foreign shortcut changed.'

$busyPayload = New-TestRoot 'busy-payload'
$busySource = Join-Path $work 'Busy.cs'
[IO.File]::WriteAllText($busySource, @'
using System;
using System.IO;
using System.Threading;
static class Busy
{
    static void Main(string[] args)
    {
        File.WriteAllText(args[0], "RCEasyControl test process is ready.");
        Thread.Sleep(TimeSpan.FromSeconds(30));
    }
}
'@)
$busyExe = Join-Path $busyPayload 'RCEasyControl.exe'
. (Join-Path $PSScriptRoot 'compiler.ps1')
$compiler = Get-SetupCompiler
& $compiler /nologo /noconfig /nostdlib+ /platform:x64 /target:winexe `
    "/r:$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\mscorlib.dll" "/out:$busyExe" $busySource
Assert ($LASTEXITCODE -eq 0) 'Could not compile the windowless busy fixture.'
Copy-Item -LiteralPath (Join-Path $source $captureName) -Destination $busyPayload
$busySetup = Join-Path $work 'RCEasyControl-Setup-BusyFixture-x64.exe'
& $build -Payload $busyPayload -OutFile $busySetup -Version 1.0.0 -WorkDirectory $work | Out-Null
$busyRoot = New-TestRoot 'busy'
Invoke-Isolated $busySetup $busyRoot '' 0 'Install windowless busy fixture'
$busyReady = Join-Path $busyRoot 'ready'
$busyStart = [Diagnostics.ProcessStartInfo]::new((Join-Path (Get-AppRoot $busyRoot) 'RCEasyControl.exe'), "`"$busyReady`"")
$busyStart.UseShellExecute = $false
$busyStart.CreateNoWindow = $true
$busyProcess = [Diagnostics.Process]::Start($busyStart)
try {
    for ($attempt = 0; $attempt -lt 30 -and !(Test-Path -LiteralPath $busyReady); $attempt++) {
        Start-Sleep -Milliseconds 100
    }
    Assert (Test-Path -LiteralPath $busyReady) 'The windowless fixture did not start.'
    Invoke-Isolated $second $busyRoot '' 3 'Block update while the app runs'
    Invoke-Isolated $busySetup $busyRoot '--uninstall' 3 'Block uninstall while the app runs'
} finally {
    if (!$busyProcess.HasExited) { $busyProcess.Kill() }
    $busyProcess.WaitForExit()
    $busyProcess.Dispose()
}
Invoke-Isolated $second $busyRoot '' 0 'Update after the app closes'

$longRootName = 'p' * $longRootNameLength
$overlongRoot = New-TestRoot ($longRootName + 'x')
Invoke-Isolated $first $overlongRoot '--desktop' 4 'Reject an unlaunchable uninstaller path before writing' '252'
Assert (!(Get-ChildItem -LiteralPath $overlongRoot -Force)) 'Path rejection modified the test root.'

$longRoot = New-TestRoot $longRootName
$longApp = Get-AppRoot $longRoot
$longUninstaller = Join-Path $longApp $uninstallerName
$longSnapshot = Join-Path $longApp ".setup\pending\after\$uninstallerName"
Assert ($longUninstaller.Length -eq $maxUninstallerPath -and $longSnapshot.Length -gt 259) 'Wrong long-path fixture.'
Invoke-Isolated $first ('\\?\' + $longRoot) '--desktop' 4 'Reject a caller-supplied extended path prefix'
Assert (!(Get-ChildItem -LiteralPath $longRoot -Force)) 'Prefix rejection modified the test root.'
Invoke-Isolated $first $longRoot '--desktop' 0 'Install with a snapshot beyond MAX_PATH'
Assert-AppVersion $longRoot '1.0.0'
Invoke-Isolated $second $longRoot '--test-fault interrupt' -2 'Interrupt a long-path update'
Assert (Test-Path -LiteralPath (Join-Path $longApp '.setup\pending\journal.xml')) 'Long-path transaction journal missing.'
Assert-AppVersion $longRoot '1.0.1'
Invoke-Isolated $second $longRoot '' 0 'Recover the long-path transaction and update'
Assert-AppVersion $longRoot '1.0.1'
Invoke-Isolated $second $longRoot '--rollback' 0 'Roll back using the long-path snapshot'
Assert-AppVersion $longRoot '1.0.0'
Assert-Graphics $longRoot $graphicsHash
Invoke-Isolated $longUninstaller $longRoot '' 0 'Run the uninstaller at the executable path limit'
Assert (!(Test-Path -LiteralPath $longUninstaller)) 'Long-path uninstall left the uninstaller.'
Assert-NoRetiredFiles $longApp

$timings | Format-Table -AutoSize
"RCEasyControl isolation checks passed. Test workspace is $work"

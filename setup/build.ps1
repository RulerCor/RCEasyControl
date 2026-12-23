[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Payload,
    [Parameter(Mandatory)][string]$OutFile,
    [string]$Version = '1.3.8',
    [string]$WorkDirectory
)

$ErrorActionPreference = 'Stop'
if ($Version -cnotmatch '^(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})$' -or
    @($Version.Split('.') | Where-Object { [int]$_ -gt 65534 }).Count) {
    throw 'Version must be MAJOR.MINOR.PATCH with components from 0 to 65534.'
}

function Get-LocalPath([string]$Path) {
    $resolved = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    if ($resolved -notmatch '^[A-Za-z]:\\' -or [IO.DriveInfo]::new($resolved.Substring(0, 3)).DriveType -ne 'Fixed') {
        throw "Expected a path on a local fixed drive. Path is $resolved"
    }
    for ($part = $resolved; $part; $part = [IO.Path]::GetDirectoryName($part)) {
        try {
            if ([IO.File]::GetAttributes($part) -band [IO.FileAttributes]::ReparsePoint) {
                throw "Reparse points are unsupported. Path is $part"
            }
        } catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {}
    }
    return $resolved
}

$payloadPath = Get-LocalPath $Payload
if (![IO.Directory]::Exists($payloadPath)) { throw 'Payload must be a flat directory.' }
$artwork = Get-LocalPath (Join-Path (Split-Path -Parent $PSScriptRoot) 'assets/strata.jpg')
if (![IO.File]::Exists($artwork) -or (Get-Item -LiteralPath $artwork).Length -eq 0) {
    throw 'Expected the installer artwork at assets/strata.jpg.'
}
$output = Get-LocalPath $OutFile
if ([IO.Path]::GetExtension($output) -ine '.exe') { throw 'OutFile must end in .exe.' }
if ($output.StartsWith($payloadPath.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'OutFile must be outside Payload.'
}
$outputDir = [IO.Path]::GetDirectoryName($output)
if (!$WorkDirectory) { $WorkDirectory = $outputDir }
$scratchParent = Get-LocalPath $WorkDirectory
$scratch = [IO.Path]::Combine($scratchParent, '.rceb-' + [Guid]::NewGuid().ToString('N'))

$required = @('RCEasyControl.exe', 'RCEasyControl.Capture.dll')
$files = $required + @('RCEasyControl.Graphics.dll', 'RCEasyControl.Brand.ico', 'README.md', 'Connect-Codex.cmd', 'THIRD-PARTY-NOTICES.txt')
$included = foreach ($name in $files) {
    $candidate = Get-LocalPath (Join-Path $payloadPath $name)
    if ([IO.File]::Exists($candidate)) {
        if ((Get-Item -LiteralPath $candidate).Length -eq 0) { throw "Empty payload file: $name" }
        $name
    } elseif ($name -in $required -or [IO.Directory]::Exists($candidate)) {
        throw "Expected a payload file named $name."
    }
}

. (Join-Path $PSScriptRoot 'compiler.ps1')
$compiler = Get-SetupCompiler
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'

try {
    [void][IO.Directory]::CreateDirectory($scratch)
    $versionSource = Join-Path $scratch 'Version.cs'
    [IO.File]::WriteAllText($versionSource, @"
using System.Reflection;
using System.Runtime.Versioning;
[assembly: AssemblyTitle("RCEasyControl Setup")]
[assembly: AssemblyDescription("RCEasyControl per-user installer")]
[assembly: AssemblyProduct("RCEasyControl")]
[assembly: AssemblyVersion("$Version.0")]
[assembly: AssemblyFileVersion("$Version.0")]
[assembly: AssemblyInformationalVersion("$Version")]
[assembly: TargetFramework(".NETFramework,Version=v4.8")]
"@)
    $icon = Join-Path $scratch 'RCEasyControl.ico'
    & (Join-Path $PSScriptRoot 'icon.ps1') -OutFile $icon
    $identity = Join-Path $scratch 'app.manifest'
    $template = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'app.manifest'))
    [IO.File]::WriteAllText($identity, $template.Replace('version="1.0.0.0"', "version=`"$Version.0`""))
    $binary = Join-Path $scratch 'RCEasyControl-Setup.exe'
    $refs = @('mscorlib', 'System', 'System.Core', 'System.Xaml', 'System.Xml', 'System.Xml.Linq', 'Microsoft.CSharp') |
        ForEach-Object { "/r:$framework\$_.dll" }
    $refs += @('PresentationFramework', 'PresentationCore', 'WindowsBase') |
        ForEach-Object { "/r:$framework\WPF\$_.dll" }
    $resources = foreach ($name in $included) {
        $source = Join-Path $payloadPath $name
        $copy = Join-Path $scratch $name
        [IO.File]::Copy($source, $copy)
        "/resource:`"$copy`",Payload.$name"
    }
    $response = Join-Path $scratch 'compiler.rsp'
    $arguments = @('/nologo', '/nostdlib+', '/target:winexe', '/platform:x64', '/optimize+', '/codepage:65001',
        "/out:`"$binary`"", "/win32icon:`"$icon`"", "/win32manifest:`"$identity`"",
        "/resource:`"$PSScriptRoot\Setup.xaml`",Setup.xaml",
        "/resource:`"$artwork`",Setup.Strata.jpg")
    $arguments += $refs | ForEach-Object { '"' + $_ + '"' }
    # Response-file quoting applies to the paths, not the resource identifiers.
    $arguments += $resources
    $arguments += @($versionSource, 'Program.cs', 'Installer.cs', 'Integration.cs', 'SafeFiles.cs') |
        ForEach-Object {
            if ([IO.Path]::IsPathRooted($_)) { '"' + $_ + '"' }
            else { '"' + (Join-Path $PSScriptRoot $_) + '"' }
        }
    [IO.File]::WriteAllLines($response, $arguments, [Text.UTF8Encoding]::new($true))
    & $compiler /noconfig "@$response"
    if ($LASTEXITCODE -ne 0) { throw "Setup compilation failed ($LASTEXITCODE)." }

    [void][IO.Directory]::CreateDirectory($outputDir)
    $output = Get-LocalPath $output
    if ([IO.File]::Exists($output)) {
        $existing = [Diagnostics.FileVersionInfo]::GetVersionInfo($output)
        if ($existing.ProductName -cne 'RCEasyControl' -or $existing.OriginalFilename -cne 'RCEasyControl-Setup.exe') {
            throw 'OutFile is occupied by a different file.'
        }
    }
    [IO.File]::Copy($binary, $output, $true)
    Get-Item -LiteralPath $output
} finally {
    if ([IO.Directory]::Exists($scratch)) {
        # Only unlink the fixed build filenames created in this unique directory.
        [void](Get-LocalPath $scratch)
        foreach ($name in ($files + @('Version.cs', 'app.manifest', 'RCEasyControl.ico', 'RCEasyControl-Setup.exe', 'compiler.rsp'))) {
            [IO.File]::Delete((Join-Path $scratch $name))
        }
        [IO.Directory]::Delete($scratch)
    }
}

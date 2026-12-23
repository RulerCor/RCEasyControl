[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutDir,
    [string]$Compiler
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$fx = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
if (!$Compiler) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path -LiteralPath $vswhere -PathType Leaf) {
        $Compiler = & $vswhere -latest -products '*' -find 'MSBuild\Current\Bin\Roslyn\csc.exe' |
            Select-Object -First 1
    }
}
$frameworkCompiler = Join-Path $fx 'csc.exe'
if (!$Compiler -or !(Test-Path -LiteralPath $Compiler -PathType Leaf) -or
    !(Test-Path -LiteralPath $frameworkCompiler -PathType Leaf)) {
    throw 'Install .NET Framework 4.8 and Visual Studio Roslyn, or pass -Compiler.'
}
if (Test-Path -LiteralPath $OutDir) { throw 'Choose a new output directory.' }
$output = (New-Item -ItemType Directory -Path $OutDir).FullName
$references = @('PresentationFramework', 'PresentationCore', 'WindowsBase', 'UIAutomationTypes') |
    ForEach-Object { "/r:$fx\WPF\$_.dll" }
$sources = @(
    (Join-Path $root 'VoiceSettings.cs'),
    (Join-Path $root 'UiText.cs'),
    (Join-Path $PSScriptRoot 'VoiceSettingsChoiceChecks.cs'),
    (Join-Path $PSScriptRoot 'VoiceChoiceDialogs.cs')
)

# Compile only the settings partial and the isolated harness. No native components are built.
& $Compiler /nologo /deterministic+ /platform:x64 /langversion:latest /codepage:65001 /r:System.Xaml.dll `
    /r:System.Net.Http.dll "/resource:$root\UiText.tsv,UiText.tsv" "/out:$output\VoiceSettingsChoiceChecks.exe" @references @sources
if ($LASTEXITCODE) { throw 'VoiceSettingsChoiceChecks build failed.' }

& $frameworkCompiler /nologo /platform:x64 "/out:$output\PrivateRun.exe" (Join-Path $PSScriptRoot 'PrivateRun.cs')
if ($LASTEXITCODE) { throw 'PrivateRun build failed.' }

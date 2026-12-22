[CmdletBinding()]
param([switch]$ManagedOnly,[switch]$Tests,[switch]$Core,[string]$OutDir="bin",[string]$TestMain,[string[]]$TestSources)
$ErrorActionPreference='Stop'
Set-Location -LiteralPath $PSScriptRoot
$Output=New-Item -ItemType Directory -Force -Path $OutDir
$vs=Get-Item -Path "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -ErrorAction SilentlyContinue
if($vs){$root=& $vs.FullName -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath}
if(!$root){$root="${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022\BuildTools"}
$env:RC_VC_HOME=$root
if (!$ManagedOnly) {
    & .\native.cmd $Output.FullName
    if ($LASTEXITCODE) {throw 'Native build failed'}
}
$fx="$env:windir\Microsoft.NET\Framework64\v4.0.30319"
$csc="$root\MSBuild\Current\Bin\Roslyn\csc.exe"
$meta=Get-ChildItem -Path "${env:ProgramFiles(x86)}\Windows Kits\10\UnionMetadata\10.*\Windows.winmd" | Sort-Object { [version]$_.Directory.Name } -Descending | Select-Object -First 1
$speech=Get-ChildItem -Path "$env:windir\Microsoft.NET\assembly\GAC_MSIL\System.Speech\v4*\System.Speech.dll" | Select-Object -First 1
if(!(Test-Path $csc) -or !$meta -or !$speech){throw 'Install VS C++ build tools, Windows SDK and .NET Framework 4.8.'}
$refs=@('UIAutomationClient','UIAutomationTypes','PresentationFramework','PresentationCore','WindowsBase') | ForEach-Object { "/r:$fx\WPF\$_.dll" }
$refs+=@("/r:$($speech.FullName)","/r:$($meta.FullName)","/r:$fx\System.Runtime.WindowsRuntime.dll","/r:$fx\System.Runtime.InteropServices.WindowsRuntime.dll","/r:$fx\System.Runtime.dll")
$target='RCEasyControl.exe'
$extra=@('/target:winexe','/resource:Panel.xaml,Panel.xaml','/resource:Lesson.xaml,Lesson.xaml','/win32icon:RCEasyControl.ico','/win32manifest:app.manifest')
$files=@(Get-ChildItem -File -Filter *.cs | ForEach-Object Name)
if($Core){
    $target="Core.dll";$extra=@('/target:library')
    $files=@("TraceBook.cs","Desktop.cs","GraphicsBridge.cs","CaptureLifetime.cs","DirectView.cs","Vision.cs","VisualDelta.cs","ActivityJournal.cs","Ledger.cs","TargetKeys.cs","ControlLease.cs","WindowQueue.cs","JpegDataUrl.cs","Planner.cs","ModelCatalog.cs","Pointer.cs","Ocr.cs","Voice.cs","VoiceFlow.cs","Spoken.cs","StreamingVoice.cs","StreamingWorker.cs","VoicePack.cs","TargetSignals.cs","Session.cs","FollowPoint.cs","Assisted.cs","Runbook.cs","Mcp.cs")
} elseif($Tests){
    $target='Integration.exe';$extra+='/main:Integration';$files+='tests\Integration.cs'
} elseif($TestMain){
    $target="$TestMain.exe";$extra=@('/target:exe',"/main:$TestMain",'/resource:Panel.xaml,Panel.xaml','/resource:Lesson.xaml,Lesson.xaml','/win32manifest:app.manifest')
    $files+=$TestSources
    if($TestMain -eq "DesktopChecks"){$extra+="/define:DESKTOP_CHECKS"}
    if($TestMain -in "AutoFlowChecks","ContextHintChecks"){$refs+="/r:$fx\WPF\UIAutomationProvider.dll"}
}
if (!$Core) {
    if (Test-Path -LiteralPath 'assets/strata.jpg') { $extra += '/resource:assets/strata.jpg,Strata.jpg' }
    if (Test-Path -LiteralPath 'RCEasyControl.ico') { $extra += '/resource:RCEasyControl.ico,Brand.ico' }
}
& $csc /nologo /deterministic+ /platform:x64 /langversion:latest /optimize+ /codepage:65001 "/out:$($Output.FullName)\$target" @extra /r:Accessibility.dll /r:System.Web.Extensions.dll /r:System.Security.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.Xaml.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Net.Http.dll @refs @files
if($LASTEXITCODE){throw 'Managed build failed'}

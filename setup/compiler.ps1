function Get-SetupCompiler {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path -LiteralPath $vswhere -PathType Leaf) {
        $compiler = & $vswhere -latest -products '*' -version '[17.0,18.0)' -requires Microsoft.Component.MSBuild `
            -find 'MSBuild\Current\Bin\Roslyn\csc.exe' | Select-Object -First 1
        if ($compiler) { return $compiler }
    }
    throw 'Install Visual Studio 2022 or Build Tools 2022 with the MSBuild component.'
}

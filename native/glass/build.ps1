#requires -Version 7.0
param([Parameter(Mandatory)][string]$OutDir)
$ErrorActionPreference = 'Stop'
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'MSVC x64 build tools are required' }
$env:Path = "$env:SystemRoot\System32;$env:SystemRoot;$env:SystemRoot\System32\Wbem;$PSHOME"
& "$vs\Common7\Tools\Launch-VsDevShell.ps1" -Arch amd64 -HostArch amd64 -SkipAutomaticLocation | Out-Null
$out = [IO.Directory]::CreateDirectory($OutDir).FullName
Push-Location $out
try {
    foreach ($entry in 'Vertex','Prefilter','Horizontal','Geometry','Material','CloseLens','Pattern','Compare') {
        $profile = if ($entry -eq 'Vertex') { 'vs_5_0' } else { 'ps_5_0' }
        & fxc.exe /nologo /O3 /WX /T $profile /E $entry /Vn "g_$entry" /Fh "$entry.h" "$PSScriptRoot/Glass.hlsl"
        if ($LASTEXITCODE) { throw "Cannot compile $entry" }
    }
    & cl.exe /nologo /LD /MT /std:c++20 /EHsc /O2 /W4 /WX /Gy /I. "$PSScriptRoot/Glass.cpp" /link /OUT:StatusGlass.dll /OPT:REF /OPT:ICF d3d11.lib dxgi.lib user32.lib gdi32.lib
    if ($LASTEXITCODE) { throw 'Cannot build StatusGlass' }
} finally { Pop-Location }

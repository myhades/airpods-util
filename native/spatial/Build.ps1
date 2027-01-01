param([string]$Sdk='10.0.26100.0')
$ErrorActionPreference='Stop'
. "$PSScriptRoot\..\common.ps1"
Import-Msvc $Sdk
$out = Join-Path $PSScriptRoot '..\..\.build\spatial-apo'
New-Item -ItemType Directory -Force $out | Out-Null
Push-Location $out
try {
    cl /nologo /std:c++20 /permissive- /W4 /WX /O2 /EHsc /MT /guard:cf /LD "$PSScriptRoot\Endpoint.cpp" ole32.lib uuid.lib /link /guard:cf /export:DllGetClassObject,PRIVATE /export:DllCanUnloadNow,PRIVATE
    if ($LASTEXITCODE) { throw 'APO build failed' }
    cl /nologo /std:c++20 /O2 /EHsc /MT "$PSScriptRoot\Smoke.cpp" ole32.lib uuid.lib audiomediatypecrt.lib /link /nodefaultlib:atls.lib /manifest:embed "/manifestinput:$PSScriptRoot\Smoke.manifest"
    if ($LASTEXITCODE) { throw 'APO smoke build failed' }
    .\Smoke.exe
    if ($LASTEXITCODE) { throw 'APO smoke failed' }
} finally { Pop-Location }

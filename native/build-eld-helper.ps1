# Local x64 codec-enabled build. The caller supplies unmodified FDK AAC sources.
# Run in a separate pwsh process with CMake and Ninja on PATH.
param([Parameter(Mandatory)][string]$FdkSource, [string]$Sdk='10.0.26100.0')
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\common.ps1"
$source = (Resolve-Path -LiteralPath $FdkSource).Path
foreach ($file in 'NOTICE','CMakeLists.txt','libAACenc\include\aacenc_lib.h') {
    if (!(Test-Path -LiteralPath (Join-Path $source $file))) { throw "Missing $file" }
}
$codec = [IO.Path]::GetFullPath("$PSScriptRoot\..\.build\native\obj\fdk")
Import-Msvc $Sdk
cmake -S $source -B $codec -G Ninja -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=OFF -DCMAKE_POLICY_DEFAULT_CMP0091=NEW -DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded -DCMAKE_POLICY_VERSION_MINIMUM=3.5
if ($LASTEXITCODE) { throw 'FDK configuration failed' }
cmake --build $codec
if ($LASTEXITCODE) { throw 'FDK compilation failed' }
$env:APU_SDK = $Sdk
$env:APU_FDK_SOURCE = $source
$env:APU_FDK_LIB = Join-Path $codec 'fdk-aac.lib'
& "$PSScriptRoot\build-helper.ps1"

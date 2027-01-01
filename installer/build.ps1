# Builds the native DLLs, the WinUI client, the app and the service, and packs them into dist\airpods-util-setup.exe.
#requires -Version 7.0
param(
    [string]$FdkSource = $env:APU_FDK_SOURCE,
    [ValidatePattern('^(beta|rc)\.[1-9][0-9]{0,5}$')][string]$Prerelease,
    [switch]$SkipNative # never build the native DLLs (use .build\native\bin as is)
)
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$Version = ([xml](Get-Content -LiteralPath "$root/Directory.Build.props" -Raw)).Project.PropertyGroup.Version
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid version in Directory.Build.props' }

$build = Join-Path $root '.build'
$shell = (Get-Process -Id $PID).Path

# Child process: the scripts change their environment (MSVC vars) and must not leak it into this session.
function Invoke-Script([string]$Script) {
    & $shell -NoProfile -File (Join-Path $root $Script)
    if ($LASTEXITCODE -ne 0) {
        throw "$Script failed ($LASTEXITCODE)"
    }
}

if (-not $SkipNative) {
    if (!$FdkSource) { throw 'Specify -FdkSource with the unmodified FDK AAC sources.' }
    & $shell -NoProfile -File "$root/native/build-eld-helper.ps1" -FdkSource $FdkSource
    if ($LASTEXITCODE) { throw 'AAC-ELD build failed' }
    Invoke-Script 'native\spatial\Build.ps1'
    $nativeBin = Join-Path $build 'native\bin'
    # Downloaded mic models that AirPodsUtility.Host.csproj ships from models\.
    $fetched = 'dpdfnet2_48khz_hr', 'fevd_gtcrn_spec'
    $native = @(
        @{ Script = 'native\build-ffmpeg.ps1'; Outputs = 'avcodec-61.dll', 'avutil-59.dll', 'swresample-5.dll' },
        @{ Script = 'native\build-rnnoise.ps1'; Outputs = 'rnnoise.dll' },
        @{ Script = 'native\fetch-models.ps1'; Outputs = @('onnxruntime.dll') + ($fetched | ForEach-Object { "models\$_.onnx" }) }
    )
    foreach ($step in $native) {
        foreach ($output in $step.Outputs) {
            if (-not (Test-Path (Join-Path $nativeBin $output))) {
                Invoke-Script $step.Script
                break
            }
        }
    }
}

# A cached helper built without FDK has the same name but cannot encode ELD.
$nativeBin = Join-Path $build 'native\bin'
foreach ($file in 'avcodec-61.dll','avutil-59.dll','swresample-5.dll','rnnoise.dll','onnxruntime.dll',
    'models\dpdfnet2_48khz_hr.onnx','models\fevd_gtcrn_spec.onnx','FDK-AAC-NOTICE.txt','airpods_native.dll','..\..\spatial-apo\Endpoint.dll') {
    if (!(Get-Item -LiteralPath (Join-Path $nativeBin $file)).Length) { throw "Missing $file" }
}
$helper = [Runtime.InteropServices.NativeLibrary]::Load((Join-Path $nativeBin 'airpods_native.dll'))
try {
    foreach ($symbol in 'apu_eld_create','apu_eld_encode','apu_eld_release') {
        [void][Runtime.InteropServices.NativeLibrary]::GetExport($helper, $symbol)
    }
} finally { [Runtime.InteropServices.NativeLibrary]::Free($helper) }
[IO.File]::WriteAllBytes("$build/spatial-apo/pose.bin", [byte[]]::new(96))

# usbip-win2 installer for Setup; downloaded again only when its SHA-256 does not match.
Invoke-Script 'native\fetch-usbip.ps1'

# Some Inno Setup 6 distributions omit both Chinese language files.
. "$root/native/common.ps1"
$translations = 'https://raw.githubusercontent.com/jrsoftware/issrc/ff8757ca14f0a3d64f460b61c02798b3ffe8c3b6/Files/Languages'
Get-Pinned "$translations/ChineseSimplified.isl" "$build/deps/ChineseSimplified.isl" 'E0B0B350E2245F3C5E65586DFE43D574F6E7F06F2261149ABA284954B3FC9A8D'
Get-Pinned "$translations/ChineseTraditional.isl" "$build/deps/ChineseTraditional.isl" '368A84923B6AF835D89BA36E04D1E6A667B2B6AFD25F09F243703B337018F6AB'

$packageVersion = if ($Prerelease) { "$Version-$Prerelease" } else { $Version }
$publish = Join-Path $build 'publish'
if (Test-Path $publish) {
    Remove-Item $publish -Recurse -Force
}
dotnet publish (Join-Path $root 'src\AirPodsUtility.Host\AirPodsUtility.Host.csproj') -c Release -o $publish -p:Version=$packageVersion
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed ($LASTEXITCODE)"
}
dotnet publish (Join-Path $root 'src\AirPodsUtility.UI\AirPodsUtility.UI.csproj') -c Release -p:Platform=x64 -o "$publish/native-ui" -p:Version=$packageVersion
if ($LASTEXITCODE -ne 0) { throw "dotnet publish (WinUI) failed ($LASTEXITCODE)" }
dotnet publish (Join-Path $root 'src\AirPodsUtility.Service\AirPodsUtility.Service.csproj') -c Release -o $publish -p:Version=$packageVersion
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish (service) failed ($LASTEXITCODE)"
}

$innoKey = 'Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1'
$candidates = foreach ($key in "HKLM:\SOFTWARE\$innoKey", "HKLM:\SOFTWARE\WOW6432Node\$innoKey", "HKCU:\SOFTWARE\$innoKey") {
    $location = (Get-ItemProperty $key -ErrorAction Ignore).InstallLocation
    if ($location) {
        Join-Path $location 'ISCC.exe'
    }
}
$candidates = @($candidates) + "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
$iscc = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    throw 'Inno Setup 6 not found (winget install JRSoftware.InnoSetup)'
}
& $iscc /Qp "/DAppVersion=$packageVersion" "/DFileVersion=$Version" (Join-Path $PSScriptRoot 'AirPodsUtility.iss')
if ($LASTEXITCODE -ne 0) {
    throw "ISCC failed ($LASTEXITCODE)"
}
$setup = Get-Item (Join-Path $root 'dist\airpods-util-setup.exe')
Write-Host "Built $($setup.FullName) ($($setup.Length) bytes)"

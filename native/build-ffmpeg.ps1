# Builds minimal LGPL FFmpeg DLLs (avcodec with only the aac and sbc decoders and the sbc encoder, avutil, swresample), x64, MSVC.
# Hybrid CRT (static vcruntime + system UCRT): DLLs import only Windows/UCRT DLLs and each other.
# Needs MSYS2 (set MSYS2_ROOT for a non-default directory) (pinned make, diffutils, nasm packages are installed by this script).
# Output: .build\native\bin\{avcodec,avutil,swresample}-*.dll (headers + import libs: .build\native\ffmpeg)
$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 downloads many times slower while drawing the progress bar.
$ProgressPreference = 'SilentlyContinue'
. "$PSScriptRoot\common.ps1"

$Version = '7.1.5'
$Url = "https://ffmpeg.org/releases/ffmpeg-$Version.tar.xz"
$Sha256 = 'DE668509CAF9E35E3CD162473441FDB29538C6D96ED080292B3CF9E6FC5D558F'

# MSYS2 build tools, exact package files (installed with pacman -U). Their dependencies (sh, libintl, libiconv) are
# part of the base MSYS2 install.
$MsysRepo = 'https://repo.msys2.org/msys/x86_64'
$MsysPackages = [ordered]@{
    'make-4.4.1-3-x86_64.pkg.tar.zst'     = 'AF0BDBA17F06FE037F0194069ADAA31A8FE45F1A11381501896AEA1FAE37BD5D'
    'diffutils-3.12-1-x86_64.pkg.tar.zst' = '7902C8CE3D4DD69A0F5E98DC9D5C83C17B23314BA486169DB57EF6E2835CE3B6'
    'nasm-3.02-1-x86_64.pkg.tar.zst'      = '1AB3D9D7F86F57A66CC506799648527B9215C3EB1B7BD404D886D59B503A05B7'
}

$root = [IO.Path]::GetFullPath("$PSScriptRoot\..\.build\native")
$dl = "$root\src\dl"
$src = "$root\src\ffmpeg"
$obj = "$root\obj\ffmpeg"
$prefix = "$root\ffmpeg"
$bin = "$root\bin"
$msys = if ($env:MSYS2_ROOT) { $env:MSYS2_ROOT } else { 'C:\msys64' }
$bash = Join-Path $msys 'usr\bin\bash.exe'
$cygpath = Join-Path $msys 'usr\bin\cygpath.exe'
if (-not (Test-Path $bash)) {
    throw "MSYS2 not found at $msys. Set MSYS2_ROOT or install MSYS2."
}
New-Item -ItemType Directory -Force $dl, $bin | Out-Null

$archive = "$dl\ffmpeg-$Version.tar.xz"
Get-Pinned $Url $archive $Sha256

Reset-Dir $src, $obj, $prefix
& "$env:SystemRoot\System32\tar.exe" -xf $archive -C $src
if ($LASTEXITCODE) {
    throw 'tar failed'
}

# MSYS2 paths, single-quoted for the shell.
$packages = foreach ($name in $MsysPackages.Keys) {
    Get-Pinned "$MsysRepo/$name" "$dl\$name" $MsysPackages[$name]
    "'$(& $cygpath -u "$dl\$name")'"
}
& $bash -lc "pacman -U --noconfirm $packages"
if ($LASTEXITCODE) {
    throw 'pacman failed'
}

# MSVC x64 environment, inherited by the MSYS2 shell.
Import-Msvc
$env:MSYS2_PATH_TYPE = 'inherit'

$u = @(foreach ($p in "$PSScriptRoot\build-ffmpeg.sh", "$src\ffmpeg-$Version", $obj, $prefix) { & $cygpath -u $p })
& $bash -l @u
if ($LASTEXITCODE) {
    throw 'FFmpeg build failed'
}
Copy-Item "$prefix\bin\*.dll" $bin
Get-ChildItem "$prefix\bin\*.dll" | Format-Table Name, Length

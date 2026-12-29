#requires -Version 7.0
param([switch]$IncludeService)
# Internal deployment step. Do not execute package managers with elevated permissions.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$target = Join-Path $env:ProgramFiles 'AirPodsUtility'
try {
    $version = ([xml](Get-Content -LiteralPath "$root/Directory.Build.props" -Raw)).Project.PropertyGroup.Version
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid version' }
    $source = "$root/.build/airpods-utility"
    if ((Get-Item "$target/AirPodsUtility.Service.dll").VersionInfo.ProductVersion.Split('+')[0].Split('-')[0] -ne $version) {
        throw 'Installed service version mismatch'
    }
    if ((Get-Item "$source/airpods-util.dll").VersionInfo.ProductVersion.Split('+')[0] -ne $version) {
        throw 'Build version mismatch'
    }
    $paths = @('LICENSE.txt', 'airpods-util.exe', 'airpods-util.dll', 'airpods-util.deps.json', 'airpods-util.runtimeconfig.json',
        'native-ui/AirPodsUtility.exe', 'models/fevd_gtcrn_spec.onnx', 'models/dpdfnet2_48khz_hr.onnx')
    if ($IncludeService) {
        if ((Get-Item "$source/AirPodsUtility.Service.dll").VersionInfo.ProductVersion.Split('+')[0] -ne $version) {
            throw 'Service build version mismatch'
        }
        $paths += 'AirPodsUtility.Service.dll'
    }
    foreach ($folder in 'locales', 'native-ui', 'licenses') {
        foreach ($file in Get-ChildItem "$source/$folder" -File -Recurse) {
            $paths += [IO.Path]::GetRelativePath($source, $file.FullName).Replace('\', '/')
        }
    }
    $paths = $paths | Sort-Object -Unique
    $changed = foreach ($path in $paths) {
        $hash = (Get-FileHash -LiteralPath "$source/$path").Hash
        if (!(Test-Path -LiteralPath "$target/$path") -or (Get-FileHash -LiteralPath "$target/$path").Hash -ne $hash) {
            [pscustomobject]@{ Path = $path; Hash = $hash }
        }
    }
    if (!$changed) { exit 0 }
    $client = Get-Process airpods-util -ErrorAction SilentlyContinue | Where-Object {
        $_.Path -eq "$target\airpods-util.exe" -and $_.SessionId -eq (Get-Process -Id $PID).SessionId
    }
    foreach ($process in $client) {
        Stop-Process -Id $process.Id -Force
        if (!$process.WaitForExit(5000)) { throw 'Client did not exit' }
    }
    # The WinUI child exits on pipe EOF. Let it release DLLs before replacing them.
    foreach ($view in Get-Process AirPodsUtility -ErrorAction SilentlyContinue) {
        if ($view.Path -eq "$target\native-ui\AirPodsUtility.exe" -and !$view.WaitForExit(5000)) {
            throw 'Native UI still in use'
        }
    }
    $restart = 'AirPodsUtility.Service.dll' -in $changed.Path -and (Get-Service AirPodsUtilityService).Status -eq 'Running'
    if ($restart) {
        # The service's maintenance stop keeps the Bluetooth adapter on WinUSB.
        & "$target/AirPodsUtility.Service.exe" --stop
        if ($LASTEXITCODE -or (Get-Service AirPodsUtilityService).Status -ne 'Stopped') { throw 'Service did not stop' }
    }
    try {
        foreach ($item in $changed) {
            $path = $item.Path
            $dest = "$target/$path"
            New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
            Copy-Item -LiteralPath "$source/$path" -Destination $dest -Force
            if ((Get-FileHash -LiteralPath $dest).Hash -ne $item.Hash) { throw "Verification failed for $path" }
        }
    } finally {
        if ($restart) { Start-Service AirPodsUtilityService }
    }
} catch {
    $_ | Out-String | Set-Content "$root/.build/install.log"
    exit 1
}

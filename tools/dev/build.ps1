#requires -Version 7.0
[CmdletBinding()]
param([switch]$Deploy, [switch]$Test, [switch]$IncludeService)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$install = Join-Path $env:ProgramFiles 'AirPodsUtility'
$version = ([xml](Get-Content -LiteralPath "$root/Directory.Build.props" -Raw)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid version' }
$service = (Get-Item "$install/AirPodsUtility.Service.dll").VersionInfo.ProductVersion.Split('+')[0].Split('-')[0]
if ($Deploy -and $version -ne $service) { throw "Expected installed service $version, found $service" }

# The desktop project copies these assets during publish. Keep local models out of git.
$native = "$root/.build/native/bin"
New-Item -ItemType Directory -Force "$native/models" | Out-Null
foreach ($model in 'dpdfnet2_48khz_hr.onnx','fevd_gtcrn_spec.onnx') {
    Copy-Item -LiteralPath "$install/models/$model" -Destination "$native/models/" -Force
}
$out = "$root/.build/airpods-utility"
Push-Location $root
try {
    # Incremental publish keeps old language packs in the staging directory.
    $stagedLocales = Join-Path $out 'locales'
    if (Test-Path -LiteralPath $stagedLocales) {
        Get-ChildItem -LiteralPath $stagedLocales -File -Filter '*.json' | Where-Object {
            !(Test-Path -LiteralPath (Join-Path "$root/src/AirPodsUtility.Host/Assets/locales" $_.Name))
        } | ForEach-Object { Remove-Item -LiteralPath $_.FullName }
    }
    dotnet publish src/AirPodsUtility.Host/AirPodsUtility.Host.csproj -c Release -o $out "-p:Version=$version" -p:PublishReadyToRun=false --source https://api.nuget.org/v3/index.json
    if ($LASTEXITCODE) { throw 'Client build failed' }
    foreach ($dll in 'avcodec-61', 'avutil-59', 'onnxruntime', 'rnnoise', 'swresample-5', 'airpods_native') {
        Copy-Item -LiteralPath "$install/$dll.dll" -Destination $out -Force
    }
    # Match the notices to the installed binaries.
    foreach ($notice in 'FDK-AAC-NOTICE.txt','dotnet-THIRD-PARTY-NOTICES.txt') {
        $source = Join-Path $install "licenses/$notice"
        if (Test-Path -LiteralPath $source -PathType Leaf) {
            Copy-Item -LiteralPath $source -Destination "$out/licenses/$notice" -Force
        }
    }
    dotnet publish src/AirPodsUtility.UI/AirPodsUtility.UI.csproj -p:Platform=x64 -c Release -o "$out/native-ui" "-p:Version=$version" --source https://api.nuget.org/v3/index.json
    if ($LASTEXITCODE) { throw 'WinUI build failed' }
    if ($IncludeService) {
        dotnet publish src/AirPodsUtility.Service/AirPodsUtility.Service.csproj -c Release -o $out "-p:Version=$version" -p:PublishReadyToRun=false --source https://api.nuget.org/v3/index.json
        if ($LASTEXITCODE) { throw 'Service build failed' }
    }
    if ($Test -or $Deploy) {
        & "$root/tests/test-native-ui.ps1" -Path "$out/native-ui"
        dotnet build tests/NativeSmoke -c Release -p:PublishReadyToRun=false --source https://api.nuget.org/v3/index.json
        if ($LASTEXITCODE) { throw 'Protocol test build failed' }
        dotnet "$root/tests/NativeSmoke/bin/Release/net10.0-windows/win-x64/NativeSmoke.dll" $out
        if ($LASTEXITCODE) { throw 'Protocol test failed' }
    }
} finally {
    Pop-Location
}
Write-Host "Built $version at $out"
if (!$Deploy) { return }

# Elevate only installation and service control. Restart the UI as the original user.
$running = Get-Process airpods-util -ErrorAction SilentlyContinue | Where-Object {
    $_.Path -eq "$install\airpods-util.exe"
}
$visible = $running.MainWindowHandle -or (Get-Process AirPodsUtility -ErrorAction SilentlyContinue | Where-Object {
    $_.Path -eq "$install\native-ui\AirPodsUtility.exe" -and $_.MainWindowHandle
})
$pwsh = Join-Path $PSHOME 'pwsh.exe'
$installer = Join-Path $PSScriptRoot 'install.ps1'
$serviceFlag = if ($IncludeService) { '-IncludeService' } else { '' }
$result = Start-Process $pwsh -Verb RunAs -WindowStyle Hidden -Wait -PassThru -ArgumentList "-NoProfile -File `"$installer`" $serviceFlag"
if ($result.ExitCode) { throw "Install failed. See $root/.build/install.log" }
if ($running -and !(Get-Process -Id $running.Id -ErrorAction SilentlyContinue)) {
    if ($visible) {
        Start-Process "$install/airpods-util.exe" -WindowStyle Hidden
    } else {
        Start-Process "$install/airpods-util.exe" -ArgumentList '--startup' -WindowStyle Hidden
    }
}
Write-Host "Installed $version"

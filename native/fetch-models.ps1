# Fetches ONNX Runtime (CPU, win-x64 release build) and the pinned ONNX models with a direct download used by the
# Audio\Onnx mic stages. Every download is SHA-256 checked; nothing is built.
# Output: .build\native\bin\onnxruntime.dll and .build\native\bin\models\*.onnx
$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 downloads many times slower while drawing the progress bar.
$ProgressPreference = 'SilentlyContinue'
. "$PSScriptRoot\common.ps1"

$OrtVersion = '1.31.0'
$OrtUrl = "https://github.com/microsoft/onnxruntime/releases/download/v$OrtVersion/onnxruntime-win-x64-$OrtVersion.zip"
$OrtSha256 = '3958D8A44984160692C1B4FFD0DE3CB48F8C39F9D34BB31E433DB06E30B82195'

$DpdfNet = 'https://huggingface.co/Ceva-IP/DPDFNet/resolve/dd6818d00f50c836fed43a6243ebe49116de5964/onnx'
$FastEnhancer = 'https://github.com/aask1357/fastenhancer/releases/download'

# File name in models\ = source URL + SHA-256.
$Models = [ordered]@{
    'dpdfnet2_48khz_hr.onnx' = "$DpdfNet/dpdfnet2_48khz_hr.onnx", '7F0575A5CEC0BA4FFD8F8BD657E06D007E4CCDD955D76FAAB922B9D3291DC14B'
    'fevd_gtcrn_spec.onnx'   = "$FastEnhancer/onnx-vd-v1.0.0/gtcrn.spec.onnx", '35E0AA36DABE7FAA2A21DADAD3C4E2702C52520BA43B277C16A8C63E0815D8CC'
}

$root = [IO.Path]::GetFullPath("$PSScriptRoot\..\.build\native")
$dl = "$root\src\dl"
$bin = "$root\bin"
$modelDir = "$bin\models"
New-Item -ItemType Directory -Force $dl, $bin, $modelDir | Out-Null

$archive = "$dl\onnxruntime-win-x64-$OrtVersion.zip"
Get-Pinned $OrtUrl $archive $OrtSha256
& "$env:SystemRoot\System32\tar.exe" -xf $archive -C $bin --strip-components 2 "onnxruntime-win-x64-$OrtVersion/lib/onnxruntime.dll"
if ($LASTEXITCODE) {
    throw 'tar failed'
}
Write-Host "Fetched $bin\onnxruntime.dll ($((Get-Item "$bin\onnxruntime.dll").Length) bytes)"

foreach ($name in $Models.Keys) {
    $url, $sha256 = $Models[$name]
    Get-Pinned $url "$modelDir\$name" $sha256
}
Write-Host "Fetched $($Models.Count) models into $modelDir"

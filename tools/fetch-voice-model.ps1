# Puts the voice model of the filter of other voices where the app looks for it: the 3D-Speaker folder next to the
# speech model's family folder (...\models\3D-Speaker beside ...\models\Qwen3-ASR). The file is pinned by URL and
# SHA-256 and never goes into the repository.
#
#   3D-Speaker CAM++ zh-en 16 kHz (speech_campplus_sv_zh_en_16k-common_advanced, Apache-2.0), the ONNX export
#   published with Sherpa ONNX. 27 MB, runs on the CPU.
#
#   tools\fetch-voice-model.ps1 -Models <...\models>            downloads into <...\models>\3D-Speaker
#   tools\fetch-voice-model.ps1 -Models <...\models> -From f    takes a copy that is already on this computer
param(
    [Parameter(Mandatory = $true)][string]$Models,
    [string]$From = ""
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$name = '3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx'
$url = "https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/$name"
$sha256 = '53CAB20BA8F2EB2F6E2D89ECC18E88EF3222169B61B4419CBC13666744A4574B'

$folder = Join-Path ([IO.Path]::GetFullPath($Models)) '3D-Speaker'
$target = Join-Path $folder $name
if ((Test-Path -LiteralPath $target) -and ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -eq $sha256)) {
    Write-Host "The voice model is already in $folder"
    return
}

New-Item -ItemType Directory -Force -Path $folder | Out-Null
$part = "$target.part"
if ($From) {
    Copy-Item -LiteralPath $From -Destination $part -Force
} else {
    Write-Host "Downloading $url"
    Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $part -TimeoutSec 900
}
$hash = (Get-FileHash -LiteralPath $part -Algorithm SHA256).Hash
if ($hash -ne $sha256) {
    Remove-Item -LiteralPath $part -Force
    throw "SHA-256 mismatch for ${name}: got $hash, expected $sha256"
}
Move-Item -LiteralPath $part -Destination $target -Force
Write-Host "The voice model is ready in $folder"

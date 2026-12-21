# Downloads the pinned native dependencies into native\win-x64 (git-ignored) and the matching
# llama.cpp headers into native\include. Every download is checked against a pinned SHA-256.
#
#   llama.cpp b10621, Windows Vulkan x64 release (same DLLs as CapsWriter-Offline v2.6)
#   ONNX Runtime DirectML 1.24.4 + DirectML 1.15.4 from the onnxruntime-directml Python wheel, byte-identical to
#   CapsWriter-Offline v2.6. The NuGet build of the same commit makes slightly different DirectML numerics,
#   which changes a few transcripts of long recordings.
param([switch]$Force)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$root = Split-Path -Parent $PSScriptRoot
$nativeDir = Join-Path $root 'native\win-x64'
$includeDir = Join-Path $root 'native\include'
$cacheDir = Join-Path $root 'native\.download'

$LlamaBuild = 'b10621'

$downloads = @(
    @{
        Name   = "llama-$LlamaBuild-bin-win-vulkan-x64.zip"
        Url    = "https://github.com/ggml-org/llama.cpp/releases/download/$LlamaBuild/llama-$LlamaBuild-bin-win-vulkan-x64.zip"
        Sha256 = '2672D85BF87C8280D94DEE01EB6A86280046878F70A07D786A93637FA9081163'
        # Entry name in the archive -> file name in native\win-x64
        Files  = @('llama.dll', 'ggml.dll', 'ggml-base.dll', 'ggml-vulkan.dll', 'libomp.dll',
                   'ggml-cpu-x64.dll', 'ggml-cpu-sse42.dll', 'ggml-cpu-sandybridge.dll', 'ggml-cpu-ivybridge.dll',
                   'ggml-cpu-piledriver.dll', 'ggml-cpu-haswell.dll', 'ggml-cpu-skylakex.dll', 'ggml-cpu-cannonlake.dll',
                   'ggml-cpu-cascadelake.dll', 'ggml-cpu-icelake.dll', 'ggml-cpu-cooperlake.dll', 'ggml-cpu-alderlake.dll',
                   'ggml-cpu-sapphirerapids.dll', 'ggml-cpu-zen4.dll')
        Prefix = ''
    },
    @{
        Name   = 'onnxruntime_directml-1.24.4-cp313-cp313-win_amd64.whl'
        Url    = 'https://files.pythonhosted.org/packages/60/53/2bd2696fac19cf8ca55496a0bcfe431f3aff9579eabbb0e231dc238acf6f/onnxruntime_directml-1.24.4-cp313-cp313-win_amd64.whl'
        Sha256 = '2F1031CB2281E5B27CCA9EFE0B9399317C7286E4D226F7A79D4AB79BBD94D19E'
        Files  = @('onnxruntime.dll', 'onnxruntime_providers_shared.dll', 'DirectML.dll')
        Prefix = 'onnxruntime/capi/'
    }
)

$headers = @(
    'include/llama.h',
    'ggml/include/ggml.h',
    'ggml/include/ggml-backend.h',
    'ggml/include/gguf.h'
)

function Get-Verified([hashtable]$d) {
    $path = Join-Path $cacheDir $d.Name
    if ((Test-Path $path) -and ((Get-FileHash $path -Algorithm SHA256).Hash -eq $d.Sha256)) { return $path }
    Write-Host "Downloading $($d.Url)"
    Invoke-WebRequest -UseBasicParsing -Uri $d.Url -OutFile $path -TimeoutSec 900
    $hash = (Get-FileHash $path -Algorithm SHA256).Hash
    if ($hash -ne $d.Sha256) {
        Remove-Item $path -Force
        throw "SHA-256 mismatch for $($d.Name): got $hash, expected $($d.Sha256)"
    }
    return $path
}

New-Item -ItemType Directory -Force -Path $nativeDir, $includeDir, $cacheDir | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem

foreach ($d in $downloads) {
    $missing = @($d.Files | Where-Object { -not (Test-Path (Join-Path $nativeDir $_)) })
    if (-not $Force -and $missing.Count -eq 0) { continue }
    $archive = Get-Verified $d
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        foreach ($f in $d.Files) {
            $entry = $zip.GetEntry($d.Prefix + $f)
            if (-not $entry) { throw "$f not found in $($d.Name)" }
            $target = Join-Path $nativeDir $f
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $true)
            # Archive timestamps are old; a fresh one makes msbuild's PreserveNewest copy the new file.
            (Get-Item $target).LastWriteTime = Get-Date
        }
    } finally {
        $zip.Dispose()
    }
}

foreach ($h in $headers) {
    $out = Join-Path $includeDir (Split-Path $h -Leaf)
    if (-not $Force -and (Test-Path $out)) { continue }
    $url = "https://raw.githubusercontent.com/ggml-org/llama.cpp/$LlamaBuild/$h"
    Write-Host "Downloading $url"
    Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $out -TimeoutSec 300
}

Write-Host "Native dependencies are ready in $nativeDir"

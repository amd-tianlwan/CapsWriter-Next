# Builds the single-file CapsWriter-Next.exe (self-contained, ReadyToRun, native libraries embedded).
#   tools\publish.ps1                  -> artifacts\publish\CapsWriter-Next.exe
#   tools\publish.ps1 -Install <dir>   -> also copies the exe into <dir>, stopping a running copy there first
param(
    [string]$Install = "",
    [string]$OutputDirectory = "",
    [string]$ArtifactsPath = "",
    [string]$NativeDirectory = ""
)
$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$sdk = Join-Path $env:USERPROFILE "scoop\apps\dotnet-sdk\current"
if (Test-Path (Join-Path $sdk "dotnet.exe")) {
    $env:DOTNET_ROOT = $sdk
    $env:PATH = "$sdk;$env:PATH"
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"

if (-not $NativeDirectory) { $NativeDirectory = Join-Path $repo "native\win-x64" }
$NativeDirectory = [IO.Path]::GetFullPath($NativeDirectory).TrimEnd('\') + '\'
if (-not (Test-Path -LiteralPath (Join-Path $NativeDirectory "llama.dll"))) {
    if ($NativeDirectory -ne (Join-Path $repo "native\win-x64\")) { throw "NativeDirectory does not contain llama.dll" }
    & (Join-Path $PSScriptRoot "fetch-native.ps1")
}

$out = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path $repo "artifacts\publish" }
if ($Install -and ([IO.Path]::GetFullPath($Install).TrimEnd('\') -eq $out.TrimEnd('\'))) {
    throw "Publish output must be separate from the installation directory"
}
$publishArgs = @('publish', (Join-Path $repo "src\CapsWriter.App\CapsWriter.App.csproj"), '-c', 'Release', '-r', 'win-x64', '--self-contained',
    '-p:PublishSingleFile=true', '-p:PublishReadyToRun=true', "-p:NativeDir=$NativeDirectory", '-o', $out)
if ($ArtifactsPath) { $publishArgs += @('--artifacts-path', [IO.Path]::GetFullPath($ArtifactsPath)) }
dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

$exe = Join-Path $out "CapsWriter-Next.exe"
$extra = Get-ChildItem $out -File | Where-Object { $_.Name -ne "CapsWriter-Next.exe" -and $_.Extension -ne ".pdb" }
if ($extra) { Write-Warning ("Unexpected files next to the exe: " + ($extra.Name -join ", ")) }
"{0}  {1:N1} MB" -f $exe, ((Get-Item $exe).Length / 1MB)

if ($Install) {
    New-Item -ItemType Directory -Force -Path $Install | Out-Null
    $target = Join-Path $Install "CapsWriter-Next.exe"
    $running = @(Get-Process CapsWriter-Next -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and ([IO.Path]::GetFullPath($_.Path) -eq [IO.Path]::GetFullPath($target)) })
    if ($running.Count -gt 0) {
        # Versions with --quit exit cleanly (tray icon removed, logs flushed); "--autostart" keeps older ones from
        # opening their settings window. Whatever is still running after that is stopped.
        Start-Process $target -ArgumentList "--quit", "--autostart" -WindowStyle Hidden -Wait
        foreach ($p in $running) {
            if (-not $p.WaitForExit(8000)) { $p.Kill(); $p.WaitForExit(5000) | Out-Null }
        }
    }
    if (Test-Path $target) {
        $backup = Join-Path $Install "backup"
        New-Item -ItemType Directory -Force -Path $backup | Out-Null
        $version = (Get-Item $target).VersionInfo.ProductVersion -replace '\+.*$', ''
        $saved = Join-Path $backup ("CapsWriter-Next-{0}-{1:yyyyMMdd-HHmmss}.exe" -f $version, (Get-Item $target).LastWriteTime)
        Copy-Item $target $saved -Force
        "previous exe kept as $saved"
    }
    Copy-Item $exe $target -Force
    "installed to $target"
}

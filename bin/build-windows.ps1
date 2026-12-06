Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# Ensure TLS 1.2 is enabled in Windows PowerShell 5.1.
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$version = if ($env:SLABCAM_VERSION) { $env:SLABCAM_VERSION } else { '0.2.0-local' }
$distDir = Join-Path $root 'dist'
$stageDir = Join-Path $distDir 'slabcam-win64'
$toolsDir = Join-Path $stageDir 'tools'
$zipPath = Join-Path $distDir 'slabcam-win64.zip'
$cacheDir = Join-Path ([System.IO.Path]::GetTempPath()) 'slabcam-win-cache'

$scrcpyUrl = 'https://github.com/Genymobile/scrcpy/releases/download/v5.0.1/scrcpy-win64-v5.0.1.zip'
$ffmpegUrl = 'https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip'
$scrcpyZip = Join-Path $cacheDir 'scrcpy-win64-v5.0.1.zip'
$ffmpegZip = Join-Path $cacheDir 'ffmpeg-win64.zip'

New-Item -ItemType Directory -Force -Path $cacheDir | Out-Null
if (Test-Path -LiteralPath $stageDir) {
    Remove-Item -LiteralPath $stageDir -Recurse -Force
}
if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}
New-Item -ItemType Directory -Force -Path $toolsDir | Out-Null

Write-Host "==> Publishing self-contained SlabCam v$version for win-x64..."
$appProj = Join-Path (Join-Path (Join-Path $root 'src') 'SlabCam') 'SlabCam.csproj'
& dotnet publish $appProj `
    -c Release `
    -r win-x64 `
    --self-contained true `
    "-p:Version=$version" `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $stageDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}
Get-ChildItem -Path $stageDir -Filter '*.pdb' -File -ErrorAction SilentlyContinue | Remove-Item -Force

function Invoke-CachedDownload {
    param(
        [Parameter(Mandatory = $true)][string]$Url,
        [Parameter(Mandatory = $true)][string]$DestinationPath
    )

    if (Test-Path -LiteralPath $DestinationPath) {
        return
    }

    $partPath = "$DestinationPath.part"
    if (Test-Path -LiteralPath $partPath) {
        Remove-Item -LiteralPath $partPath -Force
    }

    Write-Host "    Downloading $Url..."
    Invoke-WebRequest -UseBasicParsing -Uri $Url -OutFile $partPath
    Move-Item -LiteralPath $partPath -Destination $DestinationPath -Force
}

Write-Host '==> Bundling scrcpy v5.0.1 (adb + scrcpy-server) and ffmpeg.exe...'
Invoke-CachedDownload -Url $scrcpyUrl -DestinationPath $scrcpyZip
Invoke-CachedDownload -Url $ffmpegUrl -DestinationPath $ffmpegZip

Add-Type -AssemblyName System.IO.Compression.FileSystem

$zip = [System.IO.Compression.ZipFile]::OpenRead($scrcpyZip)
try {
    foreach ($entry in $zip.Entries) {
        $normalized = $entry.FullName.Replace('\', '/')
        if ($normalized.StartsWith('scrcpy-win64-v5.0.1/') -and -not [string]::IsNullOrEmpty($entry.Name)) {
            $destFile = Join-Path $toolsDir $entry.Name
            [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $destFile, $true)
        }
    }
}
finally {
    $zip.Dispose()
}

$ffmpegFound = $false
$zip = [System.IO.Compression.ZipFile]::OpenRead($ffmpegZip)
try {
    foreach ($entry in $zip.Entries) {
        $normalized = $entry.FullName.Replace('\', '/')
        if ($normalized.EndsWith('/bin/ffmpeg.exe', [System.StringComparison]::OrdinalIgnoreCase)) {
            $destFile = Join-Path $toolsDir 'ffmpeg.exe'
            [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $destFile, $true)
            $ffmpegFound = $true
            break
        }
    }
}
finally {
    $zip.Dispose()
}

if (-not $ffmpegFound) {
    throw "Could not find '/bin/ffmpeg.exe' inside $ffmpegZip."
}

$licenseSrc = Join-Path $root 'LICENSE'
$licenseDst = Join-Path $stageDir 'LICENSE'
Copy-Item -LiteralPath $licenseSrc -Destination $licenseDst -Force

$noticesSrc = Join-Path $root 'THIRD-PARTY-NOTICES.md'
$noticesDst = Join-Path $stageDir 'THIRD-PARTY-NOTICES.md'
Copy-Item -LiteralPath $noticesSrc -Destination $noticesDst -Force

$readmeText = @'
SlabCam for Windows
===================

1. One-time Virtual Camera Setup:
   Install OBS Studio 26 or newer (https://obsproject.com/) once so Windows
   registers the "OBS Virtual Camera" DirectShow device.
   (OBS Studio does NOT need to be open while using SlabCam — just make sure
   OBS's own Virtual Camera is not active at the same time.)

2. Phone Setup (Android 12+):
   - Enable Developer Options -> USB debugging (or Wireless debugging).
   - Connect via USB cable (or `tools\adb.exe connect <ip>:<port>`), unlock
     the phone, and tap "Allow USB debugging".

3. Run SlabCam:
   Double-click `slabcam.exe` and click Start.
   Select "OBS Virtual Camera" in Discord, Zoom, Google Meet, or Browser.

Shortcuts:
  Space   Start / stop stream
  P       Toggle portrait / landscape
  M       Toggle mirror
  U       Toggle 180 flip
  T       Toggle torch
  + / -   Zoom in / out
  R       Reset visual crop
  S       Spin the camera view in 3D
  O       Obamify (freeze frame & morph into Obama)
  F5      Refresh ADB devices
  ?       Show shortcuts
  Q       Quit

Credits:
  Obamify effect adapted from Spu7Nix/obamify (MIT License, Copyright (c) 2025 Spu7Nix)
  https://github.com/Spu7Nix/obamify — see THIRD-PARTY-NOTICES.md for details.
'@
$readmePath = Join-Path $stageDir 'README-Windows.txt'
[System.IO.File]::WriteAllText($readmePath, $readmeText + [Environment]::NewLine, [System.Text.UTF8Encoding]::new($false))

Write-Host "==> Packaging $zipPath..."
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $stageDir,
    $zipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $true)

$sizeMb = [Math]::Round((Get-Item -LiteralPath $zipPath).Length / 1MB, 1)
Write-Host "Built $zipPath ($sizeMb MB)"

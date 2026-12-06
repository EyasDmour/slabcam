Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# Ensure TLS 1.2 is enabled in Windows PowerShell 5.1.
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$rawVersion = if ($env:SLABCAM_VERSION) { $env:SLABCAM_VERSION } else { '0.2.0-local' }
$numericVersion = if ($rawVersion -match '^v?(\d+\.\d+\.\d+)') { $Matches[1] } else { '0.2.0' }
$distDir = Join-Path $root 'dist'
$stageDir = Join-Path $distDir 'slabcam-win64'
$vcamStageDir = Join-Path $distDir 'slabcam-vcam-win64'
$toolsDir = Join-Path $stageDir 'tools'
$zipPath = Join-Path $distDir 'slabcam-win64.zip'
$cacheDir = Join-Path ([System.IO.Path]::GetTempPath()) 'slabcam-win-cache'

$scrcpyUrl = 'https://github.com/Genymobile/scrcpy/releases/download/v5.0.1/scrcpy-win64-v5.0.1.zip'
$ffmpegUrl = 'https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip'
$scrcpyZip = Join-Path $cacheDir 'scrcpy-win64-v5.0.1.zip'
$ffmpegZip = Join-Path $cacheDir 'ffmpeg-win64.zip'

New-Item -ItemType Directory -Force -Path $cacheDir | Out-Null
foreach ($dir in @($stageDir, $vcamStageDir)) {
    if (Test-Path -LiteralPath $dir) {
        Remove-Item -LiteralPath $dir -Recurse -Force
    }
}
if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}
New-Item -ItemType Directory -Force -Path $toolsDir | Out-Null

Write-Host "==> Publishing self-contained SlabCam v$rawVersion (assembly $numericVersion) for win-x64..."
$appProj = Join-Path (Join-Path (Join-Path $root 'src') 'SlabCam') 'SlabCam.csproj'
& dotnet publish $appProj `
    -c Release `
    -r win-x64 `
    --self-contained true `
    "-p:Version=$numericVersion" `
    "-p:InformationalVersion=$rawVersion" `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $stageDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish SlabCam failed with exit code $LASTEXITCODE."
}
Get-ChildItem -Path $stageDir -Filter '*.pdb' -File -ErrorAction SilentlyContinue | Remove-Item -Force

Write-Host "==> Publishing NativeAOT SlabCam.VirtualCam.dll (Windows 11 Media Foundation COM source)..."
$vcamProj = Join-Path (Join-Path (Join-Path $root 'src') 'SlabCam.VirtualCam') 'SlabCam.VirtualCam.csproj'
& dotnet publish $vcamProj `
    -c Release `
    -r win-x64 `
    -p:NativeLib=Shared `
    "-p:Version=$numericVersion" `
    "-p:InformationalVersion=$rawVersion" `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $vcamStageDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish SlabCam.VirtualCam failed with exit code $LASTEXITCODE."
}

$vcamDll = Join-Path $vcamStageDir 'SlabCam.VirtualCam.dll'
if (-not (Test-Path -LiteralPath $vcamDll)) {
    throw "Expected NativeAOT COM DLL not found at $vcamDll."
}
Copy-Item -LiteralPath $vcamDll -Destination (Join-Path $stageDir 'SlabCam.VirtualCam.dll') -Force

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

Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination (Join-Path $stageDir 'LICENSE') -Force
Copy-Item -LiteralPath (Join-Path $root 'THIRD-PARTY-NOTICES.md') -Destination (Join-Path $stageDir 'THIRD-PARTY-NOTICES.md') -Force

$regCmd = "@echo off`r`npowershell -NoProfile -Command ""Start-Process -FilePath '%~dp0slabcam.exe' -ArgumentList '--register-vcam' -Verb RunAs -Wait""`r`n"
$unregCmd = "@echo off`r`npowershell -NoProfile -Command ""Start-Process -FilePath '%~dp0slabcam.exe' -ArgumentList '--unregister-vcam' -Verb RunAs -Wait""`r`n"
$collectCmd = "@echo off`r`n""%~dp0slabcam.exe"" --collect-logs`r`necho.`r`npause`r`n"
[System.IO.File]::WriteAllText((Join-Path $stageDir 'Register-SlabCam-VirtualCam.cmd'), $regCmd, [System.Text.UTF8Encoding]::new($false))
[System.IO.File]::WriteAllText((Join-Path $stageDir 'Unregister-SlabCam-VirtualCam.cmd'), $unregCmd, [System.Text.UTF8Encoding]::new($false))
[System.IO.File]::WriteAllText((Join-Path $stageDir 'Collect-SlabCam-Logs.cmd'), $collectCmd, [System.Text.UTF8Encoding]::new($false))

$readmeText = @'
SlabCam for Windows 11
======================

No OBS Studio or .NET runtime required! SlabCam includes a native Windows 11
Media Foundation virtual camera ("SlabCam") visible to Windows Camera, Teams,
Discord, Chrome, Edge, Firefox, Zoom, OBS, and DirectShow apps.

1. One-time Virtual Camera Registration (Windows 11 Build 22000+):
   - If you used SlabCam-Setup-win64.exe, this is ALREADY done automatically.
   - If you are using this portable zip, simply launch `slabcam.exe` and click
     Start — SlabCam will prompt once (UAC) to install `SlabCam.VirtualCam.dll`
     into `C:\Program Files\Common Files\SlabCam\` and register it.
     (You can also run `Register-SlabCam-VirtualCam.cmd` or
     `Unregister-SlabCam-VirtualCam.cmd` manually.)

2. Phone Setup (Android 12+):
   - Enable Developer Options -> USB debugging (or Wireless debugging).
   - Connect via USB cable (or `tools\adb.exe connect <ip>:<port>`), unlock
     the phone, and tap "Allow USB debugging".

3. Run SlabCam:
   Double-click `slabcam.exe` and click Start.
   Select "SlabCam" in Windows Camera, Discord, Zoom, Teams, or your browser.

Note on Windows 10:
   Windows 11's native MFCreateVirtualCamera API does not exist on Windows 10.
   Windows 10 support can be added in a future release via a standalone DirectShow
   filter (such as tshino/softcam or UnityCapture) or an OBS fallback.

Credits:
  - Obamify effect adapted from Spu7Nix/obamify (MIT License)
  - Windows 11 Media Foundation virtual camera COM hosting uses DirectNAot
    and adapts patterns from smourier/VCamNetSample (MIT License)
  See THIRD-PARTY-NOTICES.md for full license details.
'@
[System.IO.File]::WriteAllText((Join-Path $stageDir 'README-Windows.txt'), $readmeText + [Environment]::NewLine, [System.Text.UTF8Encoding]::new($false))

Write-Host "==> Packaging $zipPath..."
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $stageDir,
    $zipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $true)

$sizeMb = [Math]::Round((Get-Item -LiteralPath $zipPath).Length / 1MB, 1)
Write-Host "Built $zipPath ($sizeMb MB)"

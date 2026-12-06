# SlabCam

Turn any Android 12+ phone into a low-latency **Linux (`v4l2loopback`)** or **Windows 11 (`Media Foundation Virtual Camera`)** webcam over USB or wireless ADB — written in **.NET 10 / C# 14** and **Avalonia 12**.

## Download & Install

Prebuilt releases on [**GitHub Releases**](https://github.com/EyasDmour/slabcam/releases) are completely self-contained — **no OBS Studio or .NET runtime required**, and `adb`, `scrcpy`, and `ffmpeg` are already bundled.

### Windows 11 (x64, Build 22000+)

Download from [**Releases**](https://github.com/EyasDmour/slabcam/releases):
- **Installer (recommended):** Run **`SlabCam-Setup-win64.exe`** — automatically installs and registers SlabCam's native Windows 11 Media Foundation virtual camera (`"SlabCam"`), adds a Start Menu shortcut, and provides a clean uninstaller.
- **Portable:** Extract **`slabcam-win64.zip`** anywhere and launch **`slabcam.exe`** — on first **Start**, SlabCam prompts once (UAC) to register `"SlabCam"` with the Windows Camera Frame Server.

Select **`SlabCam`** in Windows Camera, Discord, Zoom, Microsoft Teams, OBS, or any browser.

> **Note on Windows 10:** Windows 11's native `MFCreateVirtualCamera` API does not exist on Windows 10. Windows 10 support can be added later either via a standalone userspace DirectShow filter (such as `tshino/softcam` or `UnityCapture`) or by bringing back OBS as a Windows 10 fallback.

### Linux (x86_64)

1. Ensure the `v4l2loopback` kernel module is installed for your distro:
   - **Arch / Omarchy:** `sudo pacman -S v4l2loopback-dkms linux-headers`
   - **Ubuntu / Debian:** `sudo apt install v4l2loopback-dkms`
   - **Fedora:** `sudo dnf install v4l2loopback`
2. Download **`slabcam-linux-x64.tar.gz`** from [**Releases**](https://github.com/EyasDmour/slabcam/releases/latest) and extract:

```bash
tar -xzf slabcam-linux-x64.tar.gz
cd slabcam-linux-x64
./install.sh      # Installs to ~/.local/lib/slabcam, ~/.local/bin/slabcam & desktop app launcher
# Or run directly without installing: ./slabcam
```

## Architecture

One application project, `src/SlabCam/SlabCam.csproj`, plus a separate xUnit test project in `tests/SlabCam.Tests/`. Every folder in `src/SlabCam/` mirrors its `SlabCam.*` namespace:

| Folder | Responsibility |
| --- | --- |
| `Streaming/` | scrcpy-server ADB socket protocol and `ffmpeg` YUV420p decoding (`StreamSession`) |
| `Processing/` | Zero-allocation crop/mirror/flip and YUV→BGRA preview conversion (`FrameProcessor`) |
| `Effects/` | `IVideoEffect` / `EffectPipeline` plus the **`SpinThatShitEffect`** (2D ray-plane planar homography with Lambertian LUT shading) and **`ObamifyEffect`** (genetic pixel-swapper + fluid particle morph adapted from [Spu7Nix/obamify](https://github.com/Spu7Nix/obamify), MIT License) |
| `Sinks/` | `V4l2VideoSink` (Linux `ioctl`) and `WindowsMfVirtualCamSink` (Windows 11 `MFCreateVirtualCamera` + shared memory) |
| `VirtualCam/` | Pure-C# NativeAOT Windows 11 Media Foundation COM media source (`SlabCam.VirtualCam.dll`), built from `src/SlabCam/SlabCam.csproj` via `-p:SlabCamTarget=VirtualCam` |
| `Discovery/`, `Platform/` | ADB device/camera parsing and bundled-tool lookup |
| `ViewModels/`, `Views/`, `Controls/`, `Services/` | Avalonia 12 + `CommunityToolkit.Mvvm` GUI: compiled bindings, optical zoom slider & lens presets (`UW`, `1x`, `Tele`), torch/mirror/180° flip, drag-to-crop viewfinder, live Omarchy theme & Hyprland rounding sync, JSON i18n (`en`, `da`) |
| `Cli/` | `--spin-demo`, `--obamify-demo`, and `--live-smoke-test` entry points |

`tests/SlabCam.Tests/` covers frame math, Linux `v4l2_format` ABI, device/camera parsing, effects lifecycle, ViewModel behavior, theming, and localization parity.

## Build from Source

- **.NET 10 SDK**
- Runtime tools on `PATH` when running `dotnet run` directly (or bundled automatically in `tools/` by `./bin/build-linux` and `./bin/build-windows`): `adb`, `scrcpy`, `ffmpeg`
- **Linux:** `v4l2loopback` kernel module
- **Windows:** Windows 11 (Build 22000+) — `src/SlabCam/VirtualCam/` builds the pure-C# NativeAOT Media Foundation COM source DLL (`SlabCam.VirtualCam.dll`) via `-p:SlabCamTarget=VirtualCam`

**Linux / macOS:**

```bash
./bin/test                 # Build Release & run all xUnit tests
dotnet run --project src/SlabCam -c Release
./bin/build-linux          # Build self-contained linux-x64 tarball (dist/slabcam-linux-x64.tar.gz)
./bin/build-windows        # Cross-build portable win-x64 zip from Linux (or Git Bash on Windows)
```

**Windows (PowerShell / CMD):**

```powershell
dotnet test tests\SlabCam.Tests\SlabCam.Tests.csproj -c Release
dotnet run --project src\SlabCam -c Release
.\bin\build-windows.cmd    # Or: powershell -NoProfile -ExecutionPolicy Bypass -File .\bin\build-windows.ps1
```

## Shortcuts

| Key | Action |
| --- | --- |
| `Space` | Start or stop webcam |
| `P` | Toggle portrait or landscape |
| `M` | Toggle horizontal mirror |
| `U` | Toggle 180° flip |
| `T` | Toggle camera torch |
| `+` / `-` | Zoom in or out |
| `R` | Reset visual crop |
| `S` | **Spin That Shit** (3D tumble effect) |
| `O` | **Obamify** (freeze frame & morph pixels into Obama) |
| `F5` | Refresh ADB devices |
| `?` | Toggle shortcuts overlay |
| `Q` | Quit |

## Credits & Third-Party Notices

- **Obamify effect** — Adapted from [Spu7Nix/obamify](https://github.com/Spu7Nix/obamify) by **Spu7Nix** (`MIT License`). See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for the full MIT license text and attribution details.

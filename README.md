# SlabCam

Turn any Android 12+ phone into a low-latency **Linux (`v4l2loopback`)** or **Windows (`OBS Virtual Camera`)** webcam over USB or wireless ADB — written in **.NET 10 / C# 14** and **Avalonia 12**.

## Architecture

- **`SlabCam.Core`** — UI-agnostic scrcpy-server ADB socket protocol, `ffmpeg` YUV420p decoding, zero-allocation `FrameProcessor`, `IVideoEffect` / `EffectPipeline`, and native `V4l2VideoSink` (Linux `ioctl`) + `ObsVirtualCamSink` (Windows shared memory).
- **`SlabCam.Effects`** — Self-contained video effect modules cleanly decoupled from streaming/UI, including **`SpinThatShitEffect`** (pure 2D ray-plane planar homography + Lambertian LUT shading emulating a 3D spinning camera plane) and **`ObamifyEffect`** (fast genetic pixel-swapper + fluid particle morph adapted from [Spu7Nix/obamify](https://github.com/Spu7Nix/obamify), MIT License).
- **`SlabCam.App`** — Avalonia 12 + `CommunityToolkit.Mvvm` desktop GUI with compiled bindings, live optical zoom slider & lens presets (`UW`, `1x`, `Tele`), torch/mirror/180° flip, drag-to-crop viewfinder, live Omarchy theme & Hyprland rounding sync, and JSON i18n (`en`, `da`).
- **`SlabCam.Tests`** — xUnit unit tests covering frame math, Linux `v4l2_format` ABI, device/camera parsing, effects lifecycle, ViewModel behavior, theming, and localization parity.

## Requirements

- **.NET 10 SDK** (for building from source)
- Runtime tools on `PATH` (or bundled in `tools/` for Windows): `adb`, `scrcpy` (for `--list-cameras` + `scrcpy-server`), `ffmpeg`
- **Linux:** `v4l2loopback` kernel module
- **Windows:** OBS Studio 26+ installed once (registers `OBS Virtual Camera`; OBS does not need to be open)

## Build & Run

**Linux / macOS:**

```bash
./bin/test                 # Build Release & run all xUnit tests
dotnet run --project src/SlabCam.App -c Release
./bin/build-windows        # Cross-build portable win-x64 zip from Linux (or Git Bash on Windows)
```

**Windows (PowerShell / CMD):**

```powershell
dotnet test SlabCam.slnx -c Release
dotnet run --project src\SlabCam.App -c Release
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

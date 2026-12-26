# WallpaperCycle

A lightweight Windows wallpaper manager inspired by riced Linux wallpaper daemons (`swww`, `hyprpaper`), featuring a smooth, VSync-paced circular reveal animation behind desktop icons and widgets.

## Installation

Download **`WallpaperCycle-Setup-1.0.0.exe`** from [GitHub Releases](https://github.com/KD-git-code/wallpaper-cycler/releases).

- Self-contained (no .NET runtime required)
- Update-compatible (re-run newer installers to upgrade in place)
- Gracefully handles running instances during install/update

## Features

- **Persistent Desktop Host (Zero Flicker)**: Docks a lightweight layered child surface behind `SHELLDLL_DefView` (supporting both Windows 11 raised desktop and classic `WorkerW` layouts) with `WM_PAINT`/`WM_ERASEBKGND` backing and a `SetWinEventHook` z-order guard. Idle CPU/GPU usage is 0%, and Explorer's native wallpaper crossfade never flashes over your desktop.
- **VSync-Paced Circular Reveal**: Zero-allocation incremental BGRA32 annulus compositor (`IrisCompositor`) with ~1.5 px anti-aliased edge blending and cubic ease-out, paced to your monitor's refresh rate via `DwmFlush`.
- **Interruptible Transitions**: Clicking **Change now** or picking another wallpaper mid-animation smoothly snapshots the live framebuffer and reveals the next image from the current frame.
- **Broad Image Format Support**: Off-thread parallel WIC decoding (`ImageLoader`) supporting `.jpg`, `.jpeg`, `.png`, `.bmp`, `.jfif`, `.webp`, `.tif`, and `.tiff` with aspect-fill cover scaling.
- **Multi-Monitor & Lifecycle Aware**: Automatically handles display topology changes, session lock/unlock, shutdown/logoff wallpaper syncing, fullscreen app detection (pauses during games/videos/presentations), and single-instance enforcement.
- **Modern Dark Settings UI & System Tray**:
  - Live preview card with synced circular iris transition.
  - Instant, virtualized wallpaper picker dropdown with in-memory cached background thumbnail decoding.
  - Pin/unpin, pause/resume, shuffle (non-repeating), interval presets, animation duration slider, and **Start with Windows** integration.

## Requirements

- Windows 10 / Windows 11
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (with Windows Desktop runtime)

## Building & Running

```powershell
# Build Release
dotnet build WallpaperCycle.csproj -c Release

# Run the application (starts in the system tray)
.\bin\Release\net8.0-windows\WallpaperCycle.exe

# Optional: trigger an immediate wallpaper transition on launch
.\bin\Release\net8.0-windows\WallpaperCycle.exe --now
```

## Building the Installer

```powershell
.\installer\build-installer.ps1
```

## Running Tests

```powershell
dotnet test WallpaperCycle.Tests\WallpaperCycle.Tests.csproj
```

The xUnit test suite (`WallpaperCycle.Tests`) covers:
- `IrisCompositor` (incremental vs. full-frame parity, edge anti-aliasing, alpha preservation, mid-flight interrupted transitions, edge dimensions)
- `ImageLoader` (cover-rect aspect-fill math, PNG/BMP decoding to opaque BGRA32)
- `WallpaperLibrary` (extension filtering including `.webp`, sequential/shuffle non-repeat logic, path normalization)
- `SettingsStore` (bounds clamping and defaults)

## Project Structure

- `Services/TransitionController.cs` — Persistent per-monitor desktop host, `DwmFlush` VSync loop, and `SetWinEventHook` z-order guard
- `Services/IrisCompositor.cs` — Zero-allocation incremental circular iris compositor
- `Services/ImageLoader.cs` — Parallel off-thread WIC image decoder and cover scaler
- `Services/DesktopLayer.cs` — `Progman` / `SHELLDLL_DefView` / `WorkerW` host acquisition and z-order management
- `Services/WallpaperScheduler.cs` — Timer, folder watcher, fullscreen pause, session/display event handling
- `Services/WallpaperLibrary.cs`, `SettingsStore.cs`, `FullscreenDetector.cs`, `DesktopWallpaperService.cs`, `StartupRegistration.cs`
- `Views/SettingsWindow.xaml(.cs)` — Settings window, synced preview, and virtualized wallpaper selector
- `TrayService.cs` — System tray icon and quick controls
- `Native/NativeMethods.cs` — Win32 / DWM / GDI / WinEvent P/Invoke bindings

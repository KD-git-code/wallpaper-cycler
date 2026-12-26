# WallpaperCycle

A lightweight Windows wallpaper manager inspired by riced Linux wallpaper daemons (`swww`, `hyprpaper`), featuring smooth, VSync-paced transitions behind desktop icons and widgets, a dual-mode animated gallery overlay, and CLI/IPC control.

## Installation

Download the latest **`WallpaperCycle-Setup-1.1.0.exe`** from [GitHub Releases](https://github.com/KD-git-code/wallpaper-cycler/releases).

- Self-contained `win-x64` bundle — no separate .NET runtime required.
- Per-user install (`%LOCALAPPDATA%\Programs\WallpaperCycle`) — no admin prompt required.
- **Update-compatible**: Future installers automatically detect your existing installation, cleanly close any running instance, upgrade in-place while preserving settings, and relaunch the app.

## Features

- **Persistent Desktop Host (Zero Flicker)**: Docks a lightweight layered child surface behind `SHELLDLL_DefView` (supporting both Windows 11 raised desktop and classic `WorkerW` layouts) with `WM_PAINT`/`WM_ERASEBKGND` backing and a `SetWinEventHook` z-order guard. Idle CPU/GPU usage is 0%, and Explorer's native wallpaper crossfade never flashes over your desktop.
- **Riced Transition Suite**: Zero-allocation BGRA32 compositor (`TransitionCompositor`) paced to your monitor's refresh rate via `DwmFlush` (up to 4.0 s duration):
  - **Types**: `Grow`, `Outer`, `Wipe` (configurable 0–360° angle), `Wave`, `Crossfade`, and `Random`.
  - **Origins**: `Center`, `Cursor` (live mouse position), `TopLeft`, `TopRight`, `BottomLeft`, `BottomRight`, and `Random`.
  - **Interruptible**: Rapidly switching wallpapers snapshots the live framebuffer and expands seamlessly from the mid-transition frame.
- **Dual-Mode Animated Gallery (`Alt+W+G`)**:
  - **Slideshow Carousel**: Full-screen dimmed overlay with skewed parallelogram strips, scrollwheel (up = left, down = right) & arrow-key navigation, smooth carousel glide, and staggered cascade entrance.
  - **Searchable Grid**: Frosted dark 3-column grid modal with live filename filtering and keyboard/mouse navigation.
- **CLI & Named-Pipe IPC**: Control the running daemon from scripts, hotkeys, or widgets:
  ```powershell
  WallpaperCycle.exe next
  WallpaperCycle.exe prev
  WallpaperCycle.exe set "C:\Wallpapers\scene.png" --transition wave --origin cursor --duration 900
  WallpaperCycle.exe pin | unpin | pause | resume | gallery | status
  ```
- **Global Hotkeys** (toggleable in Settings): `Alt+W+C` (Change), `Alt+W+P` (Pin), `Alt+W+H` (Halt/Pause), `Alt+W+G` (Gallery).
- **Smarter Library & Multi-Monitor**:
  - Fisher-Yates shuffle bag (no repeats until every wallpaper is shown) + 50-entry history (`Previous`).
  - Named **Wallpaper Buckets** (theme subsets) with live checklist management.
  - Independent vs. synchronized multi-monitor mode.
  - Off-thread parallel WIC decoding supporting `.jpg`, `.jpeg`, `.png`, `.bmp`, `.jfif`, `.webp`, `.tif`, and `.tiff`.
- **Power & Fullscreen Awareness + Auto-Updater**: Pauses automatically during fullscreen apps or on battery power, with built-in GitHub Releases update checking and one-click silent install.

## Requirements (Building from Source)

- Windows 10 / Windows 11
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (Windows Desktop)
- [Inno Setup 6](https://jrsoftware.org/isinfo.php) (for building the `.exe` installer)

## Building & Testing

```powershell
# Build Release
dotnet build WallpaperCycle.csproj -c Release

# Run unit tests (72 tests)
dotnet test WallpaperCycle.Tests\WallpaperCycle.Tests.csproj

# Build self-contained installer
.\installer\build-installer.ps1 -Version 1.1.0
```

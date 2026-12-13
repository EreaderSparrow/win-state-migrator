# WAOM — Windows All-In-One Maintenance

**The flagship, 100% offline-first Windows 11 maintenance, hardware control, real-time local AI voice studio, Linux-inspired file manager, WHQL driver updater, and system state suite — engineered into a single native `.exe`.**

Zero cloud accounts. Zero background bloatware. Zero telemetry. Available as both a **Windows Setup Installer (`WAOM_Setup_win_x64.exe`)** and a **Zero-Install Portable Binary (`WAOM.exe`)**.

---

## Why WAOM Exists

Modern Windows PCs end up running half a dozen heavy vendor daemons at once—Gigabyte Control Center (`GCC`), Thermalright `TRCC`, Corsair `iCUE`, Armoury Crate, bloated audio suites, third-party cleaners, and scattered backup tools—consuming gigabytes of RAM and fighting over USB/HID locks.

**WAOM (Windows All-In-One Maintenance)** replaces all of them with one unified, open-source dark-mode studio built on **.NET 9, native Win32/COM, WinUSB, OpenRGB SDK, and DirectML**.

---

## Core Modules & Capabilities

### 1. Universal RGB Controller & Interactive AIO Watercooler LCD Studio
* **Multi-Brand OpenRGB Hardware Engine:** Unified lighting control across **Gigabyte, ASUS, MSI, ASRock, Sapphire, Corsair, Razer, Logitech, RAM sticks, and ARGB fan hubs**—with automatic vendor HID lock isolation (`GigabyteUpdateService`, `GCC`, `TRCC`, Windows Dynamic Lighting).
* **Per-Zone ARGB Header Resizing & Persistence:** Configure exact LED counts (`12–120+` LEDs) per motherboard 3-pin 5V ARGB header (`D_LED1`, `D_LED2`), run per-header isolation & chase tests, adjust **Master Brightness (`0–100%`)** and **Effect Speed**, and persist zone configurations across reboots.
* **Interactive `320×320` WYSIWYG AIO LCD Layout Studio:** Native WinUSB driver (`VID_87AD&PID_70DB`) for Thermalright / ChiZhu pump screens:
  * **Drag-and-Drop Telemetry Canvas:** Independent movable/resizable widgets for `CPU Temp`, `CPU Load`, `CPU Power (W)`, `GPU Temp`, `GPU Load`, `GPU Power (W)`, `Pump & Fan RPM`, `RAM Usage`, `Live Clock`, and `Custom Text` with snap-to-center crosshair guides and Z-index layering.
  * **Crisp Outlined Numbers or Glass Cards:** Style each widget as bare outlined/shadowed numbers over bright animated GIFs or customizable rounded cards, picked via a **glide-over HSV Color Wheel + Intensity popover**.
  * **Broadcast-Grade `RGB565` Pixel Pipeline:** Full-canvas GIF89a disposal compositing, 2-pass separable **Lanczos-3** resampling, Bayer 4×4 16-bit ordered dithering, Big-Endian/Little-Endian `RGB565`/`BGR565` wire control, and Brightness/Contrast/Gamma/Saturation calibration.
  * **Silent Background Tray Boot Mode:** Set Launch Default RGB and AIO LCD profiles in **Settings** to run silently in a lightweight system tray host (`~45 MB` RAM) at Windows logon without opening the main window.

### 2. Linux-Inspired File Explorer & Cross-Drive Mover
* **Full Win32 Filesystem CRUD:** Recycle Bin soft delete (`IFileOperation` / `SHFileOperationW`), `Shift+Delete` permanent delete, **automatic mounted `.iso` virtual-drive detection & 1-click unmount**, Win32 Restart Manager (`rstrtmgr.dll`) locking-process diagnostics, case-only NTFS inline `F2` rename, `Ctrl+Shift+N` New Folder, New File, Cut/Copy/Paste (`Ctrl+X`/`C`/`V`), Duplicate (`Ctrl+D`), and `Alt+Enter` Properties (with NTFS **Size on Disk** & attribute toggles).
* **Power-User Ergonomics:** Real recursive background folder sizes (`Size (Absolute)` head-to-head sorting), **`Ctrl+H` Hidden & System items toggle**, multi-select bulk-action bar, native `.zip` & `.7z` compress/extract, live `64 KB` directory watcher sync, line-numbered UTF-8 preview, automatic `xxd` 16-byte hex + ASCII dump, and detachable multi-monitor **Pop-Out** windows.
* **Advanced Multi-Drive Search:** Filter across `C:`, `D:`, `E:`, etc. by media presets, custom extensions, wildcards/regex, byte range, and modified dates with size-verified cross-drive moves.

### 3. Sound, 10-Band EQ & 100% Local AI Neural Voice Changer
* **Offline DirectML RVC v2 Neural Voice Conversion:** Runs real-time local AI voice models natively on **NVIDIA, AMD Radeon, Intel Arc GPUs**, or multi-core CPU via ONNX Runtime DirectML—zero Python, zero cloud latency.
* **3 Live-Selectable Streaming DSP Engines (`A / B / C`):**
  * **Method A — Fast Low-Latency Causal SOLA (`~115 ms`):** Minimum mouth-to-ear latency with full-period SOLA phase alignment, speech-gated fast AGC, and `300 ms` sentence-tail hangover.
  * **Method B — High-Context Lookahead HD (`~210 ms`):** `50 ms` future-phoneme ContentVec lookahead + `960 ms` persistent embedding cache and continuity-locked F0 gap bridging for natural connected sentences.
  * **Method C — Hybrid Consonant-Preserving + Soft-Expander (`~150 ms`):** Time-aligned `>3.2 kHz` clean fricative/consonant residual injection (`s/sh/f/t/k/p`) paired with a `3:1` soft-knee downward expander.
* **100% Self-Contained 10-Band EQ, Per-Device Saved Presets & Zero-Setup `WinState Virtual Mic`:** Bundles a built-in headless x64 Windows APO DSP runtime (zero external Equalizer APO or `DeviceSelector` app needed) with in-app native EQ Device Manager, custom named per-device presets for both **Speakers/Headphones** and **Microphones**, optional 24/7 hardware-level Studio Mic EQ, YIN Auto-Tune, and automatic Discord virtual mic routing.

### 4. System Speed, Task-Manager-Parity Startup Manager & 1-Click Win11 Debloat
* **Complete Windows Startup Apps Manager:** Aggregates all 5 Windows startup sources—**UWP / Store `StartupTask` hives** (`PC Manager`, `Terminal`, `Mobile devices`, `Defender`), **64-bit & 32-bit `WOW6432Node` Registry `Run`/`RunOnce`**, **User & All-Users Startup Folders** (with native `.lnk` target resolution), and **Logon Scheduled Tasks**—with Authenticode Publisher metadata, color-coded Source badges, `StartupApproved` Task Manager sync, and `+ Add Startup Entry`.
* **Junk & Shader Cache Cleaner + Pro Gaming Tweaks:** Safely cleans Temp, NVIDIA/AMD/DirectX shader caches, crash dumps, and browser disk caches *(never touches passwords or history)*; unlocks **Ultimate Performance** power plan, HAGS, Game Mode, and MMCSS low-latency scheduling.
* **1-Click Win11 Debloat (with Undo):** Disables Copilot, Recall AI, Telemetry, Bing Start ads, OneDrive bloat, Taskbar Widgets (`Windows Web Experience Pack` removal compatible with Win11 24H2 `UCPD`), and 45+ preinstalled stub apps while keeping Store, Xbox Gaming Services, Terminal, Calculator, Photos & Snipping Tool intact.

### 5. Official WHQL Driver Updater & Multi-Monitor Display Layouts
* **WHQL Hardware Driver Catalog:** Scans Microsoft's official Windows Update driver catalog (`Type='Driver'`), shows exact **Before → After** driver versions, backs up existing drivers (`pnputil`), and creates pre-update System Restore Points.
* **Multi-Monitor Display Layouts:** Captures and auto-switches desktop icon grids and app window positions across `1`, `2`, or `3+` monitor topologies—even automatically when plugging or unplugging a screen.

### 6. Universal Game-Save & App State Migrator
* **20,000+ Game Save Database:** Detects official launcher saves (Steam `userdata`, EA, Ubisoft, Rockstar, `Saved Games`), **13+ console emulators** (RPCS3, PCSX2, Dolphin, Ryujinx, Cemu, RetroArch, PPSSPP, Xenia, Vita3K, shadPS4), mod managers, standalone/repacked Steam-emu saves across any drive, and PCGamingWiki/Ludusavi manifests.
* **Smart Merge & Keep Latest + VSS:** Backs up locked files via Volume Shadow Copy (**VSS**), compresses with **Zstd**, verifies **SHA-256** integrity, and deduplicates snapshots automatically.

---

## Download & Installation

Grab the latest release from **[GitHub Releases](https://github.com/EreaderSparrow/win-state-migrator/releases)**:

| Package | Best For | Details |
| :--- | :--- | :--- |
| **`WAOM_Setup_win_x64.exe`** | **Standard Desktop Install** | Installs to `Program Files\WAOM`, adds Start Menu & Desktop shortcuts, optional Windows boot integration, and clean Add/Remove Programs uninstaller. |
| **`WAOM.exe`** | **Portable / USB Drive** | Single standalone self-contained `.exe`. Zero installation or `.NET` runtime required—double-click from any folder or thumb drive. |

---

## Building from Source

Requires the **[.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)** on Windows 10 / 11 (`x64`).

```powershell
# 1. Build solution
dotnet build WinStateMigrator.sln -c Release

# 2. Run 150+ xUnit verification tests
dotnet test WinStateMigrator.sln -c Release

# 3. Publish standalone portable single-file WAOM.exe
dotnet publish src/WinStateMigrator.App/WinStateMigrator.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -p:DebugSymbols=false -o dist

# 4. Build standalone Windows Setup Installer (embeds dist/WAOM.exe)
dotnet publish tools/WaomInstaller/WaomInstaller.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o dist_installer
```

---

## License & Privacy

Open-source software built for the Windows enthusiast community. **100% local execution**—your files, microphone audio, hardware telemetry, and system configuration never leave your machine.

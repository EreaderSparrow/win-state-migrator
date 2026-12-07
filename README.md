# WinState Migrator

**A portable, offline-first Windows 11 backup, universal game-save migrator, Linux-inspired file explorer, multi-drive file mover, system speed cleaner, and 1-click Windows 11 debloater — all in a single standalone `.exe`.**

Zero installation. Zero telemetry. Runs directly from any folder or USB drive.

---

## Quick Start (Download & Run)

1. Go to the **[Releases](https://github.com/EreaderSparrow/win-state-migrator/releases)** page on the right and download **`WinStateMigrator.exe`**.
2. Double-click **`WinStateMigrator.exe`** — no installer or `.NET` runtime required.
3. *(Optional, recommended for full power)* Click the **`Admin`** button at the top-left of the sidebar if you want:
   - Volume Shadow Copy (**VSS**) for backing up locked files
   - Toggling **Machine-wide** startup apps
   - Machine-wide **Win11 Debloat** & **System Speed** tweaks

---

## How to Use Each Section

### 1. Categories — Backup & Restore Independently
Every category has its own dedicated workspace with a **`Backup | Restore`** toggle at the top-right so you can back up or restore any category on its own:

- **Gaming** — Detects game saves from official launchers (Steam `userdata`, Ubisoft, EA, Rockstar, `Saved Games`, `Documents\My Games`), **all major console emulators** (RPCS3, PCSX2, Dolphin, Ryujinx, Yuzu/Suyu, Cemu, PPSSPP, RetroArch, DuckStation, Xenia, Vita3K, shadPS4), mod managers (BakkesMod, Vortex, MO2), and **standalone/repacked/Steam-emulator games** (`RUNE`, `CODEX`, `Goldberg`, `GSE Saves`, `OnlineFix`, `EMPRESS`, `SmartSteamEmu`, `TENOKE`, `FLT`, `CPY`, `SKIDROW`, plus portable in-folder saves across any drive you check: `C:`, `D:`, `E:`, etc.).
  - **Pro Tip:** Click **`Update 20,000+ Game DB (Ludusavi)`** once to cache the open-source PCGamingWiki manifest — it adds 18,000+ games and automatically translates numeric Steam AppIDs (like `1091500`) into real game titles (*Cyberpunk 2077*).
- **Software** — App configs and dotfiles (Discord, Chrome, Edge, Brave, Firefox, VS Code, Cursor, OBS Studio, Vegas Pro, ShareX, PuTTY, 7-Zip, WinSCP, and AppData configs with caches pruned).
- **Downloads** — Dedicated Downloads folder view.
- **Profile** — Documents, Pictures, Videos, Desktop, and Saved Games.
- **User Data** — Any custom folders you pin from exploring `C:\` or other drives.

> **Merge & Keep Latest (Default):** When backing up into an existing backup folder, WinState Migrator merges both into **1 unified copy** and keeps only the **latest version** of every file.

---

### 2. Backup Manager
Manage all your snapshots in one place:
- Click **`Scan Backups`** on your backup root folder (e.g., `D:\WinStateBackups`).
- Check **2 or more snapshots** and click **`Merge Selected (Keep Latest)`** to combine them into a single deduplicated backup (keeping only the newest copy of duplicate files and verifying SHA-256).
- Verify SHA-256 integrity, load any snapshot straight into Restore, inspect its folder, or send old snapshots to the Recycle Bin.

---

### 3. Linux-Inspired File Explorer & Rearrangeable Layouts
Click any item in a category to immediately inspect its directory in the side-by-side **File Explorer**, or open **File Explorer** full-screen from the sidebar:
- **Real Recursive Folder Sizes & Absolute Size Sort:** Folders calculate their real sizes in the background so **`Size (Absolute)`** compares folders, `.zip`, `.exe`, `.mp4`, and everything else head-to-head by true byte size.
- **Views:** Switch between **Compact (`ls -la`)**, **Detailed**, and **Tiles**.
- **Nerd Features:** Clickable path breadcrumbs, editable path bar, `.*` hidden files toggle, line-numbered UTF-8 config preview, automatic **`xxd`-style 16-byte hex + ASCII dump** for binary save files, on-demand **SHA-256**, **Terminal** here (`wt.exe`/PowerShell), **Explorer**, **Copy**, and **`+ Pin`**.
- **Rearrangeable & Detachable Panes:** Drag any divider freely, switch layouts (`Side-by-Side`, `Swapped`, `Top / Bottom`, `Focus List`, `Focus Explorer`), or click **`Pop Out`** to detach File Explorer / Advanced Search into independent native windows with full Windows 11 Snap & multi-monitor support.

---

### 4. Advanced Search & Cross-Drive File Mover
Built for finding large files across all your drives and moving them manually:
- Filter by **Drives** (`C:`, `D:`, `E:`, etc.) or a specific folder.
- Multi-select **File Type Presets** (**Videos**, **Images**, **Audio**, **Archives**, **Documents**, **Executables**, **Game Saves**, **Code & Configs**) + **Custom Extensions** (e.g. `.veg, .prproj, .blend`).
- Filter by **Partial Name / Wildcard / Regex**, **Min & Max Size** (`B`/`KB`/`MB`/`GB`), and **Modified Date**.
- Select files and click **`Move Selected`** (safe copy + size verification before deleting source across drives), **`Copy Selected`**, **`Inspect`**, or **`Recycle Bin`**.

---

### 5. System Speed & Cleaner
- **Junk & Cache Cleaner:** Safe CCleaner-style scan & cleanup for User/Windows Temp, GPU shader caches (NVIDIA/AMD/DirectX), crash dumps, browser disk caches *(never touches passwords, history, or bookmarks)*, Windows Update cache, and Recycle Bin.
- **Startup Apps Manager:** View and non-destructively toggle `User`, `Machine`, and `Startup Folder` apps on/off via Windows' native `StartupApproved` mechanism.
- **Windows Speed & Pro Tweaks (`1-Click Boost!` + `Restore Defaults`):** Unlocks & activates the hidden **Ultimate Performance** power plan, enables **HAGS** & **Game Mode**, applies **MMCSS Gaming Scheduler** (`SystemResponsiveness=0`, disables `NetworkThrottlingIndex`), disables **Power Throttling**, disables **NTFS Last-Access SSD writes**, speeds up menus/shutdown, optional 1:1 raw mouse, and flushes DNS.

---

### 6. Win11 Debloat (1-Click)
Simple, beginner-friendly cleanup inspired by `Win11Debloat` — just click **`Debloat!`** (with **`Undo / Restore Defaults`** and **`Open Logs`** right next to it):
- Disables **Windows Copilot & Recall AI**
- Disables **Telemetry, Ads, Start/Lock-Screen Spotlight, Bing Start Search, DiagTrack & 10 Telemetry Scheduled Tasks**
- Uninstalls & disables **OneDrive** bloat safely *(never touches your local files)*
- Frees RAM by disabling **Background UWP Apps, Widgets, Edge Background Boost & GameDVR**
- Removes **45+ preinstalled bloatware & sponsored stub apps** *(keeps Microsoft Store, Calculator, Photos, Snipping Tool, Windows Terminal, Notepad & Xbox Gaming Services)*
- Restores the **Classic Windows 10 Right-Click Context Menu**, shows file extensions, and refreshes `explorer.exe` immediately.
- Persistent logs are saved to `%LOCALAPPDATA%\WinStateMigrator\logs\winstate_ops.log`.

---

### 7. Sound, Mic & Local AI Neural Voice Changer (`v1.7.1`)
- **100% Offline Local AI Neural Voice Changer (RVC v2 • NVIDIA & AMD DirectML):** Runs real-time neural voice conversion natively on **NVIDIA GeForce, AMD Radeon, Intel GPUs**, or multi-threaded CPU via ONNX Runtime DirectML (zero Python, zero CUDA bloat) with automatic Noise-Gate idle bypass (`0%` GPU/CPU at rest) and phase-aligned SOLA crossfading.
- **Built-In `WinState Virtual Mic` for Discord & Games:** Auto-provisions a signed virtual loopback mic and temporarily routes Windows Default Mic while streaming so Discord/games hear your voice effects immediately—then restores your real mic automatically on stop/exit.
- **7 Curated AI Voices + Custom `.onnx` Import + 13 DSP Presets:** Includes **AI Rick Grimes (TWD — 48 kHz HD)**, **AI Sultry Feminine**, **AI Anime / Bright Girl**, **AI Studio HD Woman (48 kHz)**, **AI Natural Girl**, **AI Afro Melodic Baritone**, and **AI Deep Narrator** (cached offline in `%LOCALAPPDATA%\WinStateMigrator\ai_voices\` with SHA-256 verification), `+ Import .onnx`, real-time YIN Auto-Tune, Studio Mic Enhancer, and **Per-Device 10-Band Speaker/Headphone EQ**.

---

### 8. RGB & AIO Watercooler LCD, WHQL Driver Updates & Display Layouts
- **Universal RGB & Native AIO LCD:** Unified **OpenRGB SDK** lighting controller + native WinUSB driver (`VID_87AD&PID_70DB`) for Thermalright/ChiZhu AIO cooler LCDs (animated GIFs + live CPU/GPU temps).
- **Hardware & WHQL Driver Updates:** Scans Microsoft's official Windows Update driver catalog (`Type='Driver'`), displays Before/After versions, supports 1-click driver backup (`pnputil`), and creates pre-update System Restore Points.
- **Multi-Monitor Display Layouts:** Saves and auto-switches desktop icon & window layouts per monitor count (`1 / 2 / 3` screens) with smart category arrangement and startup auto-apply.

---

## Building from Source

Requires [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) on Windows.

```powershell
# Build solution
dotnet build WinStateMigrator.sln

# Run unit & integration tests
dotnet test WinStateMigrator.sln

# Publish standalone single-file portable .exe
dotnet publish src/WinStateMigrator.App/WinStateMigrator.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -p:DebugSymbols=false -o dist
```

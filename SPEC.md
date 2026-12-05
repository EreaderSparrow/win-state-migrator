# Project Specification: Reinstall-Safe Windows User State & App Config Backup Utility

## 1. Objective & Core Concept
Build a lightweight, portable Windows desktop utility designed for power users, gamers, and developers who periodically wipe and reinstall Windows (or migrate to a new Windows drive). Unlike traditional disk-imaging tools or generic file backups, this application snapshots **user state, application configurations, game saves, mod directories, developer dotfiles, and portable registry settings** into a self-contained, structured archive on an external/secondary drive—and features a **Smart Restore Engine** that safely merges those configurations back into a fresh Windows installation without overwriting new program binaries or breaking paths when usernames or drive letters change.

## 2. Target Tech Stack
* **Language / Framework:** C# / .NET 9 (`net9.0-windows`, self-contained single-file `.exe`) paired with a native Windows 11 Fluent dark-mode WPF desktop UI (using .NET 9's built-in Fluent `ThemeMode="Dark"`).
  * *Why C# / .NET 9 WPF over Rust + Tauri or WinUI 3:*
    * **Native Windows Registry APIs:** First-class `Microsoft.Win32.Registry` support without unsafe FFI wrappers.
    * **Volume Shadow Copy (VSS):** Clean COM / WMI / P/Invoke interop with Windows VSS APIs.
    * **True Single-Binary Portability:** `PublishSingleFile=true` + `SelfContained=true` produces a portable executable that runs directly off an external drive on a clean Windows install (unlike WinUI 3, which requires the Windows App Runtime or unpackaged bootstrapper DLLs, and unlike Tauri, which requires WebView2 + Rust/Node toolchains).
    * **Zero External Tooling Overhead:** Builds out-of-the-box with the installed .NET 9 SDK.
* **Packaging:** Runs as a standalone portable executable directly from an external backup drive (no installer required on either the old or fresh Windows machine).
* **Storage Format:** Uncompressed or Zstandard (`.zst`) structured directory tree on the target backup drive accompanied by a `manifest.json` containing SHA-256 checksums, original environment variable tokens, source metadata, and timestamped snapshots.

## 3. Key Architecture & Core Features

### A. Intelligent Discovery & Categorized Scanner
Instead of forcing the user to manually hunt through hidden directories, the app scans the system and presents a categorized checklist with size estimates and item counts:
1. **Standard & Hidden User Profile Data:**
   * `Documents`, `Desktop`, `Downloads`, `Pictures`, `Videos`, `Saved Games`
   * Root profile dotfiles and developer folders: `.ssh`, `.gitconfig`, `.gnupg`, `.aws`, `.kube`, `.config`, PowerShell profiles (`Documents\PowerShell`), Windows Terminal `settings.json`.
2. **Smart AppData Harvester (`Roaming`, `Local`, `LocalLow`):**
   * Excludes bloated ephemeral caches (`Cache`, `Code Cache`, `GPUCache`, `CrashDumps`, `Temp`, `shader_cache`, Electron `Cache` folders) using a curated ignore-list so backups stay fast and compact.
   * Highlights known high-value targets: game save directories, mod managers (e.g., BakkesMod, Vortex, Mod Organizer 2), emulators (RPCS3, PCSX2, Dolphin, Yuzu/Ryujinx), ReShade presets, OBS profiles, Discord/browser bookmarks & extensions, and IDE configs (VS Code, Cursor).
3. **Curated App & Game Signature Database (`signatures.toml`):**
   * An extensible TOML rule engine mapping popular games, launchers, and utilities to their exact save paths, config files, and specific `HKEY_CURRENT_USER\Software\<Vendor>\<App>` registry keys (e.g., PuTTY sessions, ShareX configs, 7-Zip settings, custom mouse/keyboard profiles, game `.ini` configs).
4. **Installed Software Inventory Export:**
   * Exports a `winget` / Chocolatey / Scoop package list (`installed_apps.json`) plus a list of non-store executables so the user can batch-reinstall their apps on the fresh Windows instance with one click before restoring configs.
5. **Custom Path & Root-Drive Scanner:**
   * Scans `C:\` root for non-standard user folders (e.g., `C:\Games`, `C:\Dev`, `C:\Tools`) and lets users pin custom directories.

### B. Path-Normalized Backup Engine
* **Environment Tokenization:** During backup, store paths relative to abstract tokens (`%USERPROFILE%`, `%APPDATA%`, `%LOCALAPPDATA%`, `%DOCUMENTS%`, `%PROGRAMDATA%`) rather than hardcoded `C:\Users\OldUsername\...` strings.
* **Volume Shadow Copy (VSS) Support:** Use Windows VSS when reading locked files (such as active browser databases, SQLite files, or background tray apps) so the user does not have to manually close every running app before backing up.
* **Incremental Sync & Verification:** Support fast incremental updates to an existing backup folder (comparing file size + mtime + SHA-256) and verify integrity upon completion.

### C. "Smart Restore" & Reinstall-Aware Merge Engine (Critical Feature)
When run from the external drive on a **fresh Windows installation**, the restore engine must handle the realities of a clean OS:
1. **Username & Drive Letter Remapping:** Automatically resolves `%USERPROFILE%`, `%APPDATA%`, and `%LOCALAPPDATA%` to the *new* Windows user account, even if the username or Windows drive letter changed.
2. **Pre-Install vs. Post-Install Safe Merging:**
   * **Config-Only Overlay:** Restores settings, saves, plugins, and profiles *without* copying over old `.exe` binaries, `.dll`s, or corrupted cache folders that would conflict with freshly installed programs.
   * **Conflict Resolution Modes:** Per-category or global rules: *Overwrite Existing*, *Keep Newer*, *Skip if Exists*, or *Backup Existing to `.bak` Before Overwriting*.
   * **Deferred / Watch-Mode Restore (Optional Tray/Watcher Mode):** If the user hasn't reinstalled a specific program yet, allow staging its config/registry bundle and automatically applying it as soon as the target application folder is detected—or let the user re-run the portable app anytime to selectively restore configs for newly reinstalled apps.
3. **Safe Registry & File Re-Pathing:**
   * Imports exported `.reg` / structured registry keys into `HKEY_CURRENT_USER`, automatically rewriting any embedded legacy path strings (`C:\Users\OldName\...`) inside `REG_SZ` / `REG_EXPAND_SZ` values to match the new `%USERPROFILE%`.
   * Performs optional text-based path replacement inside `.ini`, `.json`, `.xml`, and `.cfg` config files where absolute user paths were hardcoded by apps.
4. **Dry-Run Preview:** Before writing a single file or registry key on the new OS, display a clear diff/summary showing exact destination paths, file counts, total size, and any registry keys that will be modified.

## 4. UI / UX Requirements
* **Dark-mode native desktop UI** with two clear primary workflows: **Backup System State** and **Restore to This PC**.
* **Visual Storage Breakdown:** Tree view with checkboxes, search/filter bar, size badges, and toggle switches for "Exclude Cache/Temp Files" and "Include Registry Settings".
* **Live Progress & Audit Log:** Real-time throughput (MB/s), current file indicator, skipped/locked file warnings, and an exportable `restore_report.log` after every operation.
* **Zero Telemetry / 100% Offline:** No cloud accounts, no background services left behind after closing, and no external network calls unless the user explicitly triggers `winget` batch app installation.

## 5. Implementation Roadmap
1. **Architecture & Schemas:** Project directory layout, `manifest.json` schema, and `signatures.toml` starter database (15+ real-world rules).
2. **Core Engine (`WinStateMigrator.Core`):** Discovery Scanner, Cache-Filtering Path-Normalized Backup Engine (with VSS fallback), and Path-Remapping Smart Restore Engine (with registry string rewriting & dry-run diffing).
3. **Desktop UI (`WinStateMigrator.App`):** Native .NET 9 Fluent dark-mode WPF UI wired to the backend engines.
4. **Portable Packaging:** Single-file self-contained `win-x64` release build profile.

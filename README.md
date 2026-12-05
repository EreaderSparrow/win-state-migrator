# WinState Migrator

A lightweight, portable, reinstall-safe Windows user state, application config, game save, and registry backup & smart restore utility.

> See [SPEC.md](./SPEC.md) for the full technical specification and roadmap.

## Tech Stack
- **Core Engine (`WinStateMigrator.Core`):** C# / .NET 9 (`net9.0-windows`) — native Windows Registry APIs, Volume Shadow Copy (VSS) support, path-tokenized snapshots, SHA-256 verification, and safe config/registry re-pathing.
- **Desktop UI (`WinStateMigrator.App`):** Native .NET 9 WPF with Windows 11 Fluent dark theme (`ThemeMode="Dark"`).
- **Packaging:** Self-contained single-file portable `.exe` (`win-x64`) designed to run directly from an external/secondary drive with zero installation.

## Project Structure
```text
win-state-migrator/
├── SPEC.md                          # Full project specification
├── README.md
├── WinStateMigrator.sln
├── config/
│   └── signatures.toml              # Curated app, game, emulator & dev tool rules
├── schemas/
│   └── manifest.schema.json         # JSON Schema for backup manifest.json
├── src/
│   ├── WinStateMigrator.Core/       # Scanner, Backup Engine, Smart Restore Engine, VSS & Registry
│   └── WinStateMigrator.App/        # Native Fluent Dark-Mode WPF Desktop UI
└── tests/
    └── WinStateMigrator.Core.Tests/ # Unit tests for path tokenization, filtering & diffing
```

## Building & Running
Requires [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0) on Windows.

```powershell
# Build entire solution
dotnet build WinStateMigrator.sln

# Run automated unit & integration tests
dotnet test WinStateMigrator.sln -c Release

# Run the desktop app
dotnet run --project src/WinStateMigrator.App

# Publish standalone portable single-file .exe (outputs to publish/win-x64/WinStateMigrator.exe)
dotnet publish src/WinStateMigrator.App -p:PublishProfile=PortableWinX64
```

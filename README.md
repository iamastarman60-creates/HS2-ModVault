# HS2 ModVault & Dependency Doctor

An offline Windows desktop (WPF) and CLI toolkit for managing large **Honey Select 2 DX** (BetterRepack) mod installs—built for speed, zero external dependencies, and strict non-destructive safety.

## Safety First
* **Never permanently deletes your files.** Every cleanup action defaults to a **Dry-Run preview** and moves files into a reversible timestamped folder (`_HS2ModVault_Quarantine\<batch>\`) with SHA-256 verification and an `undo_manifest.json` for 1-click restore.
* **Protected Core Mods:** Shaders, UncensorSelector packs, and Maps are automatically protected from bulk unused cleanup.
* **Zero-Copy Profiles:** Uses native Windows NTFS junctions and hard links (no Administrator privileges required, 0 bytes duplicated on disk, and 1-click revert back to a standard `mods\` folder).

## Features

### 1. Health Audit ("The Doctor")
Multi-threaded read-only scanner for `mods\`, `BepInEx\plugins`, `BepInEx\patchers`, `BepInEx\config`, and `BepInEx\LogOutput.log`:
* Detects wrong-game zipmods (e.g. AI Girl archives skipped by Sideloader)
* Separates superseded duplicate mod versions (`MOD-002`) from cross-author GUID collisions (`MOD-006`)
* Resolves `LogOutput.log` face-skin head-ID mismatches directly to their `.zipmod` path
* Detects duplicate plugin DLLs across subfolders, conflicting patcher families, missing SplashScreen GUI executables, disabled `.dl_` leftovers, and orphaned `.cfg` files

### 2. Offline Card/Scene Parser & Mod Cleaner
Reads HS2 character cards (`【AIS_Chara】`), coordinate cards (`【AIS_Clothes】`), and StudioNEOV2 scenes offline (without launching Unity):
* Cross-references `UserData\` against `mods\` (including Sideloader GUIDs, UncensorSelector sub-GUIDs, and `.unity3d` assetbundles)
* Surfaces **Used vs. Unused Mods** sorted by size to identify dead weight
* **Drag-and-Drop Missing Mod Checker:** drop any card or scene PNG to see installed mods vs. missing GUIDs
* **Idle Asset Auto-Recovery:** automatically sweeps Quarantine, inactive Profile MasterMods, disabled files (`.zipmod_` / `.dl_`), and loose backup folders inside your HS2 directory to activate missing mods/plugins in 1 click

### 3. Zero-Copy Profile Switcher & Scene Suitcase Packer
* Switch between `Full (Master)`, `UsedOnly`, `LightweightHScene`, and `StudioFocus` profiles in milliseconds without copying gigabytes of mods
* **1-Click Scene Suitcase Packer:** bundle any Studio scene or character card PNG + only its required `.zipmod` dependencies + a manifest `README_SUITCASE.txt` into a single portable `.zip`

## Quick Start (GUI)
1. Download and extract `HS2_ModVault_v1.0.0.zip` from [Releases](https://github.com/iamastarman60-creates/HS2-ModVault/releases).
2. Run `HS2ModVault.exe` (requires [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0), or use the self-contained build if provided).
3. Browse to your Honey Select 2 DX root folder and click **Run Health Audit** or **Scan Card/Mod Usage**.

## CLI Usage
```powershell
# Read-only health audit
HS2ModVault.Cli.exe audit "D:\Games\HoneySelect2DX" --json audit.json --md audit.md

# Preview safe quarantine (dry-run by default; pass --apply to move)
HS2ModVault.Cli.exe quarantine "D:\Games\HoneySelect2DX" --dry-run

# Restore a quarantine batch
HS2ModVault.Cli.exe undo "D:\Games\HoneySelect2DX" --list
HS2ModVault.Cli.exe undo "D:\Games\HoneySelect2DX" <BatchId> --apply

# Used vs. Unused mod report & single PNG check
HS2ModVault.Cli.exe usage "D:\Games\HoneySelect2DX" --top 25
HS2ModVault.Cli.exe check "D:\Games\HoneySelect2DX" "path\to\scene.png" --recover --apply

# Pack a Studio scene + required mods into a portable .zip
HS2ModVault.Cli.exe pack "D:\Games\HoneySelect2DX" "path\to\scene.png" --out SceneSuitcase.zip --apply

# Zero-copy mod profiles
HS2ModVault.Cli.exe profile "D:\Games\HoneySelect2DX" status
HS2ModVault.Cli.exe profile "D:\Games\HoneySelect2DX" init --apply
HS2ModVault.Cli.exe profile "D:\Games\HoneySelect2DX" build UsedOnly_Lean --preset UsedOnly --apply
HS2ModVault.Cli.exe profile "D:\Games\HoneySelect2DX" switch UsedOnly_Lean --apply
```

## Building from Source
Requires the **.NET 10 SDK** on Windows:
```powershell
dotnet build -c Release
powershell -ExecutionPolicy Bypass -File .\build-release.ps1
```

## Feedback & Contributions
This is an early open-source release—honest feedback, bug reports (especially edge-case card/scene formats or BetterRepack layouts), and workflow suggestions are very welcome via GitHub Issues.

## License
MIT License — see [LICENSE](LICENSE).

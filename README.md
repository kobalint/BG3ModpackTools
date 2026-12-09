<div align="center">
  <img src="src/BG3ModpackTools.App/Assets/app_icon.png" width="110" alt="BG3 Modpack Tools Icon" />

  # BG3 Modpack Tools

  **Portable Windows modpack profile switcher, Cloud/LAN modpack syncer, co-op verifier, and single-copy Vault toolkit for Baldur's Gate 3**

  [![Release](https://img.shields.io/github/v/release/kobalint/BG3ModpackTools?color=C8433B&label=Release)](https://github.com/kobalint/BG3ModpackTools/releases/latest)
  ![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11-0078D4?logo=windows)
  ![.NET](https://img.shields.io/badge/.NET-8.0%20WPF-512BD4?logo=dotnet)
  ![Tests](https://img.shields.io/badge/Tests-11%20Suites%20Passing-22C55E)
  ![Built With](https://img.shields.io/badge/Built%20With-Vibe%20Coded-9333EA)
  ![License](https://img.shields.io/badge/License-MIT-22C55E)
</div>

---

> [!WARNING]
> **Early Preview / Vibe Coded — Needs Broader Testing**
>
> This project was **vibe coded** (built iteratively with AI assistance) to replace manual `.bat` scripts for switching between Baldur's Gate 3 modpack profiles, verifying co-op parity, and syncing modpacks across PCs.
>
> It works well in daily local use and passes an **11-suite automated sandbox test harness**, and it is built with non-destructive safety mechanisms (in-place `.bg3mpm_orig` backups of replaced game files, automatic `modsettings.lsx.bak` backups, and a running-game process guard). **However, it still needs wider community testing across diverse mod setups.** Please back up your BG3 `Mods` folder, `Data` folder, `bin` folder, and `modsettings.lsx` before experimenting, and feel free to open an issue if you run into any bugs!

---

## Why BG3 Modpack Tools?

In **Baldur's Gate 3**, simply removing a `.pak` from your active load order in **BG3ModManager** does not keep campaigns clean, synced, or multiplayer-ready:
- **Override `.pak` files** (mods that override `Public/Shared/`, `Mods/GustavDev/`, `Video/`, or omit `meta.lsx`, such as *HighlightEverything*, *NoIntro*, *Mod Configuration Menu*, *ASTRL Lifelike*, or *Unique Tav / KAVT*) are loaded automatically whenever they sit in your `Mods` folder.
- **Loose `Data/` and `bin/` mods** (such as *Mari's Makeup/Tattoo*, *Unique Tav* loose assets under `Data/Generated/`, *Native Mod Loader* `bink2w64.dll`, *Native Camera Tweaks*, *WASD Character Movement*, and *BG3 Script Extender*) live inside the game directory and must be parked out of the way when switching to a vanilla or co-op profile.
- **Co-op multiplayer parity & cross-PC syncing:** Different mod `.pak` versions (even with the same filename) or leftover `Data\Patch*.pak` hotfix files from earlier patches trigger `GustavX` / mod mismatch errors in multiplayer. Sharing huge `.7z` packs manually over chat gets tedious quickly.

**BG3 Modpack Tools** works alongside **BG3ModManager** `.json` load orders to switch full profiles cleanly while keeping **only one copy of each mod binary on disk** (keyed by SHA-256 content hash), syncing only changed files over Cloud/LAN, and verifying co-op setups down to every SHA-256 hash.

---

## Screenshots

### Modpack Profiles & Load Order Editor (Dark Mode)
Manage multiple modpack loadouts and mod versions across profiles, switch mod versions inline with a per-mod dropdown, reorder mods via drag-and-drop or right-click **Send to position**, click **Export Order to Game** for one-click `modsettings.lsx` & BG3ModManager `LastExported.json` sync, launch DX11/Vulkan, or install Script Extender from the sidebar.

![Modpack Profiles - Dark Mode](docs/screenshots/profiles-dark.png)

### Modpack Sync & Share — Cloud, Google Drive & Direct LAN
Publish and pull modpacks between machines or friends transferring **only changed files (SHA-256 delta)** via synced Cloud folders (Google Drive Desktop, OneDrive, SMB), direct Google Drive REST API (OAuth2 PKCE), or direct peer-to-peer LAN with automatic UDP discovery and a 6-digit PIN — with optional **Auto-publish** and selective sharing of **Mod Configs** (Script Extender JSONs, MCM settings, NativeMods configs).

![Modpack Sync & Share - Dark Mode](docs/screenshots/sync-dark.png)

### Multiplayer & Co-op Verification
Generate SHA-256 **Mods Folder** and **Active Load Order** fingerprints, export `.json` verification snapshots, compare side-by-side against a friend's snapshot, audit the whole `Game/Data` folder for `GustavX` mismatch culprits, and catch orphaned or mismatched `Data\Patch*.pak` files with one-click backup quarantine.

![Multiplayer & Game Verify - Dark Mode](docs/screenshots/verify-dark.png)

### BG3ModManager Load Order Review & Override Audit
Cross-check any BG3MM `.json` load order against your live `Mods` folder, Vault, and `modsettings.lsx`. Spot **Active Overrides**, **BG3MM Standalone Overrides**, **In Vault** mods, and **Unlisted Overrides** lurking in `Mods/`, restore Vault mods back into JSON order, or move unwanted overrides out in bulk.

![Load Order Review - Dark Mode](docs/screenshots/review-dark.png)

### Single-Copy Mod Library (Light Mode)
Every unique `.pak` version, loose `Data/` mod, and `Game/bin/` plugin is tracked by SHA-256 content hash — distinguishing variants that share the same filename and UUID (such as multiple versions of *Hemowalker* or *KAVT* vs original `unique_tav.pak`), with right-click **Open Mod Location in Explorer**.

![Mod Library - Light Mode](docs/screenshots/library-light.png)

### Responsive / Half-Screen Layout
Adapts cleanly down to compact half-screen Windows Snap (`800 × 880` / `760 × 540`), converting the left rail into a horizontal navigation bar, compact quick-action strip, and vertically stacked Profiles workspace.

<div align="center">
  <img src="docs/screenshots/narrow-responsive.png" width="700" alt="Compact Responsive Layout" />
</div>

---

## Key Features

- **Single-Copy Mod Library, Multi-Version Profiles & Vault (`Mods-off` Storage)**
  - Deduplicates mods by **SHA-256 content hash** so mods shared across multiple profiles stay on disk only once and remain untouched in place when switching profiles.
  - Supports **multiple versions of the same mod** across different profiles with automatic profile upgrade adoption when a newer `.pak` version replaces an older one locally, plus an **inline Version dropdown** inside Profiles to switch versions per profile.
  - Parks inactive `.pak`, loose `Data/`, and `Game/bin/` files inside a portable `Vault/` directory (instant atomic rename on the same drive, or verified copy + delete across drives).

- **Modpack Sync & Share (Cloud Folders, Google Drive API & Direct LAN)**
  - Syncs only new/changed files (SHA-256 delta) across **Local Synced Folders** (Google Drive Desktop, OneDrive, SMB), **Direct Google Drive REST API** (OAuth2 PKCE), and **Direct Local Network (LAN P2P)** with UDP beacon discovery + 6-digit PIN authentication.
  - Supports **Host / Client** roles, optional **Auto-upload changes (3s debounce)** on Hosts, full preview before transferring, and optional inclusion of `Data\Generated/`, `bin\NativeMods`, and **Mod Configs** (with a client-side choice on whether to overwrite local config files).

- **Multiplayer & Co-op Verification + `Data\Patch*.pak` Audit**
  - Computes SHA-256 hashes for every `.pak` in `Mods/`, builds **Mods** and **Active Load Order** fingerprints, exports shareable verification snapshots (`.json`), and compares two PCs side-by-side (`MATCH`, `HASH DIFF`, `ORDER DIFF`, `LOCAL ONLY`, `REMOTE ONLY`).
  - Performs a **Whole Game Folder (`GustavX`) Audit** and flags **orphaned or mismatched `Data\Patch*.pak` files** as `#1 Priority` with one-click quarantine to a backup folder.

- **BG3MM Load Order Editor, "Send to Position" & One-Click Export to Game**
  - Single/multi-row drag-and-drop load order editing (`Ctrl+Up`/`Ctrl+Down`, buttons, or right-click **Send to position: [  ]** to jump directly to any 1-based slot) while keeping linked loose `Data/` and `Game/bin/` mods attached.
  - Keeps linked BG3ModManager `.json` files, `modsettings.lsx` (with `.bak` backups), BG3MM `Orders\LastExported.json`, and `Data\settings.json` (`LastOrder`) synchronized, plus a dedicated **Export Order to Game** button.
  - Safeguards inactive profile edits from overwriting the active `modsettings.lsx`, includes right-click **Open Mod Location in Explorer**, and uses single-click checkboxes across selection dialogs.

- **Pure C# LSPK (`.pak`) v15 / v16 / v18 Inspector & Override Detector**
  - Parses `.pak` headers, LZ4/Zlib file tables, and embedded `meta.lsx` directly with zero native DLL dependencies.
  - Automatically distinguishes **Standard** mods, **Merged Overrides**, and **Standalone BG3MM Overrides**, while ignoring harmless custom icon packs under `Public/Game/GUI/Assets/...`.

- **Drag & Drop Mod Installer & Full `.7z` Modpack Archive Export / Import**
  - Drop `.zip`, `.7z`, `.rar`, `.pak`, or folders onto the window to auto-route `.pak`s to `Mods/`, `Generated`/`Public`/`Localization`/`Video` to `Data/`, and `bin`/`NativeMods` to `Game/`, with Hybrid packaging support and repair on re-import.
  - Export/import complete self-contained `.7z` modpack archives (including `.pak`s, loose mods, `Data/Generated/`, `Game/bin/`, optional **Mod Configs**, BG3MM `.json`, and `profile_manifest.json`).

- **Built-in Script Extender Installer, Game Launcher & Self-Updater**
  - Install/verify BG3 Script Extender (`DWrite.dll`), launch Baldur's Gate 3 in **DirectX 11 (`bg3_dx11.exe`)** or **Vulkan (`bg3.exe`)**, and check for or apply app updates directly from GitHub Releases.

- **Non-Destructive Backups (`.bg3mpm_orig`), Game Process Guard & Custom Themes/Languages**
  - Original vanilla/game files replaced by mods are renamed in place to `*.bg3mpm_orig` and restored byte-for-byte when moved to the Vault or uninstalled.
  - Real-time **BG3 Running Guard** monitors `bg3.exe` and `bg3_dx11.exe` before mutating active files or load orders.
  - Live switchable **Dark** & **Light** themes (including custom themed scrollbars, context menus, and dialogs) and **English (`en`)** + **Hungarian (`hu`)** UI with JSON language template export.

---

## Download & Quick Start

### Option 1 — Download Pre-Built Portable Release (Recommended)
1. Download the latest **`BG3ModpackTools.exe`** (or `BG3ModpackTools.zip`) from [**GitHub Releases**](https://github.com/kobalint/BG3ModpackTools/releases/latest).
2. Place `BG3ModpackTools.exe` in its own portable folder (ideally on the **same drive** as Baldur's Gate 3 so Vault moves are instant atomic renames) and launch it.
3. On first launch it auto-detects your BG3 `Mods`, `Game`, `Data`, `modsettings.lsx`, and BG3ModManager `Orders` directories.

### Requirements
- **OS:** Windows 10 or Windows 11 (x64)
- **Runtime:** [.NET 8.0 Windows Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)
- **7-Zip (Recommended):** [7-Zip](https://www.7-zip.org/) (`C:\Program Files\7-Zip\7z.exe`) for `.7z` / `.rar` archive extraction and `.7z` modpack profile exports.

### Option 2 — Build & Publish From Source

```powershell
# 1. Clone the repository
git clone https://github.com/kobalint/BG3ModpackTools.git
cd BG3ModpackTools

# 2. Build the solution
dotnet build BG3ModpackTools.sln -c Release

# 3. Run the automated 11-suite sandbox test harness
dotnet run --project tests\BG3ModpackTools.Tests\BG3ModpackTools.Tests.csproj -c Release

# 4. Publish the portable single-file executable to .\dist\BG3ModpackTools.exe (and .\dist\BG3ModpackTools.zip)
.\publish.ps1
```

---

## Portable Folder Structure

All application state is stored locally next to `BG3ModpackTools.exe`:

| Path | Description |
| :--- | :--- |
| `BG3ModpackTools.exe` | Portable single-file WPF executable |
| `data\settings.json` | Configured BG3 & BG3MM paths, switch mode, theme, renderer, sync ports, and language (`en` default) |
| `data\library.json` | Single-copy mod database, tracked loose file manifests, `.bg3mpm_orig` backup records, sync config, and profiles |
| `data\pak-cache.json` | Cached LSPK metadata and SHA-256 hashes for fast startup scans |
| `data\languages\*.json` | Optional drop-in custom/community translation files |
| `Vault\` | Default single-copy `mods-off` storage (`Vault\paks\`, `Vault\data\`, `Vault\game\`, `Vault\_backups\`) |

---

## Adding a New Language

1. Open **Settings** in the app and click **Export Template** (next to the language selector).
2. This creates `data\languages\template_en.json` with all UI keys.
3. Copy and rename it to a language code (for example `data\languages\de.json` or `data\languages\fr.json`), update `"code"`, `"nativeName"`, and `"englishName"` at the top, and translate the string values (keeping `{0}`, `{1}` placeholders intact).
4. Click **Reload** in Settings — your language appears immediately in the dropdown.

---

## Automated Test Suites

The `tests\BG3ModpackTools.Tests` runner executes **11 isolated sandbox test suites** (never modifying real BG3 installations):
- `LspkReaderTests` — LSPK v16/v18 parsing, `meta.lsx` extraction, LZ4/Zlib decompression, and override classification
- `ArchiveImportTests` — `.zip` & `.7z` import routing, Hybrid mod packaging, zip-slip protection, load order reorder/move-to-position, and `.bg3mpm_orig` backup & uninstall restoration
- `ProfileSwitchTests` — Zero-copy shared mod retention, multi-version mod upgrades/switching, loose `Data/` pruning, and `modsettings.lsx` sync with `.bak` backup
- `LoadOrderReviewTests` — BG3MM JSON vs live `Mods/` vs `modsettings.lsx` auditing, `LastExported.json` / `LastOrder` parity, and Export Order to Game
- `MultiplayerVerifyTests` — Cross-PC SHA-256 snapshot comparison, Whole Game Folder `GustavX` audit, and orphaned `Data\Patch*.pak` detection & backup quarantine
- `ModpackSyncTests` — Delta publish/pull over local folders, LAN P2P transport + PIN auth, mod config selection/application, and auto-sync manifest hashing
- `GameProcessGuardTests` — `bg3.exe` (Vulkan) & `bg3_dx11.exe` (DX11) detection and guard blocking
- `ProfileExportTests` — `.7z` modpack export & import including `Data\Generated\`, `Game\bin\`, and mod configs with non-destructive original file replacement
- `ScriptExtenderTests` — Script Extender (`DWrite.dll`) detection and installation verification
- `AppUpdateTests` — GitHub Releases API parsing, version comparison, and startup check caching
- `LocalizationTests` — Embedded `en.json` / `hu.json` key & placeholder parity, custom language pack fallback, and settings persistence

---

## License

Released under the [MIT License](LICENSE).

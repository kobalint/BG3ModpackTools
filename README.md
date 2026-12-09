<div align="center">
  <img src="src/BG3ModpackTools.App/Assets/app_icon.png" width="110" alt="BG3 Modpack Tools Icon" />

  # BG3 Modpack Tools

  **A single-copy modpack, loose-file, and multiplayer mod sync manager for Baldur's Gate 3**

  [![Release](https://img.shields.io/github/v/release/kobalint/BG3ModpackTools?color=C8433B&label=Release)](https://github.com/kobalint/BG3ModpackTools/releases/latest)
  [![NexusMods](https://img.shields.io/badge/NexusMods-Mod%20%2327334-DA8E35)](https://www.nexusmods.com/baldursgate3/mods/27334)
  ![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11-0078D4?logo=windows)
  ![.NET](https://img.shields.io/badge/.NET-8.0%20WPF-512BD4?logo=dotnet)
  ![Tests](https://img.shields.io/badge/Tests-11%20Suites%20Passing-22C55E)
  ![License](https://img.shields.io/badge/License-MIT-22C55E)
</div>

---

> *I really miss the profile switcher that we had in Divinity: Original Sin 2 and Baldur's Gate 3 Early Access, so I made this application.*

I used **Antigravity** to make this application. I tested almost every part of it because I actually created it to solve real situations in my own campaigns, and it works great for me.

---

## Description

If you play multiple Baldur's Gate 3 campaigns — solo runs, co-op with friends, or testing different load orders — switching modpacks quickly becomes a headache.

In Baldur's Gate 3, simply unchecking or removing a `.pak` in a load order isn't enough when you also use:
- **Override `.pak` mods** (mods that override `Public/Shared/`, `Mods/GustavDev/`, `Video/`, or ship without `meta.lsx`, such as *HighlightEverything*, *NoIntro*, *Mod Configuration Menu*, *ASTRL Lifelike*, or *Unique Tav / KAVT*) — the game loads them automatically as long as they sit in `Mods/`.
- **Loose `Data/` and `bin/` mods** (such as tattoo replacers, *Mari's Makeup*, *Unique Tav* loose assets, *Native Mod Loader*, *Native Camera Tweaks*, *WASD Character Movement*, and *BG3 Script Extender*) — they live directly inside the game directory and conflict with vanilla or different co-op modpacks.

I originally swapped mods manually, then wrote custom scripts to handle loose file mods. Once I had three different modpacks, maintaining those scripts became a chore, and I was wasting drive space keeping duplicate copies of the same mods across different folders.

**BG3 Modpack Tools** solves all of that. It installs and manages both standard `.pak` mods and loose file mods from one place — keeping your game directory clean, backed up, and easy to sync with your co-op group.

---

## Screenshots

### Modpack Profiles & Load Order Editor (Dark Mode)
Manage multiple modpack loadouts and mod versions across profiles, switch mod versions inline with a per-mod dropdown, reorder mods via drag-and-drop or right-click **Send to position**, export directly to the game with **Export Order to Game**, launch DX11/Vulkan, or install Script Extender from the sidebar.

![Modpack Profiles - Dark Mode](docs/screenshots/profiles-dark.png)

### Modpack Sync & Share — Cloud, Google Drive & Direct LAN
Share and sync modpacks over your local network (LAN P2P with a 6-digit PIN), synced cloud folders, or Google Drive API — transferring only changed files, with optional **Auto-publish** and selective **Mod Configs** sharing (Script Extender JSONs, MCM settings, NativeMods configs).

![Modpack Sync & Share - Dark Mode](docs/screenshots/sync-dark.png)

### Multiplayer & Co-op Verification
Compare verification snapshots against friends to catch version/hash mismatches before launching co-op, and inspect your game directory for leftover or conflicting files — like an official BG3 update leaving behind an orphaned `Data\Patch*.pak` that causes `GustavX` errors when joining multiplayer lobbies.

![Multiplayer & Game Verify - Dark Mode](docs/screenshots/verify-dark.png)

### BG3ModManager Load Order Review & Override Audit
Cross-check any BG3MM `.json` load order against your live `Mods` folder, Vault, and `modsettings.lsx`. Spot active overrides, standalone BG3MM overrides, Vault mods, and unlisted overrides lurking in `Mods/`, and move them to the Vault one-by-one or in bulk.

![Load Order Review - Dark Mode](docs/screenshots/review-dark.png)

### Single-Copy Mod Library (Light Mode)
Every `.pak` version, loose `Data/` mod, and `Game/bin/` plugin is tracked once in a central library — even distinguishing multiple versions or variants that share the exact same filename and UUID.

![Mod Library - Light Mode](docs/screenshots/library-light.png)

### Responsive / Half-Screen Layout
Adapts cleanly to compact half-screen Windows Snap (`800 × 880` / `760 × 540`), converting the left rail into a horizontal navigation bar, compact quick-action strip, and stacked Profiles workspace.

<div align="center">
  <img src="docs/screenshots/narrow-responsive.png" width="700" alt="Compact Responsive Layout" />
</div>

---

## Main Features

- **Full `.pak` & Loose File Management:** Install and track both standard `.pak` mods and loose file mods (WASD, Native Camera Tweaks, tattoo replacers, etc.) simply by dragging and dropping downloaded `.pak`, `.zip`, `.7z`, `.rar`, or folder archives into the app window.
- **Automatic Original File Backups (`.bg3mpm_orig`):** Safely backs up original game files before loose file mods overwrite them, and restores them byte-for-byte when you deactivate or uninstall the mod.
- **Single-Copy Mod Vault:** Stores inactive mods in a central Vault and manages everything from a single copy — no more duplicating the same mod across multiple load orders. Shared mods stay untouched when switching profiles.
- **Multi-Version Support:** Keep and manage multiple versions of the same mod side by side for different campaigns, with an inline version dropdown inside Profiles and automatic upgrade detection when a newer version replaces an older active mod.
- **BG3MM Compatible:** Works seamlessly alongside BG3 Mod Manager — link your BG3MM load order, reorder mods with drag-and-drop or right-click **Send to position**, click **Export Order to Game** for one-click `modsettings.lsx` & `LastExported.json` sync, or press `F5` in BG3MM to refresh.
- **Multiplayer Sync (LAN & Google Drive):** Share and sync modpacks over your local network (LAN P2P) or via Google Drive / synced cloud folders so you don't have to manually copy files to your friends' PCs after every load order tweak. Optionally include mod config files too.
- **Game File Inspector (`GustavX` Error Troubleshooting):** Inspect your game directory and compare snapshots with co-op partners to spot leftover or conflicting files — like a stray `hotfix.pak` / `Patch*.pak` blocking you from joining multiplayer lobbies — with one-click backup quarantine.
- **Full `.7z` Modpack Export & Import:** Bundle any profile (including `.pak`s, loose `Data/Generated` assets, `Game/bin` mods, optional mod configs, and load order JSON) into a single `.7z` archive for easy sharing.
- **Built-in Script Extender Installer & Quick Launcher:** Quickly download and install Norbyte's BG3 Script Extender directly from the app, launch Baldur's Gate 3 (DX11 or Vulkan), and check for app updates from GitHub Releases.
- **Dark & Light Themes + English / Hungarian UI:** Live switchable Dark and Light themes, plus built-in English (`en`) and Hungarian (`hu`) localizations with JSON language pack export.
- **Running-Game Safety Guard:** Detects `bg3.exe` and `bg3_dx11.exe` in real time to prevent load order or file mutations while Baldur's Gate 3 is running.

---

## Installation & Quick Start

1. Download the latest **`BG3ModpackTools.exe`** (or `BG3ModpackTools.zip`) from [**GitHub Releases**](https://github.com/kobalint/BG3ModpackTools/releases/latest) or [**NexusMods**](https://www.nexusmods.com/baldursgate3/mods/27334) and extract it to a folder of your choice (outside your BG3 game directory, ideally on the same drive so Vault moves are instant).
2. Run `BG3ModpackTools.exe` — it auto-detects your Baldur's Gate 3 paths and load order files (optional: point to your existing BG3MM load orders folder in Settings).
3. **Installing Mods:** Drag and drop your downloaded `.pak`, `.zip`, `.7z`, or `.rar` files directly onto the application window so the tool can record and track all installed files cleanly.

> **Tip:** For loose file tracking and clean profile switching to work properly, make sure to install your mods through BG3 Modpack Tools so it can record their files.

### Requirements
- **OS:** Windows 10 or Windows 11 (x64)
- **Runtime:** [.NET 8.0 Windows Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)
- **7-Zip (Optional / Recommended):** [7-Zip](https://www.7-zip.org/) (`C:\Program Files\7-Zip\7z.exe`) for `.7z` / `.rar` archive extraction and `.7z` modpack profile exports.

### Building From Source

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
| `data\pak-cache.json` | Cached LSPK metadata and file hashes for fast startup scans |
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
- `MultiplayerVerifyTests` — Cross-PC snapshot comparison, Whole Game Folder `GustavX` audit, and orphaned `Data\Patch*.pak` detection & backup quarantine
- `ModpackSyncTests` — Delta publish/pull over local folders, LAN P2P transport + PIN auth, mod config selection/application, and auto-sync manifests
- `GameProcessGuardTests` — `bg3.exe` (Vulkan) & `bg3_dx11.exe` (DX11) detection and guard blocking
- `ProfileExportTests` — `.7z` modpack export & import including `Data\Generated\`, `Game\bin\`, and mod configs with non-destructive original file replacement
- `ScriptExtenderTests` — Script Extender (`DWrite.dll`) detection and installation verification
- `AppUpdateTests` — GitHub Releases API parsing, version comparison, and startup check caching
- `LocalizationTests` — Embedded `en.json` / `hu.json` key & placeholder parity, custom language pack fallback, and settings persistence

---

## Shout Outs

- **LaughingLeader** for creating [BG3 Mod Manager](https://github.com/LaughingLeader/BG3ModManager).
- **Norbyte** for the [BG3 Script Extender](https://github.com/Norbyte/bg3se).

---

## License

Released under the [MIT License](LICENSE).

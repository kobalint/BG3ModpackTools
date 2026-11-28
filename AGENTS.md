# BG3 Modpack Tools — Project Rules

## Versioning (Semantic Versioning — Baseline: `1.0.0`)

`1.0.0` is the baseline release of BG3 Modpack Tools. From this point onward, whenever code changes add features or fix bugs, bump the version number appropriately following Semantic Versioning (`MAJOR.MINOR.PATCH`):

- **PATCH (`x.y.Z`, e.g. `1.0.0` → `1.0.1`):** Bug fixes, safety/guard fixes, localization fixes, UI tweaks, and small non-breaking refinements.
- **MINOR (`x.Y.0`, e.g. `1.0.x` → `1.1.0`):** New user-facing features or backward-compatible functionality additions (reset `PATCH` to `0`).
- **MAJOR (`X.0.0`, e.g. `1.x.y` → `2.0.0`):** Breaking changes or major architectural/data-format overhauls (only when explicitly agreed; reset `MINOR` and `PATCH` to `0`).

### Version Sync Checklist
1. Update `<Version>` (`X.Y.Z`), `<AssemblyVersion>` (`X.Y.Z.0`), and `<FileVersion>` (`X.Y.Z.0`) identically in **both**:
   - `src/BG3ModpackTools.App/BG3ModpackTools.App.csproj`
   - `src/BG3ModpackTools.Core/BG3ModpackTools.Core.csproj`
2. Bump once per delivered feature/fix change set (do not bump for push-only, docs-only, or rule-only turns).
3. Run `.\publish.ps1` after bumping so `dist\BG3ModpackTools.exe` and `dist\BG3ModpackTools.zip` carry the new version (and match future GitHub Release tags `vX.Y.Z` used by `AppUpdateService`).

## Git & GitHub Workflow

- **Never push to GitHub automatically.** Do not run `git push` until the user explicitly asks to push changes.

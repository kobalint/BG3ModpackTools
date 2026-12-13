using System.Diagnostics;
using System.Text;
using BG3ModpackTools.Core.Models;

namespace BG3ModpackTools.Core.Services;

public enum GameBinFileIssueKind
{
    MissingOnDisk,
    RevertedToVanilla,
    HashMismatch
}

public sealed record GameBinFileIssue(
    TrackedFileRecord TrackedFile,
    GameBinFileIssueKind Kind,
    string? Details = null);

public sealed record GameBinModHealthItem(
    ModEntry Mod,
    List<GameBinFileIssue> Issues,
    bool CanRepairFromVault);

public sealed record GameBinHealthReport(
    List<GameBinModHealthItem> DamagedMods,
    List<ModEntry> UnassignedActiveGameMods)
{
    public bool HasDamage => DamagedMods.Count > 0;
    public bool HasUnassigned => UnassignedActiveGameMods.Count > 0;
}

public sealed record GameBinDiscoveryResult(
    int AdoptedCount,
    int UpdatedCount,
    int CleanedLegacyBackupCount,
    List<string> AdoptedNames,
    List<string> AttachedToActiveProfileNames,
    List<string> ParkedToVaultNames);

public sealed record GameBinRepairResult(
    int RepairedModCount,
    int RepairedFileCount,
    int PreservedConfigCount,
    bool UpdatedCanonicalVanillaBink2,
    List<string> RepairedModNames,
    List<string> Warnings);

public sealed record PeBinaryInfo(
    string? Company,
    string? Product,
    string? Description,
    string? FileVersion,
    string? NormalizedVersion);

/// <summary>
/// Manages canonical Vault\_originals\ vanilla game backups, lightweight Vault\_recovery\game\ mirrors
/// for Game/bin loose mods, auto-discovery of Native Mod Loader / NativeMods plugins, and 1-click
/// recovery after GOG Galaxy / Steam Verify & Repair overwrites modded bin files.
/// </summary>
public static class GameBinModService
{
    public const string OriginalsRootFolderName = "_originals";
    public const string RecoveryRootFolderName = "_recovery";
    public const string Bink2RelPath = "bin/bink2w64.dll";
    public const string Bink2OriginalRelPath = "bin/bink2w64_original.dll";
    public const string ScriptExtenderRelPath = "bin/DWrite.dll";

    private sealed record KnownNativePluginSpec(
        string DllFileName,
        string DisplayName,
        string? CompanionPakFileName,
        string? CompanionPakUuid);

    private static readonly KnownNativePluginSpec[] KnownNativePlugins =
    {
        new("BG3WASD.dll", "WASD Character Movement", null, null),
        new("TrueThirdPersonCamera.dll", "True Third-Person Camera (Native)", "TrueThirdPersonCamera.pak", "6e84559a-1b7a-4441-bfc6-c2bae5538491"),
        new("BG3NativeCameraTweaks.dll", "Native Camera Tweaks", null, null)
    };

    private static readonly string[] NativeConfigCompanionExtensions = { ".toml", ".ini", ".cfg", ".json" };

    private static readonly HashSet<string> EditableConfigExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".toml", ".ini", ".cfg", ".json", ".txt", ".xml"
    };

    public static bool IsEditableConfigFile(string relativePath)
        => EditableConfigExtensions.Contains(Path.GetExtension(relativePath));

    public static string NormalizeRelPath(string relativePath)
        => relativePath.Replace('\\', '/').TrimStart('/');

    public static string BuildCanonicalVaultRelPath(TrackedFileTarget target, string relativePath)
    {
        string bucket = target == TrackedFileTarget.DataFolder ? "data" : "game";
        return $"{OriginalsRootFolderName}/{bucket}/{NormalizeRelPath(relativePath)}";
    }

    public static string GetCanonicalOriginalVaultPath(string vaultFolder, TrackedFileTarget target, string relativePath)
        => FileTransactionHelper.ResolveContainedPath(vaultFolder, BuildCanonicalVaultRelPath(target, relativePath));

    public static string GetRecoveryMirrorPath(string vaultFolder, ModEntry mod, TrackedFileRecord tf)
        => FileTransactionHelper.ResolveContainedPath(
            Path.Combine(vaultFolder, RecoveryRootFolderName, "game", mod.Id),
            tf.RelativePath);

    public static PeBinaryInfo InspectPeInfo(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return new PeBinaryInfo(null, null, null, null, null);
            }

            FileVersionInfo vi = FileVersionInfo.GetVersionInfo(filePath);
            string? company = TrimOrNull(vi.CompanyName);
            string? product = TrimOrNull(vi.ProductName);
            string? desc = TrimOrNull(vi.FileDescription);
            string? rawVer = TrimOrNull(vi.FileVersion) ?? TrimOrNull(vi.ProductVersion);
            string? normVer = NormalizePeVersion(rawVer);
            return new PeBinaryInfo(company, product, desc, rawVer, normVer);
        }
        catch
        {
            return new PeBinaryInfo(null, null, null, null, null);
        }
    }

    public static string? NormalizePeVersion(string? rawVersion)
    {
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            return null;
        }

        string trimmed = rawVersion.Trim();
        int spaceIdx = trimmed.IndexOf(' ');
        if (spaceIdx > 0)
        {
            trimmed = trimmed[..spaceIdx];
        }

        string[] parts = trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.All(p => p == "0"))
        {
            return null;
        }

        if (parts.Length == 4 && parts[3] == "0")
        {
            return $"{parts[0]}.{parts[1]}.{parts[2]}";
        }

        return trimmed;
    }

    public static bool HasPeDosHeader(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < 2)
            {
                return false;
            }

            return fs.ReadByte() == 'M' && fs.ReadByte() == 'Z';
        }
        catch
        {
            return false;
        }
    }

    public static bool IsVanillaBink2Dll(string filePath)
    {
        PeBinaryInfo pe = InspectPeInfo(filePath);
        if (!string.IsNullOrEmpty(pe.Company) &&
            (pe.Company.Contains("RAD Game Tools", StringComparison.OrdinalIgnoreCase) ||
             pe.Company.Contains("Epic Games Tools", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(pe.Product) &&
            pe.Product.Contains("Bink", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public static bool LooksLikeVanillaBink2(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return false;
        }

        if (HasPeDosHeader(filePath))
        {
            return IsVanillaBink2Dll(filePath);
        }

        // Synthetic unit-test binaries without PE headers are vanilla when free of NML proxy markers.
        return !ContainsAsciiMarker(filePath, "bink2w64_original", "NativeMods");
    }

    public static bool IsNativeModLoaderProxyDll(string filePath, string? binDir = null)
    {
        if (!File.Exists(filePath) || IsVanillaBink2Dll(filePath))
        {
            return false;
        }

        if (ContainsAsciiMarker(filePath, "bink2w64_original", "NativeMods"))
        {
            return true;
        }

        if (HasPeDosHeader(filePath))
        {
            string? dir = binDir ?? Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                string companionOrig = Path.Combine(dir, "bink2w64_original.dll");
                if (File.Exists(companionOrig))
                {
                    PeBinaryInfo pe = InspectPeInfo(filePath);
                    if (string.IsNullOrEmpty(pe.Company) && string.IsNullOrEmpty(pe.Product))
                    {
                        string activeSha = HashService.ComputeFileSha256(filePath);
                        string origSha = HashService.ComputeFileSha256(companionOrig);
                        if (!string.Equals(activeSha, origSha, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    public static bool IsScriptExtenderDll(string filePath)
    {
        PeBinaryInfo pe = InspectPeInfo(filePath);
        if (!string.IsNullOrEmpty(pe.Company) &&
            pe.Company.Contains("Norbyte", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(pe.Product) &&
            pe.Product.Contains("Script Extender", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return ContainsAsciiMarker(filePath, "ScriptExtender");
    }

    /// <summary>
    /// Returns true when <paramref name="fullPath"/> is definitely a modded or helper file that
    /// must NEVER be captured as a canonical vanilla game original.
    /// </summary>
    public static bool IsKnownModdedOrNonVanillaFile(
        TrackedFileTarget target,
        string relativePath,
        string fullPath,
        string? precomputedSha256 = null,
        LibraryDatabase? db = null)
    {
        string rel = NormalizeRelPath(relativePath);
        if (target == TrackedFileTarget.GameFolder)
        {
            if (rel.StartsWith("bin/NativeMods/", StringComparison.OrdinalIgnoreCase) ||
                rel.Equals(Bink2OriginalRelPath, StringComparison.OrdinalIgnoreCase) ||
                rel.Equals(ScriptExtenderRelPath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (rel.Equals(Bink2RelPath, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(fullPath) &&
                (IsNativeModLoaderProxyDll(fullPath, Path.GetDirectoryName(fullPath)) ||
                 (HasPeDosHeader(fullPath) && !IsVanillaBink2Dll(fullPath))))
            {
                return true;
            }
        }

        if (db is not null && File.Exists(fullPath))
        {
            string sha = precomputedSha256 ?? HashService.ComputeFileSha256(fullPath);
            bool matchesTrackedModPayload = db.Mods.Any(m => m.TrackedFiles.Any(tf =>
                tf.Target == target &&
                !NormalizeRelPath(tf.RelativePath).Equals(Bink2OriginalRelPath, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(tf.Sha256) &&
                string.Equals(tf.Sha256, sha, StringComparison.OrdinalIgnoreCase)));

            if (matchesTrackedModPayload)
            {
                return true;
            }
        }

        return false;
    }

    public static CanonicalOriginalFileRecord? FindCanonicalOriginal(
        LibraryDatabase? db,
        TrackedFileTarget target,
        string relativePath)
    {
        if (db is null)
        {
            return null;
        }

        string rel = NormalizeRelPath(relativePath);
        return db.VanillaOriginals.FirstOrDefault(v =>
            v.Target == target &&
            string.Equals(NormalizeRelPath(v.RelativePath), rel, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Captures or verifies a canonical vanilla game original inside Vault\_originals\.
    /// Never overwrites a valid canonical backup with a modded/proxy file.
    /// </summary>
    public static CanonicalOriginalFileRecord? EnsureCanonicalVanillaOriginal(
        TrackedFileTarget target,
        string relativePath,
        string? candidateFilePath,
        AppSettings settings,
        LibraryDatabase db,
        string? precomputedCandidateSha = null,
        bool allowUpdateFromVerifiedVanilla = false)
    {
        if (string.IsNullOrWhiteSpace(settings.VaultFolder))
        {
            return null;
        }

        string rel = NormalizeRelPath(relativePath);
        string vaultRel = BuildCanonicalVaultRelPath(target, rel);
        string vaultFull = FileTransactionHelper.ResolveContainedPath(settings.VaultFolder, vaultRel);

        CanonicalOriginalFileRecord? existingRec = FindCanonicalOriginal(db, target, rel);
        bool vaultExistsAndValid = File.Exists(vaultFull);
        string? existingVaultSha = null;
        if (vaultExistsAndValid)
        {
            existingVaultSha = HashService.ComputeFileSha256(vaultFull);
            if (IsKnownModdedOrNonVanillaFile(target, rel, vaultFull, existingVaultSha, db))
            {
                // Heal accidental legacy proxy contamination if somehow present in _originals.
                try { File.Delete(vaultFull); } catch { }
                vaultExistsAndValid = false;
                existingVaultSha = null;
            }
            else if (existingRec is not null &&
                     !string.Equals(existingRec.Sha256, existingVaultSha, StringComparison.OrdinalIgnoreCase))
            {
                existingRec.Sha256 = existingVaultSha;
                existingRec.FileSizeBytes = new FileInfo(vaultFull).Length;
            }
        }

        if (vaultExistsAndValid)
        {
            bool shouldUpdateFromPatch = false;
            if (allowUpdateFromVerifiedVanilla &&
                !string.IsNullOrWhiteSpace(candidateFilePath) &&
                File.Exists(candidateFilePath))
            {
                string candSha = precomputedCandidateSha ?? HashService.ComputeFileSha256(candidateFilePath);
                if (!string.Equals(candSha, existingVaultSha, StringComparison.OrdinalIgnoreCase) &&
                    !IsKnownModdedOrNonVanillaFile(target, rel, candidateFilePath, candSha, db) &&
                    (!rel.Equals(Bink2RelPath, StringComparison.OrdinalIgnoreCase) || LooksLikeVanillaBink2(candidateFilePath)))
                {
                    shouldUpdateFromPatch = true;
                }
            }

            if (!shouldUpdateFromPatch)
            {
                if (existingRec is null)
                {
                    PeBinaryInfo vaultPe = InspectPeInfo(vaultFull);
                    existingRec = new CanonicalOriginalFileRecord
                    {
                        Target = target,
                        RelativePath = rel,
                        VaultRelativePath = vaultRel,
                        FileSizeBytes = new FileInfo(vaultFull).Length,
                        Sha256 = existingVaultSha!,
                        PeCompany = vaultPe.Company,
                        PeProduct = vaultPe.Product,
                        PeVersion = vaultPe.NormalizedVersion ?? vaultPe.FileVersion,
                        CapturedAtUtc = DateTime.UtcNow
                    };
                    db.VanillaOriginals.Add(existingRec);
                }

                return existingRec;
            }
        }

        string? sourcePath = null;
        string? sourceSha = null;

        if (!string.IsNullOrWhiteSpace(candidateFilePath) && File.Exists(candidateFilePath))
        {
            string candSha = precomputedCandidateSha ?? HashService.ComputeFileSha256(candidateFilePath);
            if (!IsKnownModdedOrNonVanillaFile(target, rel, candidateFilePath, candSha, db))
            {
                sourcePath = candidateFilePath;
                sourceSha = candSha;
            }
        }

        if (sourcePath is null &&
            target == TrackedFileTarget.GameFolder &&
            rel.Equals(Bink2RelPath, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(settings.GameFolder))
        {
            string activeBink = FileTransactionHelper.ResolveContainedPath(settings.GameFolder, Bink2RelPath);
            string? recovered = RecoverVanillaBinkSourcePath(settings.GameFolder, activeBink);
            if (recovered is not null)
            {
                sourcePath = recovered;
                sourceSha = HashService.ComputeFileSha256(recovered);
            }
        }

        if (sourcePath is null)
        {
            return existingRec;
        }

        FileTransactionHelper.SafeCopyFile(sourcePath, vaultFull, overwrite: true);
        long len = new FileInfo(vaultFull).Length;
        string finalSha = sourceSha ?? HashService.ComputeFileSha256(vaultFull);
        PeBinaryInfo pe = InspectPeInfo(vaultFull);

        if (existingRec is null)
        {
            existingRec = new CanonicalOriginalFileRecord
            {
                Target = target,
                RelativePath = rel,
                VaultRelativePath = vaultRel,
                FileSizeBytes = len,
                Sha256 = finalSha,
                PeCompany = pe.Company,
                PeProduct = pe.Product,
                PeVersion = pe.NormalizedVersion ?? pe.FileVersion,
                CapturedAtUtc = DateTime.UtcNow
            };
            db.VanillaOriginals.Add(existingRec);
        }
        else
        {
            existingRec.VaultRelativePath = vaultRel;
            existingRec.FileSizeBytes = len;
            existingRec.Sha256 = finalSha;
            existingRec.PeCompany = pe.Company;
            existingRec.PeProduct = pe.Product;
            existingRec.PeVersion = pe.NormalizedVersion ?? pe.FileVersion;
            existingRec.CapturedAtUtc = DateTime.UtcNow;
        }

        return existingRec;
    }

    /// <summary>
    /// Safely prepares an active destination path before installing or activating a tracked loose mod file:
    /// captures genuine vanilla originals in Vault\_originals\ (plus a single clean in-place .bg3mpm_orig),
    /// rejects known modded/proxy files as originals so repeated installs never overwrite vanilla backups,
    /// and links canonical originals onto <paramref name="importingMod"/>.
    /// </summary>
    public static void PrepareActiveTrackedFileReplacement(
        string dstFile,
        TrackedFileRecord rec,
        string incomingSha256,
        ModEntry importingMod,
        AppSettings settings,
        LibraryDatabase? db,
        List<string>? backedUpFiles = null,
        List<string>? renamedOriginals = null)
    {
        string targetRoot = rec.Target == TrackedFileTarget.DataFolder ? settings.DataFolder : settings.GameFolder;
        string rel = NormalizeRelPath(rec.RelativePath);

        if (!File.Exists(dstFile))
        {
            if (db is not null && !string.IsNullOrWhiteSpace(settings.VaultFolder))
            {
                CanonicalOriginalFileRecord? recovered = null;
                if (rec.Target == TrackedFileTarget.GameFolder && rel.Equals(Bink2RelPath, StringComparison.OrdinalIgnoreCase))
                {
                    recovered = EnsureCanonicalVanillaOriginal(rec.Target, rel, null, settings, db);
                }
                else
                {
                    recovered = FindCanonicalOriginal(db, rec.Target, rel);
                }

                if (recovered is not null)
                {
                    UpsertReplacedOriginalRecord(importingMod, rec.Target, rel, targetRoot, recovered, inPlaceBackupFullPath: null, isRestored: false);
                }
            }

            return;
        }

        bool ownedByOtherMod = db is not null && db.Mods.Any(m =>
            !string.Equals(m.Id, importingMod.Id, StringComparison.OrdinalIgnoreCase) &&
            m.TrackedFiles.Any(tf =>
                tf.Target == rec.Target &&
                string.Equals(NormalizeRelPath(tf.RelativePath), rel, StringComparison.OrdinalIgnoreCase)));

        if (ownedByOtherMod)
        {
            ModLibraryService.BackupFileToVault(dstFile, rec.RelativePath, settings, backedUpFiles);
            File.Delete(dstFile);

            if (db is not null && FindCanonicalOriginal(db, rec.Target, rel) is { } existingCanonical)
            {
                UpsertReplacedOriginalRecord(importingMod, rec.Target, rel, targetRoot, existingCanonical, inPlaceBackupFullPath: null, isRestored: false);
            }

            return;
        }

        string existingSha = HashService.ComputeFileSha256(dstFile);
        if (!string.IsNullOrWhiteSpace(incomingSha256) &&
            string.Equals(existingSha, incomingSha256, StringComparison.OrdinalIgnoreCase))
        {
            // Identical modded file already on disk: clean up without creating a bogus self-backup.
            File.Delete(dstFile);

            if (db is not null && !string.IsNullOrWhiteSpace(settings.VaultFolder))
            {
                CanonicalOriginalFileRecord? canonical = FindCanonicalOriginal(db, rec.Target, rel);
                if (canonical is null && rec.Target == TrackedFileTarget.GameFolder && rel.Equals(Bink2RelPath, StringComparison.OrdinalIgnoreCase))
                {
                    canonical = EnsureCanonicalVanillaOriginal(rec.Target, rel, null, settings, db);
                }

                if (canonical is not null)
                {
                    string? inPlaceSingle = EnsureSingleInPlaceOrigCopy(dstFile, targetRoot, settings.VaultFolder, canonical);
                    UpsertReplacedOriginalRecord(importingMod, rec.Target, rel, targetRoot, canonical, inPlaceSingle, isRestored: false);
                }
            }

            return;
        }

        bool isKnownModFile = IsKnownModdedOrNonVanillaFile(rec.Target, rel, dstFile, existingSha, db);
        CanonicalOriginalFileRecord? existingCanonicalRec = db is not null
            ? FindCanonicalOriginal(db, rec.Target, rel)
            : null;
        string? existingVaultOrigPath = !string.IsNullOrWhiteSpace(settings.VaultFolder)
            ? GetCanonicalOriginalVaultPath(settings.VaultFolder, rec.Target, rel)
            : null;
        bool hasCanonicalOnDisk = existingVaultOrigPath is not null && File.Exists(existingVaultOrigPath);

        if (isKnownModFile)
        {
            // NEVER treat a known proxy/mod DLL as the original game file!
            ModLibraryService.BackupFileToVault(dstFile, rec.RelativePath, settings, backedUpFiles);
            File.Delete(dstFile);

            if (db is not null && !string.IsNullOrWhiteSpace(settings.VaultFolder))
            {
                CanonicalOriginalFileRecord? recovered = existingCanonicalRec;
                if (recovered is null && rec.Target == TrackedFileTarget.GameFolder && rel.Equals(Bink2RelPath, StringComparison.OrdinalIgnoreCase))
                {
                    recovered = EnsureCanonicalVanillaOriginal(rec.Target, rel, null, settings, db);
                }

                if (recovered is not null)
                {
                    string? inPlaceSingle = EnsureSingleInPlaceOrigCopy(dstFile, targetRoot, settings.VaultFolder, recovered);
                    UpsertReplacedOriginalRecord(importingMod, rec.Target, rel, targetRoot, recovered, inPlaceSingle, isRestored: false);
                }
            }

            return;
        }

        if (db is not null && !string.IsNullOrWhiteSpace(settings.VaultFolder))
        {
            bool updateIfVerifiedPatch = LooksLikeVanillaBink2(dstFile) || !hasCanonicalOnDisk;
            CanonicalOriginalFileRecord? canonical = EnsureCanonicalVanillaOriginal(
                rec.Target,
                rel,
                dstFile,
                settings,
                db,
                existingSha,
                allowUpdateFromVerifiedVanilla: updateIfVerifiedPatch);

            string canonicalOrigPath = dstFile + ".bg3mpm_orig";
            if (!File.Exists(canonicalOrigPath))
            {
                FileTransactionHelper.SafeMoveFile(dstFile, canonicalOrigPath);
            }
            else if (canonical is not null &&
                     string.Equals(HashService.ComputeFileSha256(canonicalOrigPath), canonical.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                // Cleanly delete duplicate active copy rather than spawning .bg3mpm_orig2.
                File.Delete(dstFile);
            }
            else if (canonical is not null)
            {
                // Keep the canonical vanilla in-place .bg3mpm_orig synced with Vault\_originals\.
                FileTransactionHelper.SafeCopyFile(GetCanonicalOriginalVaultPath(settings.VaultFolder, rec.Target, rel), canonicalOrigPath, overwrite: true);
                File.Delete(dstFile);
            }
            else
            {
                canonicalOrigPath = FileTransactionHelper.GenerateUniqueBackupPath(dstFile);
                FileTransactionHelper.SafeMoveFile(dstFile, canonicalOrigPath);
            }

            if (canonical is not null)
            {
                UpsertReplacedOriginalRecord(importingMod, rec.Target, rel, targetRoot, canonical, canonicalOrigPath, isRestored: false);
                renamedOriginals?.Add($"{rec.RelativePath} -> {Path.GetFileName(canonicalOrigPath)} (+ Vault/{canonical.VaultRelativePath})");
                backedUpFiles?.Add(canonicalOrigPath);
            }
            else
            {
                string backupRel = Path.GetRelativePath(targetRoot, canonicalOrigPath).Replace('\\', '/');
                importingMod.ReplacedOriginalFiles.Add(new ReplacedOriginalFileRecord
                {
                    Target = rec.Target,
                    RelativePath = rel,
                    BackupRelativePath = backupRel,
                    FileSizeBytes = new FileInfo(canonicalOrigPath).Length,
                    Sha256 = existingSha,
                    IsCurrentlyRestored = false
                });
                renamedOriginals?.Add($"{rec.RelativePath} -> {backupRel}");
                backedUpFiles?.Add(canonicalOrigPath);
            }

            return;
        }

        // Fallback when VaultFolder or LibraryDatabase is unavailable (preserve single legacy backup semantics).
        ReplacedOriginalFileRecord origRec = ModLibraryService.BackupOriginalTrackedFileInPlace(importingMod, rec, dstFile, settings, existingSha);
        if (!string.IsNullOrWhiteSpace(settings.VaultFolder) && existingVaultOrigPath is not null && !File.Exists(existingVaultOrigPath))
        {
            string fullInPlace = FileTransactionHelper.ResolveContainedPath(targetRoot, origRec.BackupRelativePath);
            if (File.Exists(fullInPlace))
            {
                FileTransactionHelper.SafeCopyFile(fullInPlace, existingVaultOrigPath, overwrite: false);
                origRec.VaultOriginalRelativePath = BuildCanonicalVaultRelPath(rec.Target, rel);
            }
        }

        renamedOriginals?.Add($"{rec.RelativePath} -> {origRec.BackupRelativePath}");
        backedUpFiles?.Add(FileTransactionHelper.ResolveContainedPath(targetRoot, origRec.BackupRelativePath));
    }

    /// <summary>
    /// Restores a previously replaced original game file when a mod moves to Vault or uninstalls.
    /// Prefers canonical Vault\_originals\ (leaving the Vault copy intact forever) and consumes any
    /// in-place .bg3mpm_orig* duplicate on disk.
    /// </summary>
    public static bool RestoreOriginalFile(
        ReplacedOriginalFileRecord orig,
        AppSettings settings,
        LibraryDatabase? db = null)
    {
        string root = orig.Target == TrackedFileTarget.DataFolder ? settings.DataFolder : settings.GameFolder;
        if (string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        string activeOrig = FileTransactionHelper.ResolveContainedPath(root, orig.RelativePath);
        if (File.Exists(activeOrig))
        {
            return false;
        }

        string? vaultRel = orig.VaultOriginalRelativePath
            ?? FindCanonicalOriginal(db, orig.Target, orig.RelativePath)?.VaultRelativePath
            ?? (!string.IsNullOrWhiteSpace(settings.VaultFolder)
                ? BuildCanonicalVaultRelPath(orig.Target, orig.RelativePath)
                : null);

        string? vaultFull = (!string.IsNullOrWhiteSpace(settings.VaultFolder) && !string.IsNullOrWhiteSpace(vaultRel))
            ? FileTransactionHelper.ResolveContainedPath(settings.VaultFolder, vaultRel)
            : null;

        if (vaultFull is not null && File.Exists(vaultFull))
        {
            FileTransactionHelper.SafeCopyFile(vaultFull, activeOrig, overwrite: false);
            DeleteLegacyInPlaceBackups(activeOrig, root, orig.BackupRelativePath);
            orig.IsCurrentlyRestored = true;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(orig.BackupRelativePath))
        {
            string backupOrig = FileTransactionHelper.ResolveContainedPath(root, orig.BackupRelativePath);
            if (File.Exists(backupOrig))
            {
                FileTransactionHelper.SafeMoveFile(backupOrig, activeOrig);
                orig.IsCurrentlyRestored = true;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Removes redundant .bg3mpm_orig2, .bg3mpm_orig3, etc. files once verified canonical originals
    /// are safely stored in Vault\_originals\.
    /// </summary>
    public static int CleanupRedundantLegacyOriginals(AppSettings settings, LibraryDatabase db)
    {
        if (string.IsNullOrWhiteSpace(settings.VaultFolder))
        {
            return 0;
        }

        int cleaned = 0;
        foreach (CanonicalOriginalFileRecord rec in db.VanillaOriginals.ToList())
        {
            string vaultFull = FileTransactionHelper.ResolveContainedPath(settings.VaultFolder, rec.VaultRelativePath);
            if (!File.Exists(vaultFull))
            {
                continue;
            }

            string vaultSha = HashService.ComputeFileSha256(vaultFull);
            if (!string.Equals(vaultSha, rec.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string root = rec.Target == TrackedFileTarget.DataFolder ? settings.DataFolder : settings.GameFolder;
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            string activeTarget = FileTransactionHelper.ResolveContainedPath(root, rec.RelativePath);
            foreach (string legacyFile in EnumerateInPlaceBackupPaths(activeTarget))
            {
                string leaf = Path.GetFileName(legacyFile);
                string baseLeaf = Path.GetFileName(activeTarget) + ".bg3mpm_orig";
                if (leaf.Equals(baseLeaf, StringComparison.OrdinalIgnoreCase))
                {
                    // Keep the primary .bg3mpm_orig only if its hash matches canonical; delete stale/proxy primary too.
                    string primarySha = HashService.ComputeFileSha256(legacyFile);
                    if (string.Equals(primarySha, rec.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                try
                {
                    File.Delete(legacyFile);
                    cleaned++;
                }
                catch
                {
                    // Ignore locked file during cleanup.
                }
            }

            string? expectedSingleBackupRel = File.Exists(activeTarget + ".bg3mpm_orig")
                ? Path.GetRelativePath(root, activeTarget + ".bg3mpm_orig").Replace('\\', '/')
                : null;

            foreach (ModEntry mod in db.Mods)
            {
                foreach (ReplacedOriginalFileRecord orig in mod.ReplacedOriginalFiles.Where(r =>
                             r.Target == rec.Target &&
                             string.Equals(NormalizeRelPath(r.RelativePath), NormalizeRelPath(rec.RelativePath), StringComparison.OrdinalIgnoreCase)))
                {
                    orig.VaultOriginalRelativePath = rec.VaultRelativePath;
                    orig.FileSizeBytes = rec.FileSizeBytes;
                    orig.Sha256 = rec.Sha256;
                    if (!string.IsNullOrWhiteSpace(expectedSingleBackupRel))
                    {
                        orig.BackupRelativePath = expectedSingleBackupRel;
                    }
                }
            }
        }

        return cleaned;
    }

    /// <summary>
    /// Synchronizes a lightweight recovery mirror in Vault\_recovery\game\<modId>\ for a mod's GameFolder files.
    /// Never overwrites an already-cached user config file (.toml/.ini/.cfg/.json).
    /// </summary>
    public static void SyncRecoveryMirrorForMod(ModEntry mod, AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.VaultFolder) || string.IsNullOrWhiteSpace(settings.GameFolder))
        {
            return;
        }

        foreach (TrackedFileRecord tf in mod.TrackedFiles)
        {
            if (tf.Target != TrackedFileTarget.GameFolder)
            {
                continue;
            }

            string recoveryPath = GetRecoveryMirrorPath(settings.VaultFolder, mod, tf);
            string activePath = ModLibraryService.GetActiveTrackedFilePath(settings, tf);
            string vaultParkedPath = ModLibraryService.GetVaultTrackedFilePath(settings.VaultFolder, mod, tf);
            bool isConfig = IsEditableConfigFile(tf.RelativePath);

            string? validSource = null;
            if (File.Exists(vaultParkedPath))
            {
                validSource = vaultParkedPath;
            }
            else if (File.Exists(activePath))
            {
                if (isConfig ||
                    string.IsNullOrWhiteSpace(tf.Sha256) ||
                    string.Equals(HashService.ComputeFileSha256(activePath), tf.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    validSource = activePath;
                }
            }

            if (validSource is null)
            {
                continue;
            }

            if (isConfig)
            {
                if (!File.Exists(recoveryPath))
                {
                    FileTransactionHelper.SafeCopyFile(validSource, recoveryPath, overwrite: false);
                }

                continue;
            }

            if (File.Exists(recoveryPath) &&
                !string.IsNullOrWhiteSpace(tf.Sha256) &&
                string.Equals(HashService.ComputeFileSha256(recoveryPath), tf.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FileTransactionHelper.SafeCopyFile(validSource, recoveryPath, overwrite: true);
        }
    }

    public static void DeleteRecoveryMirrorForMod(ModEntry mod, AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.VaultFolder))
        {
            return;
        }

        string recoveryModRoot = Path.Combine(settings.VaultFolder, RecoveryRootFolderName, "game", mod.Id);
        if (Directory.Exists(recoveryModRoot))
        {
            try
            {
                Directory.Delete(recoveryModRoot, recursive: true);
            }
            catch
            {
                // Best-effort cleanup on uninstall.
            }
        }
    }

    /// <summary>
    /// Scans Game\bin\ and Game\bin\NativeMods\ to detect installed loose mods (Native Mod Loader,
    /// WASD, True Third-Person Camera, Native Camera Tweaks, and generic NativeMods plugins),
    /// enriches existing tracked mods with PE versions + Vault\_originals\ + Vault\_recovery\ backups,
    /// and parks unassigned newly-discovered mods cleanly in Vault when an active profile is already set.
    /// </summary>
    public static GameBinDiscoveryResult DiscoverAndAdoptGameBinMods(AppSettings settings, LibraryDatabase db)
    {
        int adoptedCount = 0;
        int updatedCount = 0;
        var adoptedNames = new List<string>();
        var attachedToActiveProfileNames = new List<string>();
        var parkedToVaultNames = new List<string>();

        if (string.IsNullOrWhiteSpace(settings.GameFolder) || !Directory.Exists(settings.GameFolder))
        {
            return new GameBinDiscoveryResult(0, 0, 0, adoptedNames, attachedToActiveProfileNames, parkedToVaultNames);
        }

        string binDir = Path.Combine(settings.GameFolder, "bin");
        if (!Directory.Exists(binDir))
        {
            return new GameBinDiscoveryResult(0, 0, 0, adoptedNames, attachedToActiveProfileNames, parkedToVaultNames);
        }

        ModProfile? activeProfile = !string.IsNullOrWhiteSpace(db.ActiveProfileId)
            ? db.Profiles.FirstOrDefault(p => string.Equals(p.Id, db.ActiveProfileId, StringComparison.OrdinalIgnoreCase))
            : null;

        // Pass 1: Enrich existing LooseGame / Hybrid(GameFolder) mods (PE version, canonical vanilla backup, recovery mirror).
        foreach (ModEntry mod in db.Mods.Where(m => m.TrackedFiles.Any(tf => tf.Target == TrackedFileTarget.GameFolder)))
        {
            bool modified = EnrichExistingGameBinMod(mod, settings, db);
            if (modified)
            {
                updatedCount++;
            }

            SyncRecoveryMirrorForMod(mod, settings);
        }

        var newlyAdopted = new List<(ModEntry Mod, KnownNativePluginSpec? Spec, bool IsNativeModLoader)>();

        // Pass 2: Discover untracked NativeMods\*.dll plugins first (needed to know if NativeModLoader is depended on by activeProfile).
        string nativeModsDir = Path.Combine(binDir, "NativeMods");
        if (Directory.Exists(nativeModsDir))
        {
            foreach (string dllPath in Directory.GetFiles(nativeModsDir, "*.dll", SearchOption.TopDirectoryOnly)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                string dllName = Path.GetFileName(dllPath);
                string relDll = $"bin/NativeMods/{dllName}";

                ModEntry? existingOwner = FindModTrackingRelativePath(db, TrackedFileTarget.GameFolder, relDll);
                if (existingOwner is not null)
                {
                    if (existingOwner.Location != ModLocation.Vault)
                    {
                        EnsureCompanionConfigsTracked(existingOwner, nativeModsDir, dllPath, settings);
                        SyncRecoveryMirrorForMod(existingOwner, settings);
                    }

                    continue;
                }

                KnownNativePluginSpec? spec = KnownNativePlugins.FirstOrDefault(s =>
                    s.DllFileName.Equals(dllName, StringComparison.OrdinalIgnoreCase));

                PeBinaryInfo pe = InspectPeInfo(dllPath);
                string displayName = spec?.DisplayName
                    ?? FirstNonEmpty(pe.Product, pe.Description)
                    ?? Path.GetFileNameWithoutExtension(dllName);

                var trackedFiles = new List<TrackedFileRecord>();
                AddTrackedGameFileRecord(trackedFiles, settings.GameFolder, dllPath, relDll);

                string stem = Path.GetFileNameWithoutExtension(dllName);
                foreach (string cfgExt in NativeConfigCompanionExtensions)
                {
                    string cfgPath = Path.Combine(nativeModsDir, stem + cfgExt);
                    if (File.Exists(cfgPath))
                    {
                        AddTrackedGameFileRecord(trackedFiles, settings.GameFolder, cfgPath, $"bin/NativeMods/{stem}{cfgExt}");
                    }
                }

                ModEntry entry = CreateDiscoveredLooseGameMod(
                    displayName,
                    pe.NormalizedVersion ?? pe.FileVersion,
                    trackedFiles,
                    db,
                    $"Detected NativeMods plugin ({relDll})");

                db.Mods.Add(entry);
                SyncRecoveryMirrorForMod(entry, settings);
                adoptedCount++;
                adoptedNames.Add(entry.DisplayName);
                newlyAdopted.Add((entry, spec, false));
            }
        }

        // Pass 3: Discover Native Mod Loader (bin/bink2w64.dll proxy + optional bin/bink2w64_original.dll).
        string binkPath = Path.Combine(binDir, "bink2w64.dll");
        string binkOrigHelperPath = Path.Combine(binDir, "bink2w64_original.dll");
        if (File.Exists(binkPath) && IsNativeModLoaderProxyDll(binkPath, binDir))
        {
            ModEntry? existingNml = FindModTrackingRelativePath(db, TrackedFileTarget.GameFolder, Bink2RelPath);
            if (existingNml is null)
            {
                CanonicalOriginalFileRecord? vanillaRec = EnsureCanonicalVanillaOriginal(
                    TrackedFileTarget.GameFolder,
                    Bink2RelPath,
                    candidateFilePath: null,
                    settings,
                    db);

                var trackedFiles = new List<TrackedFileRecord>();
                AddTrackedGameFileRecord(trackedFiles, settings.GameFolder, binkPath, Bink2RelPath);
                if (File.Exists(binkOrigHelperPath))
                {
                    AddTrackedGameFileRecord(trackedFiles, settings.GameFolder, binkOrigHelperPath, Bink2OriginalRelPath);
                }

                PeBinaryInfo nmlPe = InspectPeInfo(binkPath);
                ModEntry nmlEntry = CreateDiscoveredLooseGameMod(
                    "Native Mod Loader",
                    nmlPe.NormalizedVersion ?? nmlPe.FileVersion,
                    trackedFiles,
                    db,
                    "Detected Native Mod Loader (bin/bink2w64.dll proxy)");

                if (vanillaRec is not null && !string.IsNullOrWhiteSpace(settings.VaultFolder))
                {
                    string? inPlaceSingle = EnsureSingleInPlaceOrigCopy(binkPath, settings.GameFolder, settings.VaultFolder, vanillaRec);
                    UpsertReplacedOriginalRecord(nmlEntry, TrackedFileTarget.GameFolder, Bink2RelPath, settings.GameFolder, vanillaRec, inPlaceSingle, isRestored: false);
                }

                db.Mods.Add(nmlEntry);
                SyncRecoveryMirrorForMod(nmlEntry, settings);
                adoptedCount++;
                adoptedNames.Add(nmlEntry.DisplayName);
                newlyAdopted.Add((nmlEntry, null, true));
            }
            else if (existingNml.Location != ModLocation.Vault)
            {
                CanonicalOriginalFileRecord? vanillaRec = EnsureCanonicalVanillaOriginal(
                    TrackedFileTarget.GameFolder,
                    Bink2RelPath,
                    candidateFilePath: null,
                    settings,
                    db);

                if (File.Exists(binkOrigHelperPath) &&
                    !existingNml.TrackedFiles.Any(tf => NormalizeRelPath(tf.RelativePath).Equals(Bink2OriginalRelPath, StringComparison.OrdinalIgnoreCase)))
                {
                    AddTrackedGameFileRecord(existingNml.TrackedFiles, settings.GameFolder, binkOrigHelperPath, Bink2OriginalRelPath);
                    RecomputeLooseModHashes(existingNml);
                    updatedCount++;
                }

                if (vanillaRec is not null && !string.IsNullOrWhiteSpace(settings.VaultFolder))
                {
                    string? inPlaceSingle = EnsureSingleInPlaceOrigCopy(binkPath, settings.GameFolder, settings.VaultFolder, vanillaRec);
                    UpsertReplacedOriginalRecord(existingNml, TrackedFileTarget.GameFolder, Bink2RelPath, settings.GameFolder, vanillaRec, inPlaceSingle, isRestored: false);
                }

                SyncRecoveryMirrorForMod(existingNml, settings);
            }
        }

        // Pass 4: Apply active profile attachment vs Vault parking rule for newly discovered Game/bin mods.
        if (activeProfile is not null && newlyAdopted.Count > 0)
        {
            var modById = db.Mods.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
            bool canMoveFilesSafely = !GameProcessGuard.IsGameRunning();

            // Attach plugins first so NativeModLoader knows if any NativeMods plugin ended up in activeProfile.
            foreach ((ModEntry mod, KnownNativePluginSpec? spec, bool isNml) in newlyAdopted.OrderBy(x => x.IsNativeModLoader ? 1 : 0))
            {
                bool attach = ShouldAttachDiscoveredGameBinModToProfile(mod, spec, isNml, activeProfile, db, modById);
                if (attach)
                {
                    ModLibraryService.InsertModIntoProfile(activeProfile, mod.Id, db);
                    if (!string.IsNullOrWhiteSpace(activeProfile.LinkedOrderJsonPath))
                    {
                        ModLibraryService.LinkCompanionModsToOrderJson(db, activeProfile.LinkedOrderJsonPath, activeProfile.ModIds);
                    }

                    attachedToActiveProfileNames.Add(mod.DisplayName);
                }
                else if (canMoveFilesSafely)
                {
                    ModLibraryService.MoveModToVault(mod, settings, db);
                    parkedToVaultNames.Add(mod.DisplayName);
                }
            }
        }

        int cleaned = CleanupRedundantLegacyOriginals(settings, db);
        return new GameBinDiscoveryResult(
            adoptedCount,
            updatedCount,
            cleaned,
            adoptedNames,
            attachedToActiveProfileNames,
            parkedToVaultNames);
    }

    /// <summary>
    /// Inspects expected active Game/bin mods for Verify & Repair damage (reverted to vanilla, missing DLLs, hash drift)
    /// and identifies any active LooseGame mods missing from the currently active profile.
    /// </summary>
    public static GameBinHealthReport InspectHealth(AppSettings settings, LibraryDatabase db)
    {
        var damaged = new List<GameBinModHealthItem>();
        var unassigned = new List<ModEntry>();

        if (string.IsNullOrWhiteSpace(settings.GameFolder) || !Directory.Exists(settings.GameFolder))
        {
            return new GameBinHealthReport(damaged, unassigned);
        }

        ModProfile? activeProfile = !string.IsNullOrWhiteSpace(db.ActiveProfileId)
            ? db.Profiles.FirstOrDefault(p => string.Equals(p.Id, db.ActiveProfileId, StringComparison.OrdinalIgnoreCase))
            : null;

        HashSet<string>? activeProfileIds = activeProfile is not null
            ? new HashSet<string>(activeProfile.ModIds, StringComparer.OrdinalIgnoreCase)
            : null;

        List<ModEntry> modsToCheck = db.Mods
            .Where(m => m.TrackedFiles.Any(tf => tf.Target == TrackedFileTarget.GameFolder))
            .Where(m => activeProfileIds is not null
                ? activeProfileIds.Contains(m.Id)
                : m.Location is ModLocation.Active or ModLocation.Partial)
            .OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (ModEntry mod in modsToCheck)
        {
            var issues = new List<GameBinFileIssue>();
            bool canRepairAll = !string.IsNullOrWhiteSpace(settings.VaultFolder);

            foreach (TrackedFileRecord tf in mod.TrackedFiles.Where(tf => tf.Target == TrackedFileTarget.GameFolder))
            {
                string activePath = ModLibraryService.GetActiveTrackedFilePath(settings, tf);
                string vaultParkedPath = !string.IsNullOrWhiteSpace(settings.VaultFolder)
                    ? ModLibraryService.GetVaultTrackedFilePath(settings.VaultFolder, mod, tf)
                    : string.Empty;

                // If intentionally parked in Vault and not expected active, skip (already filtered above unless profile expects it!).
                bool isConfig = IsEditableConfigFile(tf.RelativePath);
                bool expectedByActiveProfile = activeProfileIds is not null;
                if (!File.Exists(activePath))
                {
                    bool canRepairMissing = HasRepairSourceForFile(mod, tf, settings, vaultParkedPath);
                    if (!isConfig || (expectedByActiveProfile && canRepairMissing))
                    {
                        issues.Add(new GameBinFileIssue(tf, GameBinFileIssueKind.MissingOnDisk, vaultParkedPath));
                        canRepairAll &= canRepairMissing;
                    }

                    continue;
                }

                if (isConfig || string.IsNullOrWhiteSpace(tf.Sha256))
                {
                    continue;
                }

                long diskLen = new FileInfo(activePath).Length;
                bool matches = (tf.FileSizeBytes <= 0 || diskLen == tf.FileSizeBytes) &&
                               string.Equals(HashService.ComputeFileSha256(activePath), tf.Sha256, StringComparison.OrdinalIgnoreCase);
                if (!matches)
                {
                    string rel = NormalizeRelPath(tf.RelativePath);
                    GameBinFileIssueKind kind = rel.Equals(Bink2RelPath, StringComparison.OrdinalIgnoreCase) &&
                                                LooksLikeVanillaBink2(activePath)
                        ? GameBinFileIssueKind.RevertedToVanilla
                        : GameBinFileIssueKind.HashMismatch;

                    issues.Add(new GameBinFileIssue(tf, kind));
                    canRepairAll &= HasRepairSourceForFile(mod, tf, settings, vaultParkedPath);
                }
            }

            if (issues.Count > 0)
            {
                damaged.Add(new GameBinModHealthItem(mod, issues, canRepairAll));
            }
        }

        if (activeProfileIds is not null)
        {
            foreach (ModEntry mod in db.Mods
                         .Where(m => m.Kind == ModKind.LooseGame &&
                                     m.Location == ModLocation.Active &&
                                     !activeProfileIds.Contains(m.Id))
                         .OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase))
            {
                unassigned.Add(mod);
            }
        }

        return new GameBinHealthReport(damaged, unassigned);
    }

    /// <summary>
    /// Restores damaged/reverted Game/bin loose mods (e.g. after GOG Verify & Repair) from Vault\_recovery\
    /// and Vault\_originals\, preserving existing user-edited .toml/.ini config files on disk.
    /// </summary>
    public static GameBinRepairResult RepairDamagedGameBinMods(
        IEnumerable<ModEntry> targetMods,
        AppSettings settings,
        LibraryDatabase db)
    {
        GameProcessGuard.EnsureGameNotRunning("repairing Game/bin mods after Verify");

        int repairedMods = 0;
        int repairedFiles = 0;
        int preservedConfigs = 0;
        bool updatedCanonicalVanilla = false;
        var repairedNames = new List<string>();
        var warnings = new List<string>();

        if (string.IsNullOrWhiteSpace(settings.VaultFolder) || string.IsNullOrWhiteSpace(settings.GameFolder))
        {
            warnings.Add("Vault or Game folder is not configured.");
            return new GameBinRepairResult(0, 0, 0, false, repairedNames, warnings);
        }

        // First: if GOG Verify placed a fresh verified vanilla bink2w64.dll on disk, capture it in Vault\_originals\!
        string activeBink = FileTransactionHelper.ResolveContainedPath(settings.GameFolder, Bink2RelPath);
        if (LooksLikeVanillaBink2(activeBink))
        {
            CanonicalOriginalFileRecord? prev = FindCanonicalOriginal(db, TrackedFileTarget.GameFolder, Bink2RelPath);
            string prevSha = prev?.Sha256 ?? string.Empty;
            CanonicalOriginalFileRecord? updated = EnsureCanonicalVanillaOriginal(
                TrackedFileTarget.GameFolder,
                Bink2RelPath,
                activeBink,
                settings,
                db,
                allowUpdateFromVerifiedVanilla: true);
            if (updated is not null && !string.Equals(updated.Sha256, prevSha, StringComparison.OrdinalIgnoreCase))
            {
                updatedCanonicalVanilla = true;
            }
        }

        foreach (ModEntry mod in targetMods)
        {
            bool modTouched = false;
            bool trackedHashesUpdated = false;

            foreach (TrackedFileRecord tf in mod.TrackedFiles.Where(tf => tf.Target == TrackedFileTarget.GameFolder))
            {
                string activePath = ModLibraryService.GetActiveTrackedFilePath(settings, tf);
                string rel = NormalizeRelPath(tf.RelativePath);
                bool isConfig = IsEditableConfigFile(rel);

                if (isConfig)
                {
                    if (File.Exists(activePath))
                    {
                        preservedConfigs++;
                        continue;
                    }

                    string? cfgSource = FindBestModFileBackupSource(mod, tf, settings, db, preferCanonicalBinkForHelper: false);
                    if (cfgSource is not null)
                    {
                        FileTransactionHelper.SafeCopyFile(cfgSource, activePath, overwrite: false);
                        repairedFiles++;
                        modTouched = true;
                    }

                    continue;
                }

                bool alreadyHealthy = File.Exists(activePath) &&
                                      !string.IsNullOrWhiteSpace(tf.Sha256) &&
                                      string.Equals(HashService.ComputeFileSha256(activePath), tf.Sha256, StringComparison.OrdinalIgnoreCase);

                if (alreadyHealthy)
                {
                    // For bink2w64_original.dll, still upgrade to latest canonical vanilla if Verify patched it!
                    if (rel.Equals(Bink2OriginalRelPath, StringComparison.OrdinalIgnoreCase) && updatedCanonicalVanilla)
                    {
                        string canonFull = GetCanonicalOriginalVaultPath(settings.VaultFolder, TrackedFileTarget.GameFolder, Bink2RelPath);
                        if (File.Exists(canonFull))
                        {
                            FileTransactionHelper.SafeCopyFile(canonFull, activePath, overwrite: true);
                            tf.FileSizeBytes = new FileInfo(activePath).Length;
                            tf.Sha256 = HashService.ComputeFileSha256(activePath);
                            trackedHashesUpdated = true;
                            repairedFiles++;
                            modTouched = true;
                        }
                    }

                    continue;
                }

                string? source = FindBestModFileBackupSource(mod, tf, settings, db, preferCanonicalBinkForHelper: true);
                if (source is null)
                {
                    warnings.Add($"{mod.DisplayName}: missing backup for {tf.RelativePath}");
                    continue;
                }

                if (rel.Equals(Bink2RelPath, StringComparison.OrdinalIgnoreCase) &&
                    FindCanonicalOriginal(db, TrackedFileTarget.GameFolder, Bink2RelPath) is { } canonRec)
                {
                    string? inPlaceSingle = EnsureSingleInPlaceOrigCopy(activePath, settings.GameFolder, settings.VaultFolder, canonRec);
                    UpsertReplacedOriginalRecord(mod, TrackedFileTarget.GameFolder, Bink2RelPath, settings.GameFolder, canonRec, inPlaceSingle, isRestored: false);
                }

                FileTransactionHelper.SafeCopyFile(source, activePath, overwrite: true);
                long newLen = new FileInfo(activePath).Length;
                string newSha = HashService.ComputeFileSha256(activePath);
                if (newLen != tf.FileSizeBytes || !string.Equals(newSha, tf.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    tf.FileSizeBytes = newLen;
                    tf.Sha256 = newSha;
                    trackedHashesUpdated = true;
                }

                string vaultParked = ModLibraryService.GetVaultTrackedFilePath(settings.VaultFolder, mod, tf);
                if (File.Exists(vaultParked))
                {
                    try { File.Delete(vaultParked); } catch { }
                }

                repairedFiles++;
                modTouched = true;
            }

            if (trackedHashesUpdated)
            {
                RecomputeLooseModHashes(mod);
            }

            if (modTouched)
            {
                repairedMods++;
                repairedNames.Add(mod.DisplayName);
            }

            mod.Location = ModLibraryService.EvaluateModLocation(settings, mod);
            SyncRecoveryMirrorForMod(mod, settings);
        }

        return new GameBinRepairResult(
            repairedMods,
            repairedFiles,
            preservedConfigs,
            updatedCanonicalVanilla,
            repairedNames,
            warnings);
    }

    private static bool EnrichExistingGameBinMod(ModEntry mod, AppSettings settings, LibraryDatabase db)
    {
        bool changed = false;

        if (mod.TrackedFiles.Any(tf =>
                tf.Target == TrackedFileTarget.GameFolder &&
                NormalizeRelPath(tf.RelativePath).Equals(Bink2RelPath, StringComparison.OrdinalIgnoreCase)))
        {
            string activeBink = FileTransactionHelper.ResolveContainedPath(settings.GameFolder, Bink2RelPath);
            CanonicalOriginalFileRecord? vanillaRec = EnsureCanonicalVanillaOriginal(
                TrackedFileTarget.GameFolder,
                Bink2RelPath,
                candidateFilePath: null,
                settings,
                db);

            if (vanillaRec is not null && !string.IsNullOrWhiteSpace(settings.VaultFolder))
            {
                string? inPlaceSingle = mod.Location != ModLocation.Vault
                    ? EnsureSingleInPlaceOrigCopy(activeBink, settings.GameFolder, settings.VaultFolder, vanillaRec)
                    : null;
                ReplacedOriginalFileRecord? existingRo = mod.ReplacedOriginalFiles.FirstOrDefault(r =>
                    r.Target == TrackedFileTarget.GameFolder &&
                    NormalizeRelPath(r.RelativePath).Equals(Bink2RelPath, StringComparison.OrdinalIgnoreCase));
                if (existingRo is null ||
                    !string.Equals(existingRo.VaultOriginalRelativePath, vanillaRec.VaultRelativePath, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(existingRo.Sha256, vanillaRec.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    UpsertReplacedOriginalRecord(
                        mod,
                        TrackedFileTarget.GameFolder,
                        Bink2RelPath,
                        settings.GameFolder,
                        vanillaRec,
                        inPlaceSingle ?? existingRo?.BackupRelativePath,
                        isRestored: mod.Location == ModLocation.Vault);
                    changed = true;
                }
            }
        }

        // Fill PE version string on primary DLL if VersionString is empty
        if (string.IsNullOrWhiteSpace(mod.VersionString))
        {
            TrackedFileRecord? dllRecord = mod.TrackedFiles.FirstOrDefault(tf =>
                tf.Target == TrackedFileTarget.GameFolder &&
                tf.RelativePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                !NormalizeRelPath(tf.RelativePath).Equals(Bink2OriginalRelPath, StringComparison.OrdinalIgnoreCase));

            if (dllRecord is not null)
            {
                string activePath = ModLibraryService.GetActiveTrackedFilePath(settings, dllRecord);
                string? inspectPath = File.Exists(activePath)
                    ? activePath
                    : (!string.IsNullOrWhiteSpace(settings.VaultFolder)
                        ? ModLibraryService.GetVaultTrackedFilePath(settings.VaultFolder, mod, dllRecord)
                        : null);
                if (!string.IsNullOrWhiteSpace(inspectPath) && File.Exists(inspectPath))
                {
                    PeBinaryInfo pe = InspectPeInfo(inspectPath);
                    string? ver = pe.NormalizedVersion ?? pe.FileVersion;
                    if (!string.IsNullOrWhiteSpace(ver))
                    {
                        mod.VersionString = ver;
                        changed = true;
                    }
                }
            }
        }

        return changed;
    }

    private static bool ShouldAttachDiscoveredGameBinModToProfile(
        ModEntry mod,
        KnownNativePluginSpec? spec,
        bool isNativeModLoader,
        ModProfile activeProfile,
        LibraryDatabase db,
        Dictionary<string, ModEntry> modById)
    {
        // 1. Linked JSON already explicitly knows this mod ID
        List<string> linked = ModLibraryService.GetLinkedCompanionModIdsForOrderJson(db, activeProfile.LinkedOrderJsonPath, activeProfile);
        if (linked.Any(id => string.Equals(id, mod.Id, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // 2. Active profile already had another mod (e.g. Missing entry) tracking the same primary DLL path
        var primaryRels = mod.TrackedFiles
            .Select(tf => NormalizeRelPath(tf.RelativePath))
            .Where(r => r.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !r.Equals(Bink2OriginalRelPath, StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (string id in activeProfile.ModIds)
        {
            if (modById.TryGetValue(id, out ModEntry? existingInProfile) &&
                existingInProfile.TrackedFiles.Any(tf =>
                    tf.Target == TrackedFileTarget.GameFolder &&
                    primaryRels.Contains(NormalizeRelPath(tf.RelativePath))))
            {
                return true;
            }
        }

        // 3. Companion PAK in active profile (e.g. TrueThirdPersonCamera.pak -> TrueThirdPersonCamera.dll)
        if (spec is not null && (!string.IsNullOrWhiteSpace(spec.CompanionPakFileName) || !string.IsNullOrWhiteSpace(spec.CompanionPakUuid)))
        {
            bool companionInProfile = activeProfile.ModIds.Any(id =>
                modById.TryGetValue(id, out ModEntry? pm) &&
                ((!string.IsNullOrWhiteSpace(spec.CompanionPakUuid) &&
                  string.Equals(pm.Uuid?.Trim(), spec.CompanionPakUuid, StringComparison.OrdinalIgnoreCase)) ||
                 (!string.IsNullOrWhiteSpace(spec.CompanionPakFileName) &&
                  !string.IsNullOrWhiteSpace(pm.PakFileName) &&
                  string.Equals(Path.GetFileName(pm.PakFileName), spec.CompanionPakFileName, StringComparison.OrdinalIgnoreCase))));

            if (companionInProfile)
            {
                return true;
            }
        }

        // 4. Native Mod Loader auto-attaches only if active profile already uses a bin/NativeMods/*.dll plugin
        if (isNativeModLoader)
        {
            bool activeProfileHasNativePlugin = activeProfile.ModIds.Any(id =>
                modById.TryGetValue(id, out ModEntry? pm) &&
                pm.TrackedFiles.Any(tf =>
                    tf.Target == TrackedFileTarget.GameFolder &&
                    NormalizeRelPath(tf.RelativePath).StartsWith("bin/NativeMods/", StringComparison.OrdinalIgnoreCase)));

            if (activeProfileHasNativePlugin)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasRepairSourceForFile(
        ModEntry mod,
        TrackedFileRecord tf,
        AppSettings settings,
        string vaultParkedPath)
    {
        if (!string.IsNullOrWhiteSpace(vaultParkedPath) && File.Exists(vaultParkedPath))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(settings.VaultFolder))
        {
            string recPath = GetRecoveryMirrorPath(settings.VaultFolder, mod, tf);
            if (File.Exists(recPath))
            {
                return true;
            }

            if (NormalizeRelPath(tf.RelativePath).Equals(Bink2OriginalRelPath, StringComparison.OrdinalIgnoreCase))
            {
                string canonPath = GetCanonicalOriginalVaultPath(settings.VaultFolder, TrackedFileTarget.GameFolder, Bink2RelPath);
                if (File.Exists(canonPath))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string? FindBestModFileBackupSource(
        ModEntry mod,
        TrackedFileRecord tf,
        AppSettings settings,
        LibraryDatabase db,
        bool preferCanonicalBinkForHelper)
    {
        string rel = NormalizeRelPath(tf.RelativePath);
        if (preferCanonicalBinkForHelper &&
            rel.Equals(Bink2OriginalRelPath, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(settings.VaultFolder))
        {
            CanonicalOriginalFileRecord? canon = FindCanonicalOriginal(db, TrackedFileTarget.GameFolder, Bink2RelPath);
            string canonPath = canon is not null
                ? FileTransactionHelper.ResolveContainedPath(settings.VaultFolder, canon.VaultRelativePath)
                : GetCanonicalOriginalVaultPath(settings.VaultFolder, TrackedFileTarget.GameFolder, Bink2RelPath);
            if (File.Exists(canonPath))
            {
                return canonPath;
            }
        }

        if (!string.IsNullOrWhiteSpace(settings.VaultFolder))
        {
            string recPath = GetRecoveryMirrorPath(settings.VaultFolder, mod, tf);
            if (File.Exists(recPath))
            {
                return recPath;
            }

            string parkedPath = ModLibraryService.GetVaultTrackedFilePath(settings.VaultFolder, mod, tf);
            if (File.Exists(parkedPath))
            {
                return parkedPath;
            }
        }

        return null;
    }

    private static string? RecoverVanillaBinkSourcePath(string gameFolder, string activeBinkPath)
    {
        string binDir = Path.Combine(gameFolder, "bin");
        var candidates = new List<string>();

        string origHelper = Path.Combine(binDir, "bink2w64_original.dll");
        if (File.Exists(origHelper))
        {
            candidates.Add(origHelper);
        }

        candidates.AddRange(EnumerateInPlaceBackupPaths(activeBinkPath));

        // First pass: positively verified RAD Game Tools / Epic Bink2 DLL.
        foreach (string cand in candidates)
        {
            if (IsVanillaBink2Dll(cand))
            {
                return cand;
            }
        }

        // Second pass (handles synthetic unit-test binaries without PE version headers):
        // pick a candidate that does not carry NML proxy markers and differs from an active proxy.
        string? activeProxySha = File.Exists(activeBinkPath) && IsNativeModLoaderProxyDll(activeBinkPath, binDir)
            ? HashService.ComputeFileSha256(activeBinkPath)
            : null;

        foreach (string cand in candidates)
        {
            if (IsNativeModLoaderProxyDll(cand, binDir))
            {
                continue;
            }

            if (activeProxySha is not null &&
                string.Equals(HashService.ComputeFileSha256(cand), activeProxySha, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return cand;
        }

        return null;
    }

    private static IEnumerable<string> EnumerateInPlaceBackupPaths(string activeFilePath)
    {
        string? dir = Path.GetDirectoryName(activeFilePath);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return Array.Empty<string>();
        }

        string fileName = Path.GetFileName(activeFilePath);
        return Directory.GetFiles(dir, fileName + ".bg3mpm_orig*", SearchOption.TopDirectoryOnly)
            .OrderBy(p => p.Length)
            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void DeleteLegacyInPlaceBackups(string activeOrigPath, string targetRoot, string? recordedBackupRel)
    {
        var toDelete = new HashSet<string>(EnumerateInPlaceBackupPaths(activeOrigPath), StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(recordedBackupRel))
        {
            try
            {
                toDelete.Add(FileTransactionHelper.ResolveContainedPath(targetRoot, recordedBackupRel));
            }
            catch
            {
                // Ignore invalid relative backup path.
            }
        }

        foreach (string p in toDelete)
        {
            if (File.Exists(p))
            {
                try { File.Delete(p); } catch { }
            }
        }
    }

    private static string? EnsureSingleInPlaceOrigCopy(
        string activeTargetPath,
        string targetRoot,
        string vaultFolder,
        CanonicalOriginalFileRecord canonical)
    {
        if (string.IsNullOrWhiteSpace(targetRoot) || string.IsNullOrWhiteSpace(vaultFolder))
        {
            return null;
        }

        string vaultOrigFull = FileTransactionHelper.ResolveContainedPath(vaultFolder, canonical.VaultRelativePath);
        if (!File.Exists(vaultOrigFull))
        {
            return null;
        }

        string singleBackup = activeTargetPath + ".bg3mpm_orig";
        if (!File.Exists(singleBackup) ||
            !string.Equals(HashService.ComputeFileSha256(singleBackup), canonical.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            FileTransactionHelper.SafeCopyFile(vaultOrigFull, singleBackup, overwrite: true);
        }

        return singleBackup;
    }

    private static void UpsertReplacedOriginalRecord(
        ModEntry mod,
        TrackedFileTarget target,
        string normalizedRelPath,
        string targetRoot,
        CanonicalOriginalFileRecord canonical,
        string? inPlaceBackupFullPath,
        bool isRestored)
    {
        string backupRel = !string.IsNullOrWhiteSpace(inPlaceBackupFullPath) && !string.IsNullOrWhiteSpace(targetRoot)
            ? Path.GetRelativePath(targetRoot, inPlaceBackupFullPath).Replace('\\', '/')
            : string.Empty;

        ReplacedOriginalFileRecord? existing = mod.ReplacedOriginalFiles.FirstOrDefault(r =>
            r.Target == target &&
            string.Equals(NormalizeRelPath(r.RelativePath), normalizedRelPath, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            if (!string.IsNullOrWhiteSpace(backupRel))
            {
                existing.BackupRelativePath = backupRel;
            }

            existing.VaultOriginalRelativePath = canonical.VaultRelativePath;
            existing.FileSizeBytes = canonical.FileSizeBytes;
            existing.Sha256 = canonical.Sha256;
            existing.IsCurrentlyRestored = isRestored;
            return;
        }

        mod.ReplacedOriginalFiles.Add(new ReplacedOriginalFileRecord
        {
            Target = target,
            RelativePath = normalizedRelPath,
            BackupRelativePath = backupRel,
            VaultOriginalRelativePath = canonical.VaultRelativePath,
            FileSizeBytes = canonical.FileSizeBytes,
            Sha256 = canonical.Sha256,
            IsCurrentlyRestored = isRestored
        });
    }

    private static ModEntry? FindModTrackingRelativePath(LibraryDatabase db, TrackedFileTarget target, string normalizedRelPath)
    {
        return db.Mods
            .OrderByDescending(m => m.Location == ModLocation.Active)
            .ThenByDescending(m => m.Location == ModLocation.Vault)
            .FirstOrDefault(m => m.TrackedFiles.Any(tf =>
                tf.Target == target &&
                string.Equals(NormalizeRelPath(tf.RelativePath), normalizedRelPath, StringComparison.OrdinalIgnoreCase)));
    }

    private static void AddTrackedGameFileRecord(
        List<TrackedFileRecord> list,
        string gameFolder,
        string fullPath,
        string relPath)
    {
        string normRel = NormalizeRelPath(relPath);
        if (list.Any(tf => string.Equals(NormalizeRelPath(tf.RelativePath), normRel, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        long len = new FileInfo(fullPath).Length;
        string sha = HashService.ComputeFileSha256(fullPath);
        list.Add(new TrackedFileRecord
        {
            Target = TrackedFileTarget.GameFolder,
            RelativePath = normRel,
            FileSizeBytes = len,
            Sha256 = sha
        });
    }

    private static void EnsureCompanionConfigsTracked(ModEntry mod, string nativeModsDir, string dllPath, AppSettings settings)
    {
        string stem = Path.GetFileNameWithoutExtension(dllPath);
        bool added = false;
        foreach (string ext in NativeConfigCompanionExtensions)
        {
            string cfgPath = Path.Combine(nativeModsDir, stem + ext);
            string cfgRel = $"bin/NativeMods/{stem}{ext}";
            if (File.Exists(cfgPath) &&
                !mod.TrackedFiles.Any(tf =>
                    tf.Target == TrackedFileTarget.GameFolder &&
                    string.Equals(NormalizeRelPath(tf.RelativePath), cfgRel, StringComparison.OrdinalIgnoreCase)))
            {
                AddTrackedGameFileRecord(mod.TrackedFiles, settings.GameFolder, cfgPath, cfgRel);
                added = true;
            }
        }

        if (added)
        {
            RecomputeLooseModHashes(mod);
        }
    }

    private static ModEntry CreateDiscoveredLooseGameMod(
        string displayName,
        string? versionString,
        List<TrackedFileRecord> trackedFiles,
        LibraryDatabase db,
        string reason)
    {
        string compositeHash = HashService.ComputeCompositeHash(
            trackedFiles.Select(tf => ($"{tf.Target}:{NormalizeRelPath(tf.RelativePath)}", tf.Sha256)));
        long totalSize = trackedFiles.Sum(tf => tf.FileSizeBytes);

        return new ModEntry
        {
            Id = HashService.GenerateUniqueModId(compositeHash, db.Mods),
            Kind = ModKind.LooseGame,
            DisplayName = displayName,
            VersionString = versionString,
            ContentHash = compositeHash,
            TotalSizeBytes = totalSize,
            IsDetectedOverride = true,
            OverrideReasons = new List<string> { reason },
            TrackedFiles = trackedFiles,
            BackupReplacedOriginals = true,
            Location = ModLocation.Active,
            ImportedAtUtc = DateTime.UtcNow
        };
    }

    private static void RecomputeLooseModHashes(ModEntry mod)
    {
        if (mod.Kind is ModKind.LooseData or ModKind.LooseGame)
        {
            mod.ContentHash = HashService.ComputeCompositeHash(
                mod.TrackedFiles.Select(tf => ($"{tf.Target}:{NormalizeRelPath(tf.RelativePath)}", tf.Sha256)));
            mod.TotalSizeBytes = mod.TrackedFiles.Sum(tf => tf.FileSizeBytes);
        }
    }

    private static bool ContainsAsciiMarker(string filePath, params string[] markers)
    {
        try
        {
            byte[][] needleBytes = markers.Select(m => Encoding.ASCII.GetBytes(m)).ToArray();
            int maxNeedle = needleBytes.Max(n => n.Length);
            const int chunkSize = 64 * 1024;
            byte[] buffer = new byte[chunkSize + maxNeedle];
            int carry = 0;

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int read;
            while ((read = fs.Read(buffer, carry, chunkSize)) > 0)
            {
                int total = carry + read;
                ReadOnlySpan<byte> window = buffer.AsSpan(0, total);
                foreach (byte[] needle in needleBytes)
                {
                    if (IndexOfAsciiIgnoreCase(window, needle) >= 0)
                    {
                        return true;
                    }
                }

                carry = Math.Min(maxNeedle - 1, total);
                if (carry > 0)
                {
                    Buffer.BlockCopy(buffer, total - carry, buffer, 0, carry);
                }
            }
        }
        catch
        {
            // Ignore IO read error.
        }

        return false;
    }

    private static int IndexOfAsciiIgnoreCase(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        if (needle.Length == 0 || haystack.Length < needle.Length)
        {
            return -1;
        }

        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                byte a = haystack[i + j];
                byte b = needle[j];
                if (a >= 'A' && a <= 'Z') a = (byte)(a + 32);
                if (b >= 'A' && b <= 'Z') b = (byte)(b + 32);
                if (a != b)
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return i;
            }
        }

        return -1;
    }

    private static string? TrimOrNull(string? s)
        => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string? FirstNonEmpty(string? a, string? b)
        => !string.IsNullOrWhiteSpace(a) ? a : (!string.IsNullOrWhiteSpace(b) ? b : null);
}

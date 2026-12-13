using System.Windows;
using System.Windows.Controls;
using BG3ModpackTools.App.Services;
using BG3ModpackTools.Core.Models;
using BG3ModpackTools.Core.Services;

namespace BG3ModpackTools.App.Helpers;

/// <summary>
/// Shared UI helper for Game/bin Verify damage banners, 1-click Vault recovery repair,
/// and unassigned active Game/bin loose-mod resolution across Profiles, Library, and Verify tabs.
/// </summary>
internal static class GameBinUiHelper
{
    public static void UpdateBanners(
        AppState state,
        Border? repairBanner,
        TextBlock? repairTitle,
        TextBlock? repairDesc,
        Button? repairButton,
        Border? unassignedBanner = null,
        TextBlock? unassignedTitle = null,
        TextBlock? unassignedDesc = null)
    {
        GameBinHealthReport health = GameBinModService.InspectHealth(state.Settings, state.Db);

        if (repairBanner is not null)
        {
            if (health.HasDamage)
            {
                string names = string.Join(", ", health.DamagedMods.Select(d => d.Mod.DisplayName));
                if (repairTitle is not null)
                {
                    repairTitle.Text = Loc.T("GameBin.RepairBanner.Title");
                }

                if (repairDesc is not null)
                {
                    repairDesc.Text = Loc.F("GameBin.RepairBanner.DescFormat", health.DamagedMods.Count, names);
                }

                if (repairButton is not null)
                {
                    repairButton.IsEnabled = health.DamagedMods.Any(d => d.CanRepairFromVault);
                }

                repairBanner.Visibility = Visibility.Visible;
            }
            else
            {
                repairBanner.Visibility = Visibility.Collapsed;
            }
        }

        if (unassignedBanner is not null)
        {
            if (health.HasUnassigned)
            {
                string names = string.Join(", ", health.UnassignedActiveGameMods.Select(m => m.DisplayName));
                if (unassignedTitle is not null)
                {
                    unassignedTitle.Text = Loc.T("GameBin.UnassignedBanner.Title");
                }

                if (unassignedDesc is not null)
                {
                    unassignedDesc.Text = Loc.F("GameBin.UnassignedBanner.DescFormat", health.UnassignedActiveGameMods.Count, names);
                }

                unassignedBanner.Visibility = Visibility.Visible;
            }
            else
            {
                unassignedBanner.Visibility = Visibility.Collapsed;
            }
        }
    }

    public static void RepairDamagedInteractive(AppState state, Window? owner)
    {
        if (!state.EnsureGameClosedBeforeFileOps(owner))
        {
            return;
        }

        GameBinHealthReport health = GameBinModService.InspectHealth(state.Settings, state.Db);
        if (!health.HasDamage)
        {
            return;
        }

        try
        {
            GameBinRepairResult res = GameBinModService.RepairDamagedGameBinMods(
                health.DamagedMods.Select(d => d.Mod),
                state.Settings,
                state.Db);

            ModLibraryService.ReconcileDiskState(state.Settings, state.Db);
            state.SaveLibraryAndCache();

            string namesSummary = res.RepairedModNames.Count > 0 ? string.Join(", ", res.RepairedModNames) : "-";
            state.Log(Loc.F("GameBin.Repair.Log", res.RepairedModCount, res.RepairedFileCount, res.PreservedConfigCount, namesSummary));
            state.NotifyStateChanged();

            string msg = Loc.F("GameBin.Repair.SuccessMsgFormat", res.RepairedModCount, res.RepairedFileCount, namesSummary, res.PreservedConfigCount);
            if (res.Warnings.Count > 0)
            {
                msg += "\n\n" + string.Join("\n", res.Warnings);
            }

            MessageBox.Show(
                owner,
                msg,
                Loc.T("GameBin.Repair.SuccessTitle"),
                MessageBoxButton.OK,
                res.Warnings.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(owner, ex.Message, Loc.T("GameBin.Repair.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public static void MoveUnassignedToVaultInteractive(AppState state, Window? owner)
    {
        if (!state.EnsureGameClosedBeforeFileOps(owner))
        {
            return;
        }

        GameBinHealthReport health = GameBinModService.InspectHealth(state.Settings, state.Db);
        if (!health.HasUnassigned)
        {
            return;
        }

        try
        {
            var names = new List<string>();
            foreach (ModEntry mod in health.UnassignedActiveGameMods)
            {
                ModLibraryService.MoveModToVault(mod, state.Settings, state.Db);
                names.Add(mod.DisplayName);
            }

            ModLibraryService.ReconcileDiskState(state.Settings, state.Db);
            state.SaveLibraryAndCache();
            state.Log(Loc.F("GameBin.Unassigned.MovedToVaultLog", names.Count, string.Join(", ", names)));
            state.NotifyStateChanged();
        }
        catch (Exception ex)
        {
            MessageBox.Show(owner, ex.Message, Loc.T("GameBin.Repair.ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public static void AddUnassignedToProfileInteractive(AppState state, Window? owner)
    {
        ModProfile? activeProfile = !string.IsNullOrWhiteSpace(state.Db.ActiveProfileId)
            ? state.Db.Profiles.FirstOrDefault(p => string.Equals(p.Id, state.Db.ActiveProfileId, StringComparison.OrdinalIgnoreCase))
            : null;
        if (activeProfile is null)
        {
            return;
        }

        GameBinHealthReport health = GameBinModService.InspectHealth(state.Settings, state.Db);
        if (!health.HasUnassigned)
        {
            return;
        }

        var names = new List<string>();
        foreach (ModEntry mod in health.UnassignedActiveGameMods)
        {
            ModLibraryService.InsertModIntoProfile(activeProfile, mod.Id, state.Db);
            names.Add(mod.DisplayName);
        }

        if (!string.IsNullOrWhiteSpace(activeProfile.LinkedOrderJsonPath))
        {
            ModLibraryService.LinkCompanionModsToOrderJson(state.Db, activeProfile.LinkedOrderJsonPath, activeProfile.ModIds);
        }

        ModLibraryService.ReconcileActiveProfileId(state.Settings, state.Db, preferredProfileId: activeProfile.Id);
        state.SaveLibraryAndCache();
        state.Log(Loc.F("GameBin.Unassigned.AddedToProfileLog", names.Count, activeProfile.Name, string.Join(", ", names)));
        state.NotifyStateChanged();
    }
}

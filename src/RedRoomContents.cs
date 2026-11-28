using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireHiddenRooms;

internal sealed class SecretBlitzMerchantRoom : MerchantRoom
{
    public override async Task EnterInternal(IRunState? runState, bool isRestoringRoomStackBase)
    {
        if (runState is null || isRestoringRoomStackBase)
            throw new InvalidOperationException("The hidden merchant must be entered from the map.");

        var inventories = runState.Players.Select(player => MerchantInventory.CreateForBlitzMerchant(player)).ToList();
        foreach (var inventory in inventories)
            inventory.BlitzChoicesRemaining = 3;
        var merchant = RunManager.Instance.MerchantSynchronizer;
        merchant.OnMerchantEntered(inventories);

        var background = runState.Act.GenerateBackgroundAssets(NCombatRoom.GenerateBackgroundRngForCurrentPoint(runState));
        await PreloadManager.LoadRoomBlitzMerchantAssets(background, merchant.GetLocalInventory().BlitzEntries);
        NRun.Instance?.SetCurrentRoom(NBlitzMerchantRoom.Create(runState.Players, background));
        await Hook.AfterRoomEntered(runState, this);
    }
}

internal sealed class SecretGoldTreasureRoom(int actIndex, Player player) : TreasureRoom(actIndex)
{
    private bool opened;

    private async Task<int> GrantGold()
    {
        if (opened)
            return 0;

        opened = true;
        const int gold = 600;
        await PlayerCmd.GainGold(gold, player);
        return gold;
    }

    [HarmonyPatch(typeof(TreasureRoom), nameof(DoNormalRewards))]
    private static class GoldChestReward
    {
        private static bool Prefix(TreasureRoom __instance, ref Task<int> __result)
        {
            if (__instance is not SecretGoldTreasureRoom chest)
                return true;

            // The native chest uses the returned amount to emit its coin explosion.
            __result = chest.GrantGold();
            return false;
        }
    }

    [HarmonyPatch(typeof(Hook), nameof(Hook.ShouldGenerateTreasure))]
    private static class IncludeChestRelic
    {
        private static void Postfix(IRunState runState, ref bool __result)
        {
            if (runState.CurrentRoom is SecretGoldTreasureRoom)
                __result = true;
        }
    }
}

[HarmonyPatch(typeof(ColorfulPhilosophers), "GenerateInitialOptions")]
internal static class RedPhilosopherOptions
{
    private static readonly Func<ColorfulPhilosophers, CardPoolModel, Task> OfferRewards =
        AccessTools.MethodDelegate<Func<ColorfulPhilosophers, CardPoolModel, Task>>(
            AccessTools.Method(typeof(ColorfulPhilosophers), "OfferRewards"));

    private static void Postfix(ColorfulPhilosophers __instance, ref IReadOnlyList<EventOption> __result)
    {
        if (__result.Count > 0 || SecretProgress.Current?.ActiveSite?.Layout != SecretLayout.ColorfulPhilosophers)
            return;

        // The forced event must also offer a color when a new profile only has the Ironclad unlocked.
        var pool = ModelDb.CardPool<SilentCardPool>();
        __result = [new EventOption(__instance, () => OfferRewards(__instance, pool),
            $"COLORFUL_PHILOSOPHERS.pages.INITIAL.options.{pool.EnergyColorName.ToUpperInvariant()}")];
    }
}

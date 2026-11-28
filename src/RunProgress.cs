using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization.Metadata;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using MegaCrit.Sts2.Core.Saves;

namespace SpireHiddenRooms;

internal sealed class SecretProgress
{
    private const long MapCheckpoint = 1L << 16;
    private static readonly ConditionalWeakTable<RunState, SecretProgress> Runs = new();
    private static readonly ConditionalWeakTable<SerializableRun, SecretProgress> Saves = new();
    private static readonly Action<RunManager> ClearScreens = AccessTools.MethodDelegate<Action<RunManager>>(
        AccessTools.Method(typeof(RunManager), "ClearScreens"));
    private static readonly Action<RunManager, bool> SetChangingRooms = AccessTools.MethodDelegate<Action<RunManager, bool>>(
        AccessTools.Method(typeof(RunManager), "SetIsChangingRooms"));

    public static SecretProgress For(RunState run) => Runs.GetOrCreateValue(run);
    public static SecretProgress? Current => RunManager.Instance.DebugOnlyGetState() is { } run && RoomPlacement.Supports(run)
        ? For(run) : null;

    private long Flags { get; set; }
    public SecretSite? ActiveSite { get; private set; }
    public AbstractRoom? ActiveRoom { get; private set; }
    public bool IsBusy { get; private set; }

    public bool ResumeOnMap
    {
        get => (Flags & MapCheckpoint) != 0;
        private set => Flags = value ? Flags | MapCheckpoint : Flags & ~MapCheckpoint;
    }

    public SecretStatus Get(int act, SecretRoomSlot slot) => (SecretStatus)((Flags >> Shift(act, slot)) & 3);

    public void Reveal(int act, SecretRoomSlot slot) => Set(act, slot, SecretStatus.Revealed);

    // Keep the original rooms and map checkpoint in their existing save bits.
    private static int Shift(int act, SecretRoomSlot slot) => slot switch
    {
        SecretRoomSlot.FirstHidden or SecretRoomSlot.Super => act * 4 + (int)slot * 2,
        SecretRoomSlot.Red => 29 + act * 2,
        _ => 17 + act * 4 + ((int)slot - 2) * 2
    };

    private void Set(int act, SecretRoomSlot slot, SecretStatus state)
    {
        int shift = Shift(act, slot);
        Flags = (Flags & ~(3L << shift)) | ((long)state << shift);
    }

    public async Task CommitThrow(RunState run, PotionModel potion, IReadOnlyList<SecretSite> hits)
    {
        IsBusy = true;
        try
        {
            potion.RemoveBeforeUse();
            foreach (var site in hits)
                Reveal(run.CurrentActIndex, site.Slot);
            ResumeOnMap = true;
            run.CurrentMapPointHistoryEntry?.GetEntry(potion.Owner.NetId).PotionUsed.Add(potion.Id);
            await SaveManager.Instance.SaveRun(null, saveProgress: false);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task Enter(RunState run, SecretSite site, Func<Task<bool>> animateSelection)
    {
        if (IsBusy || ActiveSite is not null || run.CurrentMapCoord != site.Anchor.Point.coord
            || Get(run.CurrentActIndex, site.Slot) != SecretStatus.Revealed)
            return;

        IsBusy = true;
        try
        {
            if (!await animateSelection())
                return;

            ResumeOnMap = true;
            // The last completed room and the consumed potion are saved before any new rewards are rolled.
            await SaveManager.Instance.SaveRun(null, saveProgress: false);
            ActiveRoom = site.Layout switch
            {
                SecretLayout.Treasure or SecretLayout.DoubleTreasure => new TreasureRoom(run.CurrentActIndex),
                SecretLayout.Rest or SecretLayout.OpenRest => new RestSiteRoom(),
                SecretLayout.Event => new EventRoom(run.Act.PullNextEvent(run)),
                SecretLayout.BlitzShop => new SecretBlitzMerchantRoom(),
                SecretLayout.GoldTreasure => new SecretGoldTreasureRoom(run.CurrentActIndex, run.Players[0]),
                SecretLayout.ColorfulPhilosophers => new EventRoom(ModelDb.Event<ColorfulPhilosophers>()),
                _ => throw new ArgumentOutOfRangeException(nameof(site))
            };
            ActiveSite = site;
            NMapScreen.Instance?.SetTravelEnabled(false);
            await ChangeRoom(run, ActiveRoom, recordVisit: true);
        }
        catch
        {
            ActiveSite = null;
            ActiveRoom = null;
            NMapScreen.Instance?.SetTravelEnabled(true);
            throw;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static async Task ChangeRoom(RunState run, AbstractRoom room, bool recordVisit)
    {
        var manager = RunManager.Instance;
        SetChangingRooms(manager, true);
        try
        {
            await manager.FadeOut();
            ClearScreens(manager);
            if (recordVisit)
            {
                run.CurrentMapPointHistoryEntry?.Rooms.Add(new MapPointRoomHistoryEntry
                {
                    RoomType = room.RoomType,
                    ModelId = room.ModelId
                });
            }
            await manager.EnterRoom(room);
            ActiveScreenContext.Instance.Update();
        }
        finally
        {
            SetChangingRooms(manager, false);
            await manager.FadeIn();
        }
    }

    private void Complete(RunState run)
    {
        if (ActiveSite is not { } site)
            return;
        Set(run.CurrentActIndex, site.Slot, SecretStatus.Visited);
        ActiveSite = null;
        ActiveRoom = null;
    }

    private async Task CompleteAndProceed(RunState run)
    {
        IsBusy = true;
        Complete(run);
        try
        {
            await ChangeRoom(run, new MapRoom(), recordVisit: false);
            await SaveManager.Instance.SaveRun(null);
        }
        finally
        {
            IsBusy = false;
            RunManager.Instance.Proceed();
        }
    }

    [HarmonyPatch(typeof(JsonSerializationUtility), nameof(JsonSerializationUtility.AlphabetizeProperties))]
    private static class SaveProperty
    {
        private static void Postfix(JsonTypeInfo info)
        {
            if (info.Type != typeof(SerializableRun))
                return;

            var property = info.CreateJsonPropertyInfo(typeof(long), "spire_hidden_rooms");
            property.Get = save => Saves.TryGetValue((SerializableRun)save, out var data) ? data.Flags : 0;
            property.Set = (save, value) => Saves.GetOrCreateValue((SerializableRun)save).Flags = (long)value!;
            property.ShouldSerialize = (_, value) => value is long flags && flags != 0;
            info.Properties.Add(property);
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.ToSave))]
    private static class Capture
    {
        private static void Postfix(SerializableRun __result)
        {
            if (Current is { } data)
                Saves.GetOrCreateValue(__result).Flags = data.Flags;
        }
    }

    [HarmonyPatch(typeof(RunState), nameof(RunState.FromSerializable))]
    private static class Restore
    {
        private static void Postfix(SerializableRun save, RunState __result)
        {
            if (Saves.TryGetValue(save, out var saved))
                For(__result).Flags = saved.Flags;
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.LoadIntoLatestMapCoord))]
    private static class RestoreCheckpoint
    {
        private static void Prefix(ref AbstractRoom? preFinishedRoom, out bool __state)
        {
            __state = Current?.ResumeOnMap == true && preFinishedRoom is null;
            if (__state)
                preFinishedRoom = new MapRoom();
        }

        private static void Postfix(ref Task __result, bool __state)
        {
            if (__state)
                __result = Reopen(__result);
        }

        private static async Task Reopen(Task loading)
        {
            await loading;
            RunManager.Instance.Proceed();
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.EnterMapCoord))]
    private static class MoveOn
    {
        private static bool Prefix(MapCoord coord, ref Task __result)
        {
            if (Current is not { } data || RunManager.Instance.DebugOnlyGetState() is not { } run)
                return true;
            if (data.IsBusy)
            {
                __result = Task.CompletedTask;
                return false;
            }
            if (!run.VisitedMapCoords.Contains(coord))
            {
                data.Complete(run);
                data.ResumeOnMap = false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.Proceed))]
    private static class CompleteSite
    {
        private static bool Prefix()
        {
            if (Current is not { ActiveSite: not null } data
                || RunManager.Instance.DebugOnlyGetState() is not { } run)
                return true;
            if (!data.IsBusy)
                TaskHelper.RunSafely(data.CompleteAndProceed(run));
            return false;
        }
    }

    [HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SaveRun), typeof(AbstractRoom), typeof(bool))]
    private static class DeferSaveDuringVisit
    {
        private static bool Prefix(ref Task __result)
        {
            if (Current?.ActiveSite is null)
                return true;
            __result = Task.CompletedTask;
            return false;
        }
    }

    [HarmonyPatch(typeof(Hook), nameof(Hook.ShouldDisableRemainingRestSiteOptions))]
    private static class KeepRestOptions
    {
        private static void Postfix(IRunState runState, ref bool __result)
        {
            if (runState is RunState run && For(run).ActiveSite?.Layout == SecretLayout.OpenRest)
                __result = false;
        }
    }

    [HarmonyPatch(typeof(NRestSiteRoom), nameof(NRestSiteRoom._Ready))]
    private static class AllowZeroRestOptions
    {
        private static void Postfix(NRestSiteRoom __instance)
        {
            if (Current?.ActiveSite?.Layout == SecretLayout.OpenRest ||
                (Current?.ActiveRoom is RestSiteRoom && __instance.Options.Count == 0))
                __instance.ProceedButton.Enable();
        }
    }

    [HarmonyPatch(typeof(TreasureRoomRelicSynchronizer), nameof(TreasureRoomRelicSynchronizer.BeginRelicPicking))]
    private static class FillSecondRelicSlot
    {
        // v0.114.0 stores the total rounds and the current round separately.
        private static readonly FieldInfo RoundCount = AccessTools.Field(typeof(TreasureRoomRelicSynchronizer), "_rounds")
            ?? AccessTools.Field(typeof(TreasureRoomRelicSynchronizer), "_roundsLeft");

        private static void Postfix(TreasureRoomRelicSynchronizer __instance, List<RelicModel>? ____currentRelics,
            RelicGrabBag ____sharedGrabBag, Rng ____rng)
        {
            if (Current?.ActiveSite?.Layout != SecretLayout.DoubleTreasure || ____currentRelics is not { Count: 1 }
                || RunManager.Instance.DebugOnlyGetState() is not { } run)
                return;
            var rarity = RelicFactory.RollRarity(____rng);
            ____currentRelics.Add(____sharedGrabBag.PullFromFront(rarity, run) ?? RelicFactory.FallbackRelic);
            RoundCount.SetValue(__instance, ____currentRelics.Count);
        }
    }
}

using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Nodes.Screens.Settings;

namespace SpireHiddenRooms;

internal static class SecretRoomSettings
{
    private const string ConfigPath = "user://SpireHiddenRooms.cfg";
    private const string Section = "map";
    private const string Key = "show_locations";
    private const string RowName = "SpireHiddenRoomsShowLocations";
    private const string ToggleMetadata = "spire_hidden_rooms_show_locations";
    private static bool? showLocations;

    public static bool ShowLocations => showLocations ??= Load();

    private static bool Load()
    {
        using var config = new ConfigFile();
        var result = config.Load(ConfigPath);
        if (result != Error.Ok)
        {
            if (result != Error.FileNotFound)
                GD.PushWarning($"[SpireHiddenRooms] Could not read {ConfigPath}: {result}");
            return false;
        }

        var value = config.GetValue(Section, Key, false);
        return value.VariantType == Variant.Type.Bool && value.AsBool();
    }

    private static void Save(NRunTimerTickbox toggle)
    {
        bool value = toggle.IsTicked;
        if (ShowLocations == value)
            return;

        using var config = new ConfigFile();
        config.SetValue(Section, Key, value);
        var result = config.Save(ConfigPath);
        if (result == Error.Ok)
        {
            showLocations = value;
            return;
        }

        toggle.IsTicked = ShowLocations;
        GD.PushWarning($"[SpireHiddenRooms] Could not write {ConfigPath}: {result}");
    }

    [HarmonyPatch(typeof(NSettingsPanel), nameof(NSettingsPanel._Ready))]
    private static class AddGeneralSettingsToggle
    {
        private static void Prefix(NSettingsPanel __instance)
        {
            if (__instance.Name != "GeneralSettings" || __instance.GetNodeOrNull<VBoxContainer>("VBoxContainer") is not { } content
                || content.GetNodeOrNull<Control>("ShowRunTimer") is not { } timerRow)
                return;

            var row = (Control)timerRow.Duplicate((int)(Node.DuplicateFlags.Scripts | Node.DuplicateFlags.UseInstantiation));
            row.Name = RowName;
            row.UniqueNameInOwner = false;
            if (row.FindChildren("*", owned: false).OfType<NRunTimerTickbox>().FirstOrDefault() is not { } toggle)
            {
                row.Free();
                return;
            }

            toggle.SetMeta(ToggleMetadata, true);
            foreach (var tip in row.FindChildren("*", owned: false).OfType<NRunTimerHoverTip>())
                tip.Free();
            if (toggle.GetNodeOrNull<Control>("%TickboxVisuals") is { Material: { } material } visuals)
                visuals.Material = (Material)material.Duplicate();

            toggle.VisibilityChanged += () =>
            {
                if (toggle.IsNodeReady() && toggle.IsVisibleInTree())
                    toggle.IsTicked = ShowLocations;
            };
            content.AddChild(row);
            content.MoveChild(row, timerRow.GetIndex() + 1);
        }
    }

    [HarmonyPatch(typeof(NSettingsScreen), "LocalizeLabels")]
    private static class LocalizeToggle
    {
        private static void Postfix(NSettingsScreen __instance)
        {
            var content = __instance.GetNodeOrNull<NSettingsPanel>("%GeneralSettings")?.Content;
            if (content?.GetNodeOrNull<Control>(RowName) is not { } row
                || row.GetNodeOrNull<RichTextLabel>("Label") is not { } label)
                return;

            (label.Text, row.TooltipText) = LocManager.Instance.Language switch
            {
                "zhs" => ("显示隐藏房位置", "在地图上标出普通、超级和红色隐藏房。投药揭示后才可进入。"),
                "zht" => ("顯示隱藏房位置", "在地圖上標出普通、超級和紅色隱藏房。投藥揭示後才可進入。"),
                _ => ("Show secret room locations", "Marks Secret Rooms, Super Secret Rooms, and Red Secret Rooms. Reveal them with a potion before entering.")
            };
            if (row.FindChildren("*", owned: false).OfType<NRunTimerTickbox>().FirstOrDefault() is { } toggle)
                toggle.TooltipText = row.TooltipText;
        }
    }

    [HarmonyPatch(typeof(NRunTimerTickbox), nameof(NRunTimerTickbox.SetFromSettings))]
    private static class LoadSecretRoomToggle
    {
        private static bool Prefix(NRunTimerTickbox __instance)
        {
            if (!__instance.HasMeta(ToggleMetadata))
                return true;
            __instance.IsTicked = ShowLocations;
            return false;
        }
    }

    [HarmonyPatch]
    private static class SaveSecretRoomToggle
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(NRunTimerTickbox), "OnTick");
            yield return AccessTools.Method(typeof(NRunTimerTickbox), "OnUntick");
        }

        private static bool Prefix(NRunTimerTickbox __instance)
        {
            if (!__instance.HasMeta(ToggleMetadata))
                return true;
            Save(__instance);
            return false;
        }
    }
}

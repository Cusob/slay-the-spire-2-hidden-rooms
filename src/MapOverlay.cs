using System.Reflection;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Potions;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Nodes.Vfx;
using MegaCrit.Sts2.Core.Runs;

namespace SpireHiddenRooms;

internal sealed class MapOverlay
{
    private static readonly ConditionalWeakTable<NMapScreen, MapOverlay> Overlays = new();
    private static readonly Color HiddenColor = new("e0bc76");
    private static readonly Color SuperColor = new("b8a7f5");
    private static readonly Color RedColor = new("ff7777");
    private const float FlightSeconds = 0.42f;
    private const float PotionSize = 60f;
    private const float MaximumArcHeight = 145f;
    private const float SelectionSeconds = 0.3f;

    private readonly NMapScreen map;
    private readonly RunState run;
    private readonly SecretProgress progress;
    private readonly NClickableControl[] topBarControls;
    private readonly NPotionContainer? potionBelt;
    private readonly Control canvas = new() { MouseFilter = Control.MouseFilterEnum.Ignore };
    private readonly Control effects = new() { Name = "SpireHiddenRoomsPotionEffects", MouseFilter = Control.MouseFilterEnum.Ignore };
    private readonly Label message = new() { MouseFilter = Control.MouseFilterEnum.Ignore, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Control legend;
    private readonly NMapPoint? rightRedMarker;
    private readonly Dictionary<NMapPoint, RoomMarker> markers = new();
    private readonly int act;
    private readonly string language = LocManager.Instance.Language;
    private PotionModel? aimedPotion;
    private Vector2 throwOrigin;
    private Vector2 blastCenter;
    private float blastProgress;
    private SecretSite[]? pendingReveals;
    private bool blockRelease;
    private bool legendHiddenForRed;
    private NMapCircleVfx? entryCircle;
    private Tween? throwTween;
    private Tween? messageTimer;

    private MapOverlay(NMapScreen map, RunState run, SecretSite[] sites)
    {
        this.map = map;
        this.run = run;
        act = run.CurrentActIndex;
        progress = SecretProgress.For(run);
        legend = map.GetNode<Control>("%MapLegend");
        var topBar = NRun.Instance?.GlobalUi.TopBar;
        potionBelt = topBar?.PotionContainer;
        topBarControls = topBar?.FindChildren("*", owned: false).OfType<NClickableControl>()
            .Where(control => potionBelt?.IsAncestorOf(control) != true).ToArray() ?? [];
        var points = map.GetNode<Control>("TheMap/Points");
        points.AddChild(canvas);
        canvas.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        map.AddChild(effects);
        effects.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        effects.Draw += Draw;

        map.AddChild(message);
        message.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.CenterTop);
        message.OffsetLeft = -430;
        message.OffsetRight = 430;
        message.OffsetTop = 108;
        message.OffsetBottom = 144;
        message.AddThemeColorOverride("font_color", new Color("fff0c9"));
        message.AddThemeColorOverride("font_outline_color", new Color("21191b"));
        message.AddThemeConstantOverride("outline_size", 9);
        message.AddThemeFontSizeOverride("font_size", 24);
        if (FontManager.GetSubstituteFont(language, FontType.Regular) is { } font)
            message.AddThemeFontOverride("font", font);
        message.Hide();

        foreach (var site in sites)
        {
            var pointType = site.Layout switch
            {
                SecretLayout.Treasure or SecretLayout.DoubleTreasure or SecretLayout.GoldTreasure => MapPointType.Treasure,
                SecretLayout.Rest or SecretLayout.OpenRest => MapPointType.RestSite,
                SecretLayout.BlitzShop => MapPointType.Shop,
                _ => MapPointType.Unknown
            };
            var path = new Control { MouseFilter = Control.MouseFilterEnum.Ignore };
            canvas.AddChild(path);
            foreach (var dot in NMapScreen.CreatePath(Vector2.Zero, site.Offset, path, Colors.White))
                dot.MouseFilter = Control.MouseFilterEnum.Ignore;

            // Give the marker native visuals and input, without adding a point to the run's route graph.
            var anchor = site.Anchor.Point.coord;
            var visualPoint = new MapPoint(anchor.col, anchor.row) { PointType = MapPointType.Unknown };
            var marker = NNormalMapPoint.Create(visualPoint, map, run);
            canvas.AddChild(marker);
            if (site.Anchor.GetNodeOrNull<Control>("%IconContainer") is { } anchorArt)
                marker.SetAngle(anchorArt.RotationDegrees);
            marker.VoteContainer.Hide();
            markers.Add(marker, new RoomMarker(site, marker.GetNode<TextureRect>("%Icon"), path, pointType));
            if (site.Slot == SecretRoomSlot.Red && site.Offset.X > 0)
                rightRedMarker = marker;
        }
        Refresh();
    }

    private sealed record RoomMarker(SecretSite Site, TextureRect Icon, Control Path, MapPointType RevealedType);

    private static Color Tint(SecretSite site) => site.Slot switch
    {
        SecretRoomSlot.Super => SuperColor,
        SecretRoomSlot.Red => RedColor,
        _ => HiddenColor
    };

    private string Loc(string english, string simplified, string traditional) => language switch
    {
        "zhs" => simplified,
        "zht" => traditional,
        _ => english
    };

    private bool CanUseMap => map.IsOpen && map.IsTravelEnabled && ActiveScreenContext.Instance.IsCurrent(map)
        && !map.IsTraveling && !progress.IsBusy
        && progress.ActiveSite is null && !RunManager.Instance.IsChangingRooms && !CombatManager.Instance.IsInProgress;

    private bool CanThrow(PotionModel? potion) => CanUseMap && markers.Count > 0 && pendingReveals is null
        && potion is FirePotion or ExplosiveAmpoule or FoulPotion or PotionShapedRock
            or PoisonPotion or PotionOfDoom or PowderedDemise
        && potion.Owner.RunState == run && potion.Owner.CanUseOrRemovePotions && !RunManager.Instance.IsPotionUseLocked
        && !potion.IsQueued && !potion.HasBeenRemovedFromState && potion.Owner.PotionSlots.Contains(potion);

    private bool CanVisit(SecretSite site) => CanUseMap && aimedPotion is null && pendingReveals is null
        && progress.Get(act, site.Slot) == SecretStatus.Revealed && run.CurrentMapCoord == site.Anchor.Point.coord;

    private async Task VisitRoom(NMapPoint point, SecretSite site)
    {
        try
        {
            await progress.Enter(run, site, () => PlayEntryCircle(point, site.Slot));
        }
        finally
        {
            RemoveEntryCircle();
        }
    }

    private async Task<bool> PlayEntryCircle(NMapPoint point, SecretRoomSlot slot)
    {
        if (NMapCircleVfx.Create(run, point.Point.coord, playAnim: true) is { } circle)
        {
            entryCircle = circle;
            point.AddChildSafely(circle);
            circle.Position += point.PivotOffset;
            point.MoveChildSafely(circle, point.VoteContainer.GetIndex());
            if (slot == SecretRoomSlot.Red)
                TintRedCircle(circle);
            await Cmd.Wait(SelectionSeconds, ignoreCombatEnd: true);
            if (!ReferenceEquals(entryCircle, circle))
                return false;
        }

        return ReferenceEquals(Current, this) && map.IsOpen && ActiveScreenContext.Instance.IsCurrent(map);
    }

    private static void TintRedCircle(NMapCircleVfx circle)
    {
        // Keep the native brush and its fade, but change the ink for the dark map margin.
        var brush = circle.GetNode<TextureRect>("TextureRect");
        circle.Modulate = new Color(Colors.White, circle.Modulate.A);
        brush.Modulate = new Color(Colors.White, brush.Modulate.A);
        brush.SelfModulate = new Color(RedColor, brush.SelfModulate.A);
    }

    private void RemoveEntryCircle()
    {
        if (entryCircle is { } circle && GodotObject.IsInstanceValid(circle))
            circle.QueueFree();
        entryCircle = null;
    }

    private void Aim(PotionModel potion, NPotionHolder holder)
    {
        aimedPotion = potion;
        throwOrigin = holder.GetGlobalTransformWithCanvas() * (holder.Size / 2);
        ShowMessage(Loc("Click the map to throw. Right-click or Esc to cancel.",
            "点击地图投掷。右键或 Esc 取消。", "點擊地圖投擲。右鍵或 Esc 取消。"), sticky: true);
        Refresh();
    }

    private void Close()
    {
        blockRelease = false;
        aimedPotion = null;
        messageTimer?.Kill();
        message.Hide();
        effects.QueueRedraw();
    }

    private bool HandleInput(InputEvent input)
    {
        if (blockRelease && input is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: false })
        {
            blockRelease = false;
            map.GetViewport().SetInputAsHandled();
            return false;
        }
        if (aimedPotion is not { } potion || !CanThrow(potion))
            return true;

        if (input is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape }
            || input is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Right })
        {
            Close();
            map.GetViewport().SetInputAsHandled();
            return false;
        }

        if (input is not InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left } click
            || !IsThrowTarget(click.Position))
            return true;

        blockRelease = true;
        aimedPotion = null;
        map.GetViewport().SetInputAsHandled();
        Throw(potion, canvas.GetGlobalTransformWithCanvas().AffineInverse() * click.Position);
        return false;
    }

    private bool IsThrowTarget(Vector2 position) => map.GetViewportRect().HasPoint(position) && Contains(map, position)
        && !topBarControls.Any(control => BlocksThrow(control, position))
        && potionBelt?.Holders.Any(holder => BlocksThrow(holder, position)) != true;

    private static bool BlocksThrow(Control control, Vector2 position) => GodotObject.IsInstanceValid(control)
        && control.IsVisibleInTree() && control.MouseFilter != Control.MouseFilterEnum.Ignore && Contains(control, position);

    private static bool Contains(Control control, Vector2 viewportPosition) => new Rect2(Vector2.Zero, control.Size)
        .HasPoint(control.GetGlobalTransformWithCanvas().AffineInverse() * viewportPosition);

    private static bool BlastTouchesIcon(TextureRect icon, Transform2D viewportToMap, Vector2 target)
    {
        var iconToMap = viewportToMap * icon.GetGlobalTransformWithCanvas();
        var center = iconToMap * (icon.Size / 2);
        var mapSize = icon.Size * iconToMap.Scale.Abs();
        // Undiscovered nodes use the round question-mark icon, even when the location preview is off.
        float reach = RoomPlacement.BlastRadius + Mathf.Min(mapSize.X, mapSize.Y) / 2;
        return center.DistanceSquaredTo(target) <= reach * reach;
    }

    private void Throw(PotionModel potion, Vector2 target)
    {
        throwTween?.Kill();
        blastCenter = target;
        blastProgress = 0;
        message.Hide();
        var viewportToMap = canvas.GetGlobalTransformWithCanvas().AffineInverse();
        var hits = markers.Values.Where(marker => progress.Get(act, marker.Site.Slot) == SecretStatus.Hidden
            && BlastTouchesIcon(marker.Icon, viewportToMap, target)).Select(marker => marker.Site).ToArray();
        pendingReveals = hits;

        var image = potion.Image;
        var projectile = new Sprite2D
        {
            Name = "SpireHiddenRoomsThrownPotion",
            Texture = image,
            Scale = Vector2.One * (PotionSize / Mathf.Max(image.GetWidth(), image.GetHeight())),
            ZIndex = 4
        };
        effects.AddChild(projectile);
        PositionProjectile(projectile, target, 0f);
        TaskHelper.RunSafely(progress.CommitThrow(run, potion, hits));

        throwTween = effects.CreateTween();
        throwTween.TweenMethod(Callable.From<float>(time => PositionProjectile(projectile, target, time)), 0f, 1f, FlightSeconds);
        throwTween.TweenCallback(Callable.From(() =>
        {
            projectile.Hide();
            projectile.QueueFree();
            pendingReveals = null;
            Refresh();
            if (map.IsOpen)
                ShowMessage(hits.Length > 0
                    ? Loc("Secret room revealed", "发现隐藏房", "發現隱藏房")
                    : Loc("No secret room in range", "范围内没有隐藏房", "範圍內沒有隱藏房"));
        }));
        throwTween.TweenMethod(Callable.From<float>(value =>
        {
            blastProgress = value;
            effects.QueueRedraw();
        }), 0.001f, 1f, 0.7);
    }

    private void PositionProjectile(Sprite2D projectile, Vector2 target, float time)
    {
        // Compute the arc in viewport space and resolve the landing point again as the map scrolls.
        var effectsTransform = effects.GetGlobalTransformWithCanvas();
        var projectedPosition = throwOrigin.Lerp(canvas.GetGlobalTransformWithCanvas() * target, time);
        float spriteRadius = projectile.Texture.GetSize().Length() * projectile.Scale.X * effectsTransform.Scale.Y / 2;
        float headroom = Mathf.Max(0, projectedPosition.Y - map.GetViewportRect().Position.Y - spriteRadius);
        float lift = Mathf.Sin(Mathf.Pi * time) * Mathf.Min(MaximumArcHeight, headroom);
        projectile.Position = effectsTransform.AffineInverse() * (projectedPosition + Vector2.Up * lift);
        projectile.Rotation = time * Mathf.Tau;
    }

    private void ShowMessage(string text, bool sticky = false)
    {
        messageTimer?.Kill();
        message.Text = text;
        message.Show();
        if (sticky)
            return;
        messageTimer = message.CreateTween();
        messageTimer.TweenInterval(2.2);
        messageTimer.TweenCallback(Callable.From(message.Hide));
    }

    private void Refresh()
    {
        if (aimedPotion is not null && !CanThrow(aimedPotion))
            Close();

        foreach (var (point, marker) in markers)
        {
            var site = marker.Site;
            var status = pendingReveals?.Contains(site) == true ? SecretStatus.Hidden : progress.Get(act, site.Slot);
            bool preview = status == SecretStatus.Hidden && SecretRoomSettings.ShowLocations;
            point.Position = site.Position - point.PivotOffset;
            marker.Path.Position = RoomPlacement.Center(site.Anchor);
            point.Visible = status != SecretStatus.Hidden || preview;
            marker.Path.Visible = point.Visible;
            // Use the map's travel state for animation. CanVisit also checks transient input locks.
            var state = status switch
            {
                SecretStatus.Visited => MapPointState.Traveled,
                SecretStatus.Revealed when map.IsTravelEnabled && run.CurrentMapCoord == site.Anchor.Point.coord
                    => MapPointState.Travelable,
                _ => MapPointState.Untravelable
            };
            var type = status == SecretStatus.Hidden ? MapPointType.Unknown : marker.RevealedType;
            // Unassigned uses the same question-mark art without looking up the anchor's room history.
            if (state == MapPointState.Traveled && type == MapPointType.Unknown)
                type = MapPointType.Unassigned;

            bool typeChanged = point.Point.PointType != type;
            point.Point.PointType = type;
            if (point.State != state)
            {
                point.State = state;
                if (state == MapPointState.Traveled)
                {
                    point.GetNode<Control>("%IconContainer").Scale = Vector2.One;
                    if (site.Slot == SecretRoomSlot.Red && point.GetChildren().OfType<NMapCircleVfx>().FirstOrDefault() is { } circle)
                        TintRedCircle(circle);
                }
            }
            else if (typeChanged)
                point.RefreshVisualsInstantly();

            bool enabled = state == MapPointState.Travelable;
            if (point.IsEnabled != enabled)
                point.SetEnabled(enabled);

            marker.Icon.Modulate = Tint(site);
            marker.Path.Modulate = site.Slot == SecretRoomSlot.Red
                ? RedColor
                : status == SecretStatus.Visited ? run.Act.MapTraveledColor : run.Act.MapUntraveledColor;
        }
        RefreshLegend();
        effects.QueueRedraw();
    }

    private void RefreshLegend()
    {
        // Leave the legend alone until the right-side room is visible.
        if (map.IsOpen && rightRedMarker is { Visible: true } marker
            && marker.GetGlobalRect().Grow(24).Intersects(legend.GetGlobalRect()))
        {
            if (legend.Visible)
            {
                legend.Hide();
                legendHiddenForRed = true;
            }
        }
        else
            RestoreLegend();
    }

    private void RestoreLegend()
    {
        if (!legendHiddenForRed)
            return;

        legendHiddenForRed = false;
        legend.Show();
    }

    private void Draw()
    {
        if (aimedPotion is null && blastProgress is not (> 0 and < 1))
            return;

        var viewportToEffects = effects.GetGlobalTransformWithCanvas().AffineInverse();
        var mapToEffects = viewportToEffects * canvas.GetGlobalTransformWithCanvas();
        float radius = RoomPlacement.BlastRadius * mapToEffects.Scale.X;
        if (aimedPotion is not null)
        {
            var mouse = map.GetViewport().GetMousePosition();
            if (IsThrowTarget(mouse))
            {
                var cursor = viewportToEffects * mouse;
                effects.DrawCircle(cursor, radius, new Color("ffd88d29"), antialiased: true);
                effects.DrawArc(cursor, radius, 0, Mathf.Tau, 64, new Color("ffd88dcc"), 2f, true);
            }
        }
        if (blastProgress is > 0 and < 1)
        {
            float intensity = 1 - blastProgress;
            float expandingRadius = Mathf.Lerp(10f, radius, Mathf.Min(1, blastProgress * 3));
            var center = mapToEffects * blastCenter;
            effects.DrawCircle(center, radius, new Color(1f, 0.58f, 0.22f, intensity * 0.25f), antialiased: true);
            effects.DrawArc(center, expandingRadius, 0, Mathf.Tau, 64, new Color(1f, 0.76f, 0.4f, intensity), 5f, true);
            effects.DrawArc(center, radius, 0, Mathf.Tau, 64, new Color(1f, 0.86f, 0.56f, intensity), 2f, true);
        }
    }

    private static MapOverlay? Current => NMapScreen.Instance is { } map && Overlays.TryGetValue(map, out var overlay) ? overlay : null;

    [HarmonyPatch(typeof(NMapScreen), nameof(NMapScreen.SetMap))]
    private static class MapChanged
    {
        private static void Prefix(NMapScreen __instance)
        {
            if (!Overlays.TryGetValue(__instance, out var old))
                return;
            old.RemoveEntryCircle();
            old.RestoreLegend();
            old.canvas.QueueFree();
            old.effects.QueueFree();
            old.message.QueueFree();
            Overlays.Remove(__instance);
        }

        private static void Postfix(NMapScreen __instance, ActMap map, ulong seed, RunState ____runState,
            Dictionary<MapCoord, NMapPoint> ____mapPointDictionary)
        {
            if (!RoomPlacement.Supports(____runState))
                return;
            var points = __instance.GetNode<Control>("TheMap/Points");
            var background = __instance.GetNode<Control>("%MapBg");
            var paper = background.GetNode<TextureRect>("MapMid");
            // The aspect-fitted paper fills the background's width after the first layout pass.
            var texture = ____runState.Act.MapMidBg;
            float width = Mathf.Min(background.Size.X, paper.CustomMinimumSize.Y * texture.GetWidth() / texture.GetHeight());
            var backgroundToMap = points.GetGlobalTransformWithCanvas().AffineInverse() * background.GetGlobalTransformWithCanvas();
            float paperLeft = (backgroundToMap * new Vector2((background.Size.X - width) / 2, 0)).X;
            float paperRight = (backgroundToMap * new Vector2((background.Size.X + width) / 2, 0)).X;
            var sites = RoomPlacement.Generate(map, ____mapPointDictionary, (paperLeft, paperRight), seed, ____runState.CurrentActIndex);
            if (sites.Length > 0)
                Overlays.Add(__instance, new MapOverlay(__instance, ____runState, sites));
        }
    }

    [HarmonyPatch(typeof(NMapScreen), nameof(NMapScreen._Process))]
    private static class AnimateMap
    {
        private static void Postfix(NMapScreen __instance)
        {
            if (__instance.IsOpen && Overlays.TryGetValue(__instance, out var overlay))
                overlay.Refresh();
        }
    }

    [HarmonyPatch(typeof(NMapScreen), nameof(NMapScreen.Close))]
    private static class CloseMap
    {
        private static void Postfix(NMapScreen __instance)
        {
            if (Overlays.TryGetValue(__instance, out var overlay))
            {
                overlay.Close();
                overlay.RemoveEntryCircle();
                overlay.RestoreLegend();
            }
        }
    }

    [HarmonyPatch(typeof(NMapScreen), nameof(NMapScreen._Input))]
    private static class MapInput
    {
        private static bool Prefix(NMapScreen __instance, InputEvent inputEvent) =>
            !Overlays.TryGetValue(__instance, out var overlay) || overlay.HandleInput(inputEvent);
    }

    [HarmonyPatch(typeof(NMapScreen), nameof(NMapScreen.OnMapPointSelectedLocally))]
    private static class PreventTravelWhileThrowing
    {
        private static bool Prefix(NMapScreen __instance, NMapPoint point)
        {
            if (!Overlays.TryGetValue(__instance, out var overlay))
                return true;

            if (overlay.markers.TryGetValue(point, out var room))
            {
                if (overlay.CanVisit(room.Site))
                    TaskHelper.RunSafely(overlay.VisitRoom(point, room.Site));
                return false;
            }

            return overlay.aimedPotion is null && overlay.pendingReveals is null && !overlay.progress.IsBusy;
        }
    }

    [HarmonyPatch(typeof(NMapPoint), "OnFocus")]
    private static class SkipAnchorHistoryTooltip
    {
        private static bool Prefix(NMapPoint __instance) => __instance.State != MapPointState.Traveled
            || Current?.markers.ContainsKey(__instance) != true;
    }

    [HarmonyPatch]
    private static class EnableMapThrow
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(NPotionPopup), nameof(NPotionPopup._Ready));
            yield return AccessTools.Method(typeof(NPotionPopup), "RefreshButtons");
        }

        private static void Postfix(NPotionHolder ____holder, NPotionPopupButton ____useButton)
        {
            if (Current?.CanThrow(____holder.Potion?.Model) != true)
                return;
            ____useButton.SetLocKey("POTION_POPUP.throw");
            ____useButton.Enable();
        }
    }

    [HarmonyPatch(typeof(NPotionPopup), "OnUseButtonPressed")]
    private static class StartMapThrow
    {
        private static bool Prefix(NPotionPopup __instance, NPotionHolder ____holder)
        {
            if (Current is not { } overlay || ____holder.Potion?.Model is not { } potion || !overlay.CanThrow(potion))
                return true;
            overlay.Aim(potion, ____holder);
            __instance.Remove();
            return false;
        }
    }
}

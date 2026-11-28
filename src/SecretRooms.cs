using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;

namespace SpireHiddenRooms;

[ModInitializer(nameof(Initialize))]
public static class SecretRoomsMod
{
    public static void Initialize()
    {
        var harmony = new Harmony("spire.hidden-rooms");
        try
        {
            harmony.PatchAll(typeof(SecretRoomsMod).Assembly);
            GD.Print("[SpireHiddenRooms] Loaded");
        }
        catch
        {
            harmony.UnpatchAll(harmony.Id);
            throw;
        }
    }
}

internal enum SecretRoomSlot { FirstHidden, Super, SecondHidden, ThirdHidden, Red }
internal enum SecretLayout { Treasure, Event, Rest, DoubleTreasure, OpenRest, BlitzShop, GoldTreasure, ColorfulPhilosophers }
internal enum SecretStatus { Hidden, Revealed, Visited }

internal sealed record SecretSite(SecretRoomSlot Slot, NMapPoint Anchor, Vector2 Offset, SecretLayout Layout)
{
    public Vector2 Position => RoomPlacement.Center(Anchor) + Offset;
}

internal static class RoomPlacement
{
    public const float BlastRadius = 102f;
    private const float MinimumRoomSeparation = 94f;

    public static bool Supports(RunState run) => run.GameMode != GameMode.Blitz
        && run.Players.Count == 1 && RunManager.Instance.NetService.Type == NetGameType.Singleplayer;

    public static Vector2 Center(NMapPoint point) => point.Position + point.PivotOffset;

    public static Rect2 MapBounds(IEnumerable<NMapPoint> points)
    {
        var centers = points.Select(Center).ToArray();
        var minimum = new Vector2(centers.Min(point => point.X), centers.Min(point => point.Y));
        var maximum = new Vector2(centers.Max(point => point.X), centers.Max(point => point.Y));
        return new Rect2(minimum, maximum - minimum);
    }

    public static SecretSite[] Generate(ActMap map, Dictionary<MapCoord, NMapPoint> nodes,
        (float Left, float Right) paperEdges, ulong seed, int act)
    {
        var originals = map.GetAllMapPoints().Select(point => nodes[point.coord]).ToArray();
        if (originals.Length == 0)
            return [];
        var centers = nodes.Values.Select(Center).ToArray();
        var connections = nodes.Values.SelectMany(node => node.Point.Children
            .Where(child => nodes.ContainsKey(child.coord))
            .Select(child => (Start: Center(node), End: Center(nodes[child.coord])))).ToArray();
        var rng = new Rng(seed, $"SpireHiddenRooms.Placement.1.{act}");
        var hidden = Candidates(3);
        var super = Candidates(2);
        float padding = ArtworkPadding(originals[0]);
        var bounds = MapBounds(nodes.Values).Grow(-padding);

        // Reuse the two original rooms where the map boundaries allow it, so older saves retain their discoveries.
        var firstHidden = hidden.FirstOrDefault(first => super.Any(second => WasLegacyPair(first, second)));
        var firstSuper = firstHidden.Anchor is null ? super.FirstOrDefault()
            : super.First(second => WasLegacyPair(firstHidden, second));
        if (firstHidden.Anchor is null)
            firstHidden = hidden.FirstOrDefault();

        var sites = new List<SecretSite>(5);
        AddSite(SecretRoomSlot.FirstHidden, hidden, firstHidden);
        AddSite(SecretRoomSlot.Super, super, firstSuper);
        AddSite(SecretRoomSlot.SecondHidden, hidden);
        AddSite(SecretRoomSlot.ThirdHidden, hidden);
        AddRedSite();
        return [.. sites];

        List<Candidate> Candidates(int degree)
        {
            var options = originals.Where(node => node.Point.parents.Count + node.Point.Children.Count == degree)
                .OrderBy(node => node.Point.coord.row).ThenBy(node => node.Point.coord.col)
                .SelectMany(node => Offsets(map).Select(offset => new Candidate(node, offset)))
                .Where(candidate => {
                    var destination = candidate.Position;
                    return centers.All(center => center.DistanceSquaredTo(destination) >= 78 * 78)
                        && connections.All(edge => Geometry2D.GetClosestPointToSegment(destination, edge.Start, edge.End)
                            .DistanceSquaredTo(destination) >= 35 * 35);
                }).ToList();
            for (int i = options.Count - 1; i > 0; i--)
            {
                int j = rng.NextInt(i + 1);
                (options[i], options[j]) = (options[j], options[i]);
            }
            return options;
        }

        void AddSite(SecretRoomSlot slot, IEnumerable<Candidate> candidates, Candidate preferred = default)
        {
            var candidate = candidates.Where(item => bounds.HasPoint(item.Position) && sites.All(site =>
                    site.Position.DistanceSquaredTo(item.Position) >= MinimumRoomSeparation * MinimumRoomSeparation))
                .OrderByDescending(item => item == preferred)
                .ThenByDescending(item => preferred.Anchor is not null && item.Anchor == preferred.Anchor)
                .ThenBy(item => sites.Any(site => site.Anchor == item.Anchor))
                .FirstOrDefault();
            if (candidate.Anchor is null)
                return;

            AddRoom(slot, candidate);
        }

        void AddRedSite()
        {
            var sideRng = new Rng(seed, $"SpireHiddenRooms.RedSide.1.{act}");
            bool right = sideRng.NextInt(2) == 1;
            int edgeColumn = right ? originals.Max(node => node.Point.coord.col) : originals.Min(node => node.Point.coord.col);
            var edge = originals.Where(node => node.Point.coord.col == edgeColumn)
                .OrderBy(node => node.Point.coord.row).ToArray();
            var redRng = new Rng(seed, $"SpireHiddenRooms.RedPlacement.1.{act}");
            var anchor = edge[redRng.NextInt(edge.Length)];
            float redX = right ? paperEdges.Right + padding : paperEdges.Left - padding;
            AddRoom(SecretRoomSlot.Red, new Candidate(anchor, new Vector2(redX - Center(anchor).X, 0)));
        }

        void AddRoom(SecretRoomSlot slot, Candidate candidate)
        {
            var layoutKey = slot == SecretRoomSlot.FirstHidden ? "Hidden" : slot.ToString();
            var layoutRng = new Rng(seed, $"SpireHiddenRooms.Layout.1.{act}.{layoutKey}");
            sites.Add(new SecretSite(slot, candidate.Anchor, candidate.Offset, RollLayout(layoutRng.NextInt(100), slot)));
        }
    }

    internal static SecretLayout RollLayout(int roll, SecretRoomSlot slot) => (slot, roll) switch
    {
        (SecretRoomSlot.Red, < 20) => SecretLayout.DoubleTreasure,
        (SecretRoomSlot.Red, < 40) => SecretLayout.OpenRest,
        (SecretRoomSlot.Red, < 60) => SecretLayout.BlitzShop,
        (SecretRoomSlot.Red, < 80) => SecretLayout.GoldTreasure,
        (SecretRoomSlot.Red, _) => SecretLayout.ColorfulPhilosophers,
        (SecretRoomSlot.Super, < 20) => SecretLayout.Treasure,
        (SecretRoomSlot.Super, < 40) => SecretLayout.Event,
        (SecretRoomSlot.Super, < 60) => SecretLayout.Rest,
        (SecretRoomSlot.Super, < 80) => SecretLayout.DoubleTreasure,
        (SecretRoomSlot.Super, _) => SecretLayout.OpenRest,
        (_, < 15) => SecretLayout.Treasure,
        (_, < 65) => SecretLayout.Event,
        (_, < 90) => SecretLayout.Rest,
        (_, < 95) => SecretLayout.DoubleTreasure,
        _ => SecretLayout.OpenRest
    };

    internal static float ArtworkPadding(NMapPoint normalPoint)
    {
        var icon = normalPoint.GetNode<TextureRect>("%Icon");
        var outline = normalPoint.GetNode<TextureRect>("%Outline");
        var scale = normalPoint.Scale.Abs();
        // The half-diagonal covers the native artwork at any of the map's rotation angles.
        return Mathf.Max((icon.Size * scale).Length(), (outline.Size * scale).Length()) / 2;
    }

    private readonly record struct Candidate(NMapPoint Anchor, Vector2 Offset)
    {
        public Vector2 Position => Center(Anchor) + Offset;
    }

    private static bool WasLegacyPair(Candidate first, Candidate second) =>
        first.Position.DistanceSquaredTo(second.Position) > 136f * 136f;

    private static IEnumerable<Vector2> Offsets(ActMap map)
    {
        float spacing = 1050f / map.GetColumnCount();
        // Start with lateral openings. Vertical offsets cover tightly packed rows and preserve a clear clickable area.
        return new[] { -1f, 1f }.SelectMany(side => new[] {
            new Vector2(side * spacing, 0), new Vector2(side * spacing * 0.66f, 0),
            new Vector2(side * spacing * 0.72f, -65), new Vector2(side * spacing * 0.72f, 65),
            new Vector2(side * spacing, -47), new Vector2(side * spacing, 47)
        });
    }
}

using System.Numerics;
using Dalamud.Game;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;

namespace GearMender;

internal record Mender(uint Npc, string Name, uint Territory, uint Map, Vector3 Position, bool Approximate = false);
internal record RepairRoute(Mender Mender, uint Aetheryte, byte SubIndex, uint Gil, string Name, float Score);

internal sealed unsafe class RepairCatalog
{
    private readonly Dictionary<uint, string> menders = new();
    private readonly List<Mender> positions = new();
    private readonly Dictionary<uint, List<(uint Territory, uint Map, Vector3 Position, string Name)>> crystals = new();
    public int LocationCount => positions.Count;
    public RepairCatalog()
    {
        foreach (var npc in Plugin.Data.GetExcelSheet<ENpcResident>(ClientLanguage.English))
        {
            var name = npc.Singular.ExtractText();
            var title = npc.Title.ExtractText();
            if (IsMender(name) || IsMender(title)) menders[npc.RowId] = name;
        }
        foreach (var row in Plugin.Data.GetExcelSheet<Level>())
        {
            if (row.Type != 8 || !menders.TryGetValue(row.Object.RowId, out var name) || !row.Territory.IsValid) continue;
            if (!SafeTerritory(row.Territory.Value) || name.StartsWith("traveling", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Sahagin", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("kobold", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Amalj'aa", StringComparison.OrdinalIgnoreCase)) continue;
            positions.Add(new(row.Object.RowId, name, row.Territory.RowId, row.Map.RowId, new(row.X,row.Y,row.Z)));
        }
        // Aetheryte Level refs are often absent. Use the game's main-aetheryte (60453)
        // and repair service (60434) map markers, converting pixels into world X/Z.
        var markers = Plugin.Data.GetSubrowExcelSheet<MapMarker>();
        var aetherytes = Plugin.Data.GetExcelSheet<Aetheryte>();
        foreach (var map in Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.Map>())
        {
            if (!map.TerritoryType.IsValid || !SafeTerritory(map.TerritoryType.Value) || map.MapMarkerRange == 0 || map.SizeFactor == 0) continue;
            if (!markers.TryGetRow(map.MapMarkerRange, out var group)) continue;
            var territory = map.TerritoryType.RowId;
            foreach (var marker in group)
            {
                var world = new Vector3((marker.X - 1024f) * 100f / map.SizeFactor - map.OffsetX,
                    0, (marker.Y - 1024f) * 100f / map.SizeFactor - map.OffsetY);
                if (marker.Icon == 60434 && !positions.Any(p => p.Map == map.RowId && Horizontal(p.Position, world) < 8))
                    positions.Add(new(0, "Mender", territory, map.RowId, world, true));
                if (marker.Icon != 60453 || marker.DataType != 3 || !aetherytes.TryGetRow(marker.DataKey.RowId, out var a) ||
                    !a.IsAetheryte || a.Invisible || a.Territory.RowId != territory || !a.PlaceName.IsValid) continue;
                if (!crystals.TryGetValue(a.RowId, out var list)) crystals[a.RowId] = list = new();
                list.Add((territory,map.RowId,world,a.PlaceName.Value.Name.ExtractText()));
            }
        }
    }
    private static bool SafeTerritory(TerritoryType t) => t.RowId != 0 && !t.IsPvpZone && t.ContentFinderCondition.RowId == 0;
    internal static float Horizontal(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X,a.Z),new(b.X,b.Z));
    private static bool IsMender(string value) => value.Contains("mender", StringComparison.OrdinalIgnoreCase);
    public IEnumerable<IGameObject> Nearby() => Plugin.Objects.Where(o => o.ObjectKind == ObjectKind.EventNpc &&
        o.IsTargetable && (menders.ContainsKey(o.BaseId) || IsMender(o.Name.TextValue)));
    public IGameObject? FindLive(Mender target) => Nearby()
        .Where(o => (target.Approximate || o.BaseId == target.Npc) && Horizontal(o.Position, target.Position) < (target.Approximate ? 25 : 35))
        .OrderBy(o => Horizontal(o.Position, target.Position)).FirstOrDefault();

    public RepairRoute? Choose(Vector3 from, uint territory, uint currentMap, bool navAvailable, bool allowTp, int maxTeleportGil, uint gil)
    {
        var all = new List<RepairRoute>();
        foreach (var npc in Nearby())
        {
            var d = Vector3.Distance(from, npc.Position);
            if (d <= (navAvailable ? 175 : 3))
                all.Add(new(new(npc.BaseId, npc.Name.TextValue, territory, currentMap, npc.Position), 0, 0, 0, "Nearby: " + npc.Name.TextValue, d));
        }
        if (navAvailable)
        {
            foreach (var spot in positions.Where(x => x.Territory == territory && x.Map == currentMap))
            {
                var d = spot.Approximate ? Horizontal(from, spot.Position) : Vector3.Distance(from, spot.Position);
                if (d <= 175) all.Add(new(spot, 0, 0, 0, "Nearby: " + spot.Name, d + (spot.Approximate ? 10 : 0)));
            }
            var tp = Telepo.Instance();
            if (allowTp && tp != null)
            {
                var unlocked = tp->UpdateAetheryteList();
                if (unlocked != null)
                foreach (var t in unlocked->AsSpan())
                {
                    if (t.SubIndex != 0 || t.GilCost > maxTeleportGil || t.GilCost > gil || !crystals.TryGetValue(t.AetheryteId, out var points)) continue;
                    foreach (var p in points.Where(p => p.Territory == t.TerritoryId))
                    foreach (var spot in positions.Where(x => x.Territory == p.Territory && x.Map == p.Map))
                    {
                        var walk = Horizontal(p.Position, spot.Position);
                        if (walk > 160) continue;
                        var score = 90 + walk + (p.Territory == territory ? 0 : 200 + t.GilCost / 8f) + (spot.Approximate ? 8 : 0);
                        all.Add(new(spot,t.AetheryteId,t.SubIndex,t.GilCost,$"{p.Name} → {spot.Name}",score));
                    }
                }
            }
        }
        return all.OrderBy(x => x.Score).ThenBy(x => x.Gil).ThenBy(x => x.Mender.Npc).FirstOrDefault();
    }
}

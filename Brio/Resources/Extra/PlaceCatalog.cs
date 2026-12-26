using Brio.Game.Core;
using Brio.Game.World;
using Dalamud.Plugin.Services;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Threading;

namespace Brio.Resources.Extra;

/// <summary>
/// BillyBrio: what stands in every zone of the game, read from the game's own files. So you can bring something
/// from a place you're not at (a Starlight tree to the beach).
/// </summary>
public sealed class PlaceCatalog(IDataManager dataManager, FestivalService festivals)
{
    /// <param name="Big">A town, field, housing area or another place you can walk into. Not a duty or a story map.</param>
    public sealed record Place(string Folder, string Name, string Region, uint Expansion, bool Big);

    public sealed record Piece(ObjectPathKind Kind, string Path, string Name, string Group, Vector3 Scale, int Count, string From);

    public sealed record Season(string Name, string AlsoCalled, List<Piece> Pieces);

    /// <summary>All the big places at once: every thing in them, and what each holiday puts up.</summary>
    public sealed record World(List<Piece> Everything, List<Season> Seasons);

    // Towns, open world, housing areas, the Gold Saucer, Island Sanctuary, Cosmic Exploration.
    private static readonly HashSet<uint> s_bigUses = [0, 1, 13, 23, 49, 60];

    // "bg": the map. "planevent": what quests and events put on top of it.
    private static readonly string[] s_files = ["bg", "planevent"];

    public const string Named = "Named things";

    // What most people would search for.
    private static readonly (string Name, string Also)[] s_nicknames =
    [
        ("Starlight", "Christmas"), ("All Saint", "Halloween"), ("Hatching", "Easter"), ("Valentione", "Valentine's Day"),
        ("Heavensturn", "New Year"), ("Moonfire", "summer, beach"), ("Little Ladies", "spring, cherry blossoms"),
        ("The Rising", "anniversary"), ("Make It Rain", "Gold Saucer"),
    ];

    private static readonly Regex s_year = new(@"\s*\(\d{4}\)\s*$");

    /// <summary>Every zone with a map, by name.</summary>
    public List<Place> ReadPlaces()
    {
        var found = new Dictionary<string, Place>(StringComparer.Ordinal);
        foreach(var zone in dataManager.GetExcelSheet<TerritoryType>())
        {
            if(FolderOf(zone.Bg.ToString()) is not { } folder)
                continue;
            var name = zone.PlaceName.ValueNullable?.Name.ToString() ?? "";
            var duty = zone.ContentFinderCondition.ValueNullable?.Name.ToString() ?? "";
            if(name.Length == 0)
                name = duty;
            if(name.Length == 0)
                continue;
            bool big = duty.Length == 0 && (s_bigUses.Contains(zone.TerritoryIntendedUse.RowId) && (folder.Contains("/twn/") || folder.Contains("/fld/") || folder.Contains("/hou/") || zone.TerritoryIntendedUse.RowId > 13));
            // The same map is often used more than once: the place you can walk into goes first.
            if(found.TryGetValue(folder, out var had) && (had.Big || !big))
                continue;
            found[folder] = new Place(folder, char.ToUpperInvariant(name[0]) + name[1..], zone.PlaceNameRegion.ValueNullable?.Name.ToString() ?? "", zone.ExVersion.RowId, big);
        }

        // Different maps with one name (a zone and its story version): their short name in the files tells them apart.
        return [.. found.Values.GroupBy(p => p.Name)
            .SelectMany(same => same.Count() == 1 ? same : same.Select((p, i) => i == 0 ? p : p with { Name = $"{p.Name} [{p.Folder.Split('/')[^2]}]" }))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];
    }

    public string? FolderOfZone(uint id) => dataManager.GetExcelSheet<TerritoryType>().TryGetRow(id, out var zone) ? FolderOf(zone.Bg.ToString()) : null;

    private static string? FolderOf(string bg)
    {
        int slash = bg.LastIndexOf('/');
        return slash > 0 ? $"bg/{bg[..slash]}" : null;
    }

    /// <summary>What stands in one place. Holiday decorations are under their holiday.</summary>
    public List<Piece> ReadPieces(Place place)
    {
        var found = new Dictionary<(string, string), Piece>();
        Read(place, (piece, festival) =>
        {
            if(festival != 0)
                piece = piece with { Group = SeasonOf(festival) };
            Count(found, piece.Group, piece);
        });
        return Sorted(found.Values);
    }

    /// <summary>Goes through all the big places once.</summary>
    public World ReadWorld(IReadOnlyList<Place> places, Action<float> progress, CancellationToken stop)
    {
        var all = new Dictionary<(string, string), Piece>();
        var seasons = new Dictionary<string, Dictionary<(string, string), Piece>>(StringComparer.Ordinal);
        var where = places.Where(p => p.Big).ToList();
        for(int i = 0; i < where.Count; i++)
        {
            stop.ThrowIfCancellationRequested();
            progress(i / (float)where.Count);
            Read(where[i], (piece, festival) =>
            {
                Count(all, piece.Group, piece);
                if(festival == 0)
                    return;
                var name = SeasonOf(festival);
                if(!seasons.TryGetValue(name, out var pieces))
                    seasons[name] = pieces = [];
                Count(pieces, piece.Group, piece);
            });
        }
        return new World(Sorted(all.Values), Seasons(seasons.Select(s => (s.Key, (IEnumerable<Piece>)s.Value.Values))));
    }

    /// <summary>The same from a list that was made before.</summary>
    public static World WorldOf(IReadOnlyList<(string Season, Piece Piece)> pieces)
        => new(Sorted(pieces.Select(p => p.Piece)), Seasons(pieces.Where(p => p.Season.Length > 0).GroupBy(p => p.Season).Select(g => (g.Key, g.Select(p => p.Piece)))));

    private static List<Season> Seasons(IEnumerable<(string Name, IEnumerable<Piece> Pieces)> seasons)
        => [.. seasons
            .Select(s => new Season(s.Name, s_nicknames.FirstOrDefault(n => s.Name.StartsWith(n.Name, StringComparison.OrdinalIgnoreCase)).Also ?? "", Sorted(s.Pieces)))
            .OrderBy(s => s.AlsoCalled.Length == 0).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)];

    // Every year of a holiday together.
    private string SeasonOf(uint festival)
        => festivals.FestivalList.TryGetValue(festival, out var entry) && !entry.Unknown && entry.Name.Length > 0
            ? s_year.Replace(entry.Name, "").Replace("All Saints'", "All Saint's")
            : $"Event {festival}";

    private static void Count(Dictionary<(string, string), Piece> found, string group, Piece piece)
    {
        var key = (group, piece.Path);
        if(!found.TryGetValue(key, out var had))
        {
            found[key] = piece;
            return;
        }
        var from = $", {had.From}, ".Contains($", {piece.From}, ", StringComparison.Ordinal) || had.From.Length > 1500 ? had.From : $"{had.From}, {piece.From}";
        found[key] = had with { Count = had.Count + 1, From = from };
    }

    private static List<Piece> Sorted(IEnumerable<Piece> pieces)
        => [.. pieces.OrderBy(p => p.Group switch { Named => 0, "Other" => 2, "Terrain" or "Landscape" => 3, "Effects" => 4, _ => 1 }).ThenBy(p => p.Group, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];

    private void Read(Place place, Action<Piece, uint> add)
    {
        foreach(var file in s_files)
        {
            try
            {
                var path = $"{place.Folder}/{file}.lgb";
                if(!dataManager.FileExists(path) || dataManager.GetFile<LgbFile>(path) is not { } lgb)
                    continue;
                foreach(var layer in lgb.Layers)
                    foreach(var thing in layer.InstanceObjects)
                        if(PieceOf(thing, place) is { } piece)
                            add(piece, layer.FestivalID);
            }
            catch(Exception ex) // one file that can't be read doesn't stop the others
            {
                Brio.Log.Warning(ex, $"[Places] Couldn't read {file} of {place.Folder}.");
            }
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string AssetType, string Name)> _names = new(StringComparer.Ordinal);

    private Piece? PieceOf(LayerCommon.InstanceObject thing, Place place)
    {
        string? path = null, name = null, group = null;
        var kind = ObjectPathKind.Model;
        switch(thing.Object)
        {
            case LayerCommon.BGInstanceObject model:
                path = model.AssetPath;
                break;
            case LayerCommon.SharedGroupInstanceObject shared:
                path = shared.AssetPath;
                kind = ObjectPathKind.SharedGroup;
                break;
            case LayerCommon.VFXInstanceObject effect:
                path = effect.AssetPath;
                kind = ObjectPathKind.VFX;
                group = "Effects";
                break;
            case LayerCommon.EventInstanceObject placed:
                // Things you can click, like the big tree of an event. These have a real name.
                if(thing.AssetType != LayerEntryType.EventObject || !dataManager.GetExcelSheet<EObj>().TryGetRow(placed.ParentData.BaseId, out var row))
                    return null;
                path = row.SgbPath.ValueNullable?.SgbPath.ToString();
                kind = ObjectPathKind.SharedGroup;
                if(dataManager.GetExcelSheet<EObjName>().TryGetRow(row.RowId, out var named))
                    name = named.Singular.ToString();
                group = string.IsNullOrWhiteSpace(name) ? null : Named;
                break;
        }
        if(string.IsNullOrEmpty(path))
            return null;

        // The same model stands around thousands of times: its name is only worked out once.
        var (assetType, usual) = _names.GetOrAdd(path, static p =>
        {
            var info = PathIndex.ParsePath(p);
            var known = GameDataProvider.Instance.PathDatabase.GetPathDataByPath(p)?.Name;
            return (info.AssetType, string.IsNullOrWhiteSpace(known) ? info.DisplayName : known);
        });
        name = !string.IsNullOrWhiteSpace(name) ? $"{char.ToUpperInvariant(name[0])}{name[1..]}" : usual;

        var size = new Vector3(thing.Transform.Scale.X, thing.Transform.Scale.Y, thing.Transform.Scale.Z);
        if(!(MathF.Abs(size.X) > 0.001f && MathF.Abs(size.Y) > 0.001f && MathF.Abs(size.Z) > 0.001f))
            size = Vector3.One;
        return new Piece(kind, path, name, group ?? assetType, size, 1, place.Name);
    }
}

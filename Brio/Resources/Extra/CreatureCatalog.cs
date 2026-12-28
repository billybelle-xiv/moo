using Brio.Game.Types;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using LuminaSupplemental.Excel.Model;
using LuminaSupplemental.Excel.Services;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Brio.Resources.Extra;

/// <summary>BillyBrio: every monster, enemy, mount and minion of the game with its name and what it looks like, for spawning.</summary>
public sealed class CreatureCatalog(IDataManager dataManager)
{
    public static readonly string[] Groups = ["Monsters", "Main characters", "People", "Mounts", "Minions", "Accessories"];
    public const int Story = 1, People = 2, Mounts = 3, Minions = 4, Accessories = 5;

    // Who the story is about, by their English names.
    private static readonly HashSet<string> s_story = new(StringComparer.OrdinalIgnoreCase)
    {
        "Alphinaud", "Alisaie", "Zenos yae Galvus", "Zenos viator Galvus", "Y'shtola", "Thancred", "Urianger", "G'raha Tia",
        "Crystal Exarch", "Estinien", "Krile", "Tataru", "Minfilia", "Ryne", "Emet-Selch", "Hades", "Lyse", "Yda", "Papalymo",
        "Haurchefant", "Aymeric", "Hien", "Yugiri", "Gosetsu", "Cid", "Nero", "Raubahn", "Merlwyb", "Kan-E-Senna", "Nanamo Ul Namo",
        "Venat", "Hythlodaeus", "Themis", "Elidibus", "Lahabrea", "Hermes", "Fandaniel", "Wuk Lamat", "Koana", "Erenville", "Sphene",
        "Zoraal Ja", "Gulool Ja Ja", "Bakool Ja Ja", "Ardbert", "Gaius van Baelsar", "Livia sas Junius", "Rhitahtyn sas Arvina",
        "Nero tol Scaeva", "Varis", "Feo Ul", "Hildibrand", "Nashu Mhakaracca", "Lucia", "Artoirel", "Emmanellain",
        "Count Edmont de Fortemps", "Ysayle", "Otis", "Fourchenault", "Ameliance", "Meteion", "Jullus", "Quintus", "Fordola", "Arenvald",
        "Hraesvelgr", "Midgardsormr", "Gaia", "Lyna", "Louisoix", "Moenbryda", "Tesleen", "Vrtra", "Varshahn", "Nidhana", "Zero", "Golbez",
        "Cylva", "Noctis", "2B", "2P", "9S", "Prishe", "Alxaal", "Shantotto", "Calyx", "Matoya", "Sidurgu", "Rielle", "Fray", "Magnai",
        "Sadu", "Cirina", "Asahi", "Yotsuyu", "Grynewaht", "Conrad", "Ilberd", "Pipin", "Unukalhai", "Runar", "Chai-Nuzz", "Dulia-Chai",
        "Vauthry", "Ran'jit", "Giott", "Granson", "Cerigg", "Lue-Reeq", "Beq Lugg", "Szem Djenmai", "Mikoto", "Bajsaljen", "Misija",
    };

    /// <param name="Look">The same for everyone who looks the same.</param>
    /// <param name="Picture">What <see cref="ModelReader"/> draws it from. Empty for people.</param>
    public sealed record Creature(string Id, string Name, int Group, ActorAppearanceUnion Appearance, float Scale, uint Icon, string Look, string Picture, string Places)
    {
        public string Who { get; init; } = Name; // without the number of the outfit
        public int Number { get; init; } = 1;
    }

    /// <summary>Reads for about a second: not for the game's own thread.</summary>
    public List<Creature> Read()
    {
        var all = new List<Creature>(16000);
        var places = Places();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var looks = new HashSet<string>(StringComparer.Ordinal);
        var unnamed = new List<Creature>();

        foreach(var row in dataManager.GetExcelSheet<BNpcBase>())
        {
            if(row.RowId == 0 || row.ModelChara.ValueNullable is not { } model)
                continue;
            int group = model.Type is 2 or 3 ? 0 : model.Type == 1 && row.BNpcCustomize.RowId != 0 ? People : -1;
            if(group < 0) // invisible helpers and parts of machines
                continue;
            var look = $"{row.ModelChara.RowId}/{row.BNpcCustomize.RowId}/{row.NpcEquip.RowId}";
            var name = GameDataProvider.Instance.PlainBNpcName(row.RowId);
            float scale = row.Scale is > 0.01f and < 100f ? row.Scale : 1f;
            var creature = new Creature($"b{row.RowId}", name is null ? model.Model == 7001 ? $"Scholar's fairy {model.Base}" : $"Unnamed {(model.Model is >= 7000 and < 8000 ? "pet" : "creature")} {model.Model}-{model.Base}-{model.Variant}" : Nice(name), group, row, scale, 0,
                look, group == 0 ? PictureOf(model, row.NpcEquip.ValueNullable) : "", places.GetValueOrDefault(row.RowId, ""));
            if(name is null)
            {
                if(group == 0)
                    unnamed.Add(creature);
                continue;
            }
            if(!seen.Add($"{name}/{look}")) // the same one, a little bigger or stronger
                continue;
            looks.Add(look);
            all.Add(creature);
        }
        foreach(var creature in unnamed) // only when there's no other way to get that look
            if(looks.Add(creature.Look))
                all.Add(creature);

        ReadCharacters(all);

        foreach(var row in dataManager.GetExcelSheet<Ornament>())
            if(row.RowId != 0 && row.Model != 0 && row.Singular.ToString() is { Length: > 0 } name)
                all.Add(new Creature($"o{row.RowId}", Nice(name), Accessories, row, 1f, row.Icon, $"o{row.Model}",
                    dataManager.GetExcelSheet<ModelChara>().GetRowOrDefault(row.Model) is { } model ? PictureOf(model, null) : "", ""));

        foreach(var row in dataManager.GetExcelSheet<Mount>())
            if(row.RowId != 0 && row.ModelChara.RowId != 0 && row.ModelChara.ValueNullable is { } model && row.Singular.ToString() is { Length: > 0 } name)
                all.Add(new Creature($"m{row.RowId}", Nice(name), Mounts, row, 1f, row.Icon, $"m{row.ModelChara.RowId}", PictureOf(model, null), ""));

        foreach(var row in dataManager.GetExcelSheet<Companion>())
            if(row.RowId != 0 && row.Model.RowId != 0 && row.Model.ValueNullable is { } model && row.Singular.ToString() is { Length: > 0 } name)
                all.Add(new Creature($"c{row.RowId}", Nice(name), Minions, row, row.Scale > 0 ? row.Scale / 100f : 1f, row.Icon, $"c{row.Model.RowId}", PictureOf(model, null), ""));

        return [.. all.OrderBy(c => c.Group).ThenBy(c => c.Name.StartsWith("Unnamed", StringComparison.Ordinal)).ThenBy(c => c.Who, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Number)];
    }

    /// <summary>Everyone you can talk to, from Alphinaud to the guard at the gate. Each with all the outfits they ever wore, in the order of the story.</summary>
    private void ReadCharacters(List<Creature> all)
    {
        var names = dataManager.GetExcelSheet<ENpcResident>();
        // The main ones are known by their English name, in every language of the game.
        var english = dataManager.GetExcelSheet<ENpcResident>(Dalamud.Game.ClientLanguage.English);
        var looks = new HashSet<string>(StringComparer.Ordinal);
        var worn = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // outfits so far
        foreach(var row in dataManager.GetExcelSheet<ENpcBase>())
        {
            if(row.RowId == 0 || row.ModelChara.ValueNullable is not { } model || names.GetRowOrDefault(row.RowId)?.Singular.ToString() is not { Length: > 0 } name)
                continue;
            bool human = model.Type == 1 && row.Race.RowId != 0;
            if(!human && model.Type is not (2 or 3))
                continue;
            var look = string.Join('/', row.ModelChara.RowId, row.Race.RowId, row.Gender, row.BodyType, row.Tribe.RowId, row.Face, row.HairStyle, row.HairColor, row.SkinColor, row.EyeColor, row.FacialFeature, row.FacePaint,
                row.NpcEquip.RowId, row.ModelMainHand, row.ModelHead, row.ModelBody, row.ModelHands, row.ModelLegs, row.ModelFeet);
            if(!looks.Add($"{name}/{look}"))
                continue;
            int number = worn[name] = worn.GetValueOrDefault(name) + 1;
            bool story = english.GetRowOrDefault(row.RowId)?.Singular.ToString() is { } known && s_story.Contains(known);
            all.Add(new Creature($"e{row.RowId}", number == 1 ? Nice(name) : $"{Nice(name)} (look {number})", story ? Story : People, row, row.Scale is > 0.01f and < 100f ? row.Scale : 1f, 0,
                look, human ? "" : PictureOf(model, row.NpcEquip.ValueNullable), "")
            { Who = Nice(name), Number = number });
        }
    }

    private static string Nice(string name) => $"{char.ToUpperInvariant(name[0])}{name[1..]}";

    /// <summary>
    /// "creature:3/15/1/2": monster 15, body 1, coloring 2. "creature:2/1004/1.1/1.1/0/0/0": one that wears its parts
    /// (head, body, hands, legs, feet: which one, and its coloring).
    /// </summary>
    private static string PictureOf(ModelChara model, NpcEquip? wears)
    {
        if(model.Type == 3)
            return $"{ModelReader.Creature}3/{model.Model}/{model.Base}/{model.Variant}";
        if(model.Type != 2)
            return "";
        string own = $"{model.Base}.{Math.Max((byte)1, model.Variant)}";
        if(wears is not { RowId: not 0 } gear || (gear.ModelHead | gear.ModelBody | gear.ModelHands | gear.ModelLegs | gear.ModelFeet) == 0)
            return $"{ModelReader.Creature}2/{model.Model}/{own}/{own}/{own}/{own}/{own}";
        return $"{ModelReader.Creature}2/{model.Model}/{Part(gear.ModelHead)}/{Part(gear.ModelBody)}/{Part(gear.ModelHands)}/{Part(gear.ModelLegs)}/{Part(gear.ModelFeet)}";

        static string Part(uint value) => $"{value & 0xFFFF}.{Math.Max(1, (value >> 16) & 0xFF)}";
    }

    /// <summary>Where each one walks around, as far as people wrote that down.</summary>
    private Dictionary<uint, string> Places()
    {
        var found = new Dictionary<uint, List<string>>();
        try
        {
            var zones = dataManager.GetExcelSheet<TerritoryType>();
            var names = new Dictionary<uint, string>();
            foreach(var spawn in CsvLoader.LoadResource<MobSpawnPosition>(CsvLoader.MobSpawnResourceName, false, out _, out _, dataManager.GameData, dataManager.GameData.Options.DefaultExcelLanguage))
            {
                if(!names.TryGetValue(spawn.TerritoryTypeId, out var place))
                    names[spawn.TerritoryTypeId] = place = zones.GetRowOrDefault(spawn.TerritoryTypeId)?.PlaceName.ValueNullable?.Name.ToString() ?? "";
                if(place.Length == 0)
                    continue;
                if(!found.TryGetValue(spawn.BNpcBaseId, out var list))
                    found[spawn.BNpcBaseId] = list = [];
                if(list.Count < 12 && !list.Contains(place))
                    list.Add(place);
            }
        }
        catch(Exception ex) // nice to have, not more
        {
            Brio.Log.Warning(ex, "[Creatures] Couldn't read where they live.");
        }
        return found.ToDictionary(f => f.Key, f => string.Join(", ", f.Value));
    }
}

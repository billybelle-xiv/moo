using System;
using System.Collections.Generic;
using System.Numerics;

namespace Brio.Resources.Extra;

/// <summary>
/// BillyBrio: names for things that only have a short code in the game's files ("w1t5_a0_taru1" is a barrel: taru is Japanese for it).
/// The codes were worked out by looking at pictures of what has them.
/// </summary>
public static class ThingNames
{
    private static readonly (string Name, string Codes)[] s_words =
    [
        ("railing", "grl rail ral tes tesu tesuri fenc"),
        ("rubble", "gar gare gark garek debr dbr grk grp"),
        ("house", "hou hous hus hse"),
        ("stairs", "stir stai kaid kaidan step stair"),
        ("banner", "flg flag fla flgs hata"),
        ("root", "rot root"),
        ("rock", "iwa roc rock rck cav stn"),
        ("stone", "ston stns sto ishi"),
        ("corridor", "ro cor turo rouk"),
        ("wooden piece", "wod wood mok"),
        ("box", "cas hako case wbox kib"),
        ("far-off scenery", "enk enkei far dst dist kei"),
        ("platform", "stg stag butai"),
        ("flowers", "flow flw flwr hana flo"),
        ("statue", "stat stu zou stue mon"),
        ("boards", "ita"),
        ("building", "bil bild bld buil bui buld"),
        ("building front", "out"),
        ("tent", "tent tnt"),
        ("road", "rod road michi"),
        ("furniture", "fun kagu furn"),
        ("wall", "kabe ka"),
        ("floor", "yuka floor flr"),
        ("mushroom", "mus mush kinoko"),
        ("mountain", "yama yam mou mont mt mnt"),
        ("bridge", "bri brid brig bridge"),
        ("lamp", "ligh lit lgt lig lmp rmp lamp light"),
        ("fog", "vfg vfog fog kiri"),
        ("roof", "roof yane"),
        ("spikes", "ndl toge"),
        ("decoration", "deco dec dco orna"),
        ("food", "fod food"),
        ("plant", "plan pla plnt plt plnts"),
        ("ground", "grd grnd"),
        ("rope", "rope rop"),
        ("aetheryte", "aet"),
        ("lotus", "has hasu"),
        ("arch", "arc arch ach"),
        ("pipe", "pipe pip"),
        ("dome", "dom dome"),
        ("bush", "bush"),
        ("books", "bok book hon"),
        ("branch", "tb tbk eda"),
        ("entrance", "ent iri"),
        ("net", "net ami"),
        ("stall", "shp yatai"),
        ("shop", "shop mise"),
        ("pole", "pole pol"),
        ("pillar", "pilr pil hasi hasira hsr plr hasr"),
        ("table", "tabl tbl tabe tble"),
        ("ship", "ship fune shi"),
        ("window", "wind wid win mado"),
        ("tiles", "til tile"),
        ("grass", "gra kusa gras grs"),
        ("ice", "ice"),
        ("bag", "bag huku"),
        ("tower", "tou towe towr tow twr"),
        ("chair", "char chr isu chai"),
        ("vine", "lvy ivy tut tuta"),
        ("chain", "chn chan kusari"),
        ("Amalj'aa piece", "amj"),
        ("sand", "san snd suna"),
        ("cliff", "clf crf clif gake gak"),
        ("egg", "egg"),
        ("floating island", "isd isl ilnd island"),
        ("planter", "uek"),
        ("picture", "pic pict"),
        ("lift", "lift ele elv"),
        ("shaft", "shaf shft"),
        ("gate", "get gat gte gate ge"),
        ("cabinet", "tan hut tana shf shel shelf sel"),
        ("gears", "gea gear hag"),
        ("bottle", "btl"),
        ("tank", "tank"),
        ("ceiling", "ceil cei tenj cel"),
        ("ramp", "slp slop slope"),
        ("ring", "ring"),
        ("pier", "pier"),
        ("shell", "kai"),
        ("vegetables", "veg"),
        ("bricks", "brk bkw rnga"),
        ("hut", "koya"),
        ("rug", "crp cap jyu crpt rug carp"),
        ("fish", "fish sakana"),
        ("ruins", "rui ruin"),
        ("palm tree", "yasi yas yasa yasb yasc"),
        ("crystal", "crys cry kris crst"),
        ("cactus", "sab sabo"),
        ("paper", "ppr kami"),
        ("frame", "fram waku"),
        ("dishes", "dsh sara"),
        ("board", "bod boad bord board kanb"),
        ("snow", "snw snow yuki"),
        ("deck", "deck"),
        ("tree", "cki bki ki tre tree"),
        ("campfire", "fire takib"),
        ("trash", "dust dus gomi"),
        ("barrel", "taru brl"),
        ("barnacles", "barc"),
        ("curtain", "ktn curt"),
        ("lid", "fut futa"),
        ("logs", "log maruta"),
        ("leaves", "lef leaf"),
        ("cup", "cup"),
        ("bones", "bone bon hone"),
        ("barricade", "barr"),
        ("cloth", "clot clt nuno clo"),
        ("glass", "glas glass"),
        ("cage", "cag cage ori"),
        ("basket", "kago"),
        ("kitchen", "kit kitc"),
        ("light beam", "lsf lsa lst sfw shaftl"),
        ("water", "wat wtr mizu watr"),
        ("sea", "sea umi"),
        ("terrain", "ter"),
        ("structure", "stc"),
        ("waterfall", "fall taki"),
        ("smoke", "smk"),
        ("cloud", "cld clod cloud kumo clud"),
        ("steps", "stp"),
        ("wall", "wal wall"),
        ("door", "dor door doa"),
        ("bed", "bed"),
        ("fence", "saku fen sak"),
        ("grave", "hak haka grv"),
        ("machine", "mac mach mec kikai mchn"),
        ("engine", "eng engn"),
        ("cable", "cab cabl cbl kable code"),
        ("cannon", "cano canon tah"),
        ("crane", "crn cran"),
        ("fountain", "fun0 funs hunsu fount"),
        ("altar", "alt altr saidan"),
        ("throne", "thro"),
        ("bench", "bnch bench"),
        ("pot", "pot tubo"),
        ("rubble", "deb bre debu"),
        ("floating island", "land"),
        ("terrain", "lnd grav"),
        ("wagon", "rid wag bash"),
        ("arena piece", "bos boss"),
        ("base", "bas base"),
        ("console", "com"),
        ("stone block", "blk"),
        ("wall", "kab wl"),
        ("sign", "dis brd"),
        ("notice", "pos post"),
        ("furniture", "int ft ind idr"),
        ("rug", "cpt grm"),
        ("cave", "cave"),
        ("coffin", "cof"),
        ("treasure", "trj tak"),
        ("machine", "mcn"),
        ("book", "im"),
        ("pot and pan", "tool"),
        ("pot lid", "tol"),
        ("bottle", "bin botl ren"),
        ("crystal", "cr or"),
        ("tunnel", "way tu"),
        ("lava", "lav yog"),
        ("sky backdrop", "zon sky env bbg"),
        ("paving", "yu st"),
        ("material sample", "shk"),
        ("grass", "kus"),
        ("glass", "gla"),
        ("supply item", "god cont itb"),
        ("switch", "swit"),
        ("shelf", "shlf"),
        ("mountain", "sim"),
        ("branch", "ibr"),
        ("tree", "mang jung"),
        ("stairs", "star"),
        ("chair", "chir"),
        ("light beam", "ls"),
        ("light effect", "vfx vf beam0"),
        ("beam", "beam"),
        ("pillar", "pila"),
        ("table", "tab"),
        ("water", "wate"),
        ("bush", "bsh"),
        ("box", "crat"),
        ("ladder", "lad hasg"),
        ("rock", "rocs ref"),
        ("lettering", "moji"),
        ("room", "rom room"),
        ("hanging thing", "hng"),
        ("training gear", "arm gil"),
        ("road", "roa"),
        ("fan", "fan"),
        ("cactus", "cac"),
        ("goblin thing", "gob"),
        ("Ixali thing", "ixl ixi"),
        ("Garlean piece", "emp"),
        ("steps", "dan"),
        ("bridge", "hei"),
        ("wreckage", "armr bah"),
        ("awning", "trp"),
        ("balloon", "ball"),
        ("smithing tool", "kaj kaji"),
        ("cooking thing", "ryo"),
        ("object", "arf itm obj oba gmc"),
        ("plant or rock", "nat"),
    ];

    private static readonly Dictionary<string, string> s_byCode = ByCode();

    private static Dictionary<string, string> ByCode()
    {
        var all = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach(var (name, codes) in s_words)
            foreach(var code in codes.Split(' '))
                all.TryAdd(code, name);
        return all;
    }

    /// <summary>"barrel" for ".../w1t5_a0_taru1.mdl". Null when none of it is known.</summary>
    public static string? WordFor(string path)
    {
        int start = path.LastIndexOf('/') + 1, end = path.LastIndexOf('.');
        if(end <= start)
            return null;
        var pieces = path[start..end].ToLowerInvariant().Split('_');
        // The last code says the most. The first ones say which map it's from.
        for(int i = pieces.Length - 1; i >= 0; i--)
        {
            var piece = pieces[i];
            int letters = 0;
            while(letters < piece.Length && char.IsAsciiLetterLower(piece[letters]))
                letters++;
            if(letters < 2) // a number, or a spot like "a0"
                continue;
            if(s_byCode.TryGetValue(piece[..letters], out var word))
                return word;
        }
        return null;
    }

    /// <summary>"Big green tree, New Gridania".</summary>
    /// <param name="size">How big it is in the world. Nothing when it has no picture.</param>
    public static string NameFor(string path, string kind, string group, string color, string season, string places, Vector3 size)
    {
        var word = kind == "Effect" ? "effect" : group switch
        {
            // These say next to nothing, so the code goes first.
            "Other" or "Object" or "Miscellaneous" or "Item" or "Unknown" or "" => WordFor(path) ?? (kind == "Group" ? "decoration" : "object"),
            "Nature" or "Foliage" or "Base" or "Structure" or "Landscape" or "Terrain" or "Room" or "Boss" => WordFor(path) ?? group.ToLowerInvariant(),
            _ => group.ToLowerInvariant()
        };
        if(word == "object")
            word = size != Vector3.Zero ? ShapeOf(size) : kind == "Group" ? "effect" : "loose piece";
        int comma = places.IndexOf(',');
        var where = season.Length > 0 ? season : comma > 0 ? places[..comma] : places;
        var name = word;
        if(color.Length > 0 && !name.StartsWith(color, StringComparison.Ordinal))
            name = $"{color} {name}";
        if(size != Vector3.Zero && ModelPicture.SizeName(size) is { Length: > 0 } big)
            name = $"{big} {name}";
        return $"{char.ToUpperInvariant(name[0])}{name[1..]}{(where.Length > 0 ? $", {where}" : "")}";
    }

    // Nothing says what it is, but its size says what it's for: most are pieces of a floor or a wall.
    private static string ShapeOf(Vector3 size)
    {
        float tall = size.Y, wide = MathF.Max(size.X, size.Z), deep = MathF.Min(size.X, size.Z), most = MathF.Max(tall, wide);
        if(tall < deep * 0.15f)
            return most >= 2f ? "floor piece" : "flat piece";
        if(deep < tall * 0.2f && deep < wide * 0.2f)
            return most >= 2f ? "wall piece" : "panel";
        if(tall > wide * 3f)
            return most >= 2f ? "pillar" : "post";
        if(wide > MathF.Max(deep, tall) * 4f)
            return "beam";
        return most >= 4.5f ? "structure" : "block";
    }

    /// <summary>The second one of a name gets a number.</summary>
    public static string Numbered(Dictionary<string, int> used, string name)
    {
        int n = used[name] = used.GetValueOrDefault(name) + 1;
        return n == 1 ? name : $"{name} #{n}";
    }
}

using Brio.Game.Actor.Appearance;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using System.Collections.Generic;
using System.Linq;

namespace Brio.Resources.Sheets;

[Sheet("HairMakeType")]
public struct BrioHairMakeType(ExcelPage page, uint offset, uint row) : IExcelRow<BrioHairMakeType>
{
    public const int EntryCount = 100;

    public readonly ExcelPage ExcelPage => page;
    public readonly uint RowOffset => offset;
    public readonly uint RowId => row;

    public RowRef<Race> Race { get; private set; }
    public RowRef<Tribe> Tribe { get; private set; }
    public Genders Gender { get; private set; }


    public RowRef<CharaMakeCustomize>[] HairStyles = new RowRef<CharaMakeCustomize>[EntryCount];
    public RowRef<CharaMakeCustomize>[] FacePaints = new RowRef<CharaMakeCustomize>[EntryCount];

    public static BrioHairMakeType Create(ExcelPage page, uint offset, uint row)
    {
        var brioHairMakeType = new BrioHairMakeType(page, offset, row)
        {
            Race = new RowRef<Race>(page.Module, (uint)page.ReadInt32(offset + 4292), page.Language),
            Tribe = new RowRef<Tribe>(page.Module, (uint)page.ReadInt32(offset + 4296), page.Language),
            Gender = (Genders)(uint)page.ReadInt8(offset + 4300)
        };

        for(int i = 0; i < EntryCount; i++)
            brioHairMakeType.HairStyles[i] = new RowRef<CharaMakeCustomize>(page.Module, page.ReadUInt32((nuint)(offset + 0xC + (i * 4))), page.Language);

        for(int i = 0; i < EntryCount; i++)
            brioHairMakeType.FacePaints[i] = new RowRef<CharaMakeCustomize>(page.Module, page.ReadUInt32((nuint)(offset + 0xBC0 + (i * 4))), page.Language);

        return brioHairMakeType;
    }

    // Asked for every frame while the Customize page is open, and going through the game's whole list each time is slow.
    private static readonly Dictionary<(Races, Tribes, Genders, bool), CharaMakeCustomize[]> s_known = [];

    public static IReadOnlyList<CharaMakeCustomize> GetHairStyles(ActorCustomize customize) => Known(customize, false);
    public static IReadOnlyList<CharaMakeCustomize> GetFacePaints(ActorCustomize customize) => Known(customize, true);

    private static CharaMakeCustomize[] Known(ActorCustomize customize, bool paint)
    {
        var key = (customize.Race, customize.Tribe, customize.Gender, paint);
        if(!s_known.TryGetValue(key, out var list))
            s_known[key] = list = [.. paint ? ReadFacePaints(customize) : ReadHairStyles(customize)];
        return list;
    }

    private static IEnumerable<CharaMakeCustomize> ReadHairStyles(ActorCustomize customize)
    {
        var HairMakeType = GameDataProvider.Instance.GetExcelSheet<BrioHairMakeType>().Where(x => x.Gender == customize.Gender && x.Race.RowId == (uint)customize.Race && x.Tribe.RowId == (uint)customize.Tribe);

        foreach(var item in HairMakeType)
        {
            foreach(var item2 in item.HairStyles)
            {
                if(item2.IsValid)
                    yield return item2.Value;
            }
        }
    }

    private static IEnumerable<CharaMakeCustomize> ReadFacePaints(ActorCustomize customize)
    {
        var FacePaints = GameDataProvider.Instance.GetExcelSheet<BrioHairMakeType>().Where(x => x.Gender == customize.Gender && x.Race.RowId == (uint)customize.Race && x.Tribe.RowId == (uint)customize.Tribe);

        foreach(var item in FacePaints)
        {
            foreach(var item2 in item.FacePaints)
            {
                if(item2.IsValid)
                    yield return item2.Value;
            }
        }
    }
}

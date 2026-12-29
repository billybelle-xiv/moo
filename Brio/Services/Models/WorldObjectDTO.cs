using Brio.Core;
using Brio.Entities.WorldObjects;
using Brio.Game.WorldObjects;
using Brio.Game.WorldObjects.Objects;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using MessagePack;
using System;
using System.Numerics;

namespace Brio.Services.Models;

[Serializable]
[MessagePackObject(keyAsPropertyName: true)]
public class WorldObjectDTO
{
    public unsafe static WorldObjectDTO ToDTO(WorldObjectEntity entity, Vector3 anchor)
    {
        var gameObject = entity.GameBgObject;

        var dto = new WorldObjectDTO
        {
            FriendlyName = entity.RawName,
            GivenName = (gameObject as WorldObject)?.GivenName,
            ColorTag = entity.ColorTag,
            ObjectType = gameObject.ObjectType,
            Path = gameObject.Path,
            Transform = gameObject.Transform,
            RelativePosition = gameObject.Transform.Position - anchor,
        };

        if(gameObject is BrioPropObject prop)
            dto.PropModel = PropModelDTO.ToDTO(prop.WeaponInfo);

        if(gameObject is StaticVfxObject vfx)
        {
            if(vfx.IsValid) // one that never loaded has no color, and must not stop the whole scene from saving
                dto.Color = vfx.VFX->Color;
            dto.TakeVfx(vfx);
        }
        if(gameObject.IsValid && !gameObject.IsVisible)
            dto.Hidden = gameObject is not StaticVfxObject || dto.Color is { } c && (c.X != 0f || c.Y != 0f || c.Z != 0f);

        if(gameObject is MapObject map)
        {
            dto.MapPosition = map.MapPosition;
            dto.Hidden = !map.IsVisible;
            dto.Transform = map.GetTransform();
        }

        if(gameObject is FurnitureObject fur)
        {
            if(fur.IsCustomColor)
                dto.Color = fur.CustomColor;
            dto.StainID = fur.StainID;
            dto.SeeThrough = fur.Transparency;
        }

        HeldObjects.Take(dto, gameObject);
        return dto;
    }

    // BillyBrio: in someone's hand (null = not)
    public string? HeldBy { get; set; }
    public bool HeldRight { get; set; }
    public Vector3 HeldOffset { get; set; }
    public Quaternion HeldTurn { get; set; }
    public Vector3? HeldGrip { get; set; } // the sliders: where along it, turned how far, upside down (1)

    public string FriendlyName { get; set; } = string.Empty; // the name you gave it
    public string? GivenName { get; set; }                   // the name it has in the Catalog
    public WorldObjectType ObjectType { get; set; }

    public string Path { get; set; } = string.Empty;

    public PropModelDTO? PropModel { get; set; }
    public Transform Transform { get; set; }
    public Vector3 RelativePosition { get; set; }

    public string? ParentFolderId { get; set; }

    public bool IsTransformFrozen { get; set; }

    public uint StainID { get; set; }
    public Vector4? Color { get; set; }

    // BillyBrio: map pieces (where the map put it, so we can find it again) and hidden ones
    public Vector3? MapPosition { get; set; }
    public bool Hidden { get; set; }

    public int ColorTag { get; set; } // BillyBrio: the dot in the list

    public float SeeThrough { get; set; } // furniture

    // An effect's own settings. (Older saves don't have them: those keep the usual ones.)
    public int VfxEvery { get; set; }
    public bool VfxLoops { get; set; }
    public bool VfxStaysPut { get; set; }
    public bool VfxStartsStill { get; set; }
    public float? VfxSpeed { get; set; }
    public Vector3? VfxIntensity { get; set; }
    public int? VfxHeldAt { get; set; } // the moment you scrubbed to
    public uint VfxSeed { get; set; }

    public void TakeVfx(StaticVfxObject from)
    {
        VfxEvery = from.VfxRefreshIntervalSeconds;
        VfxLoops = from.IsLooping;
        VfxStaysPut = !from.ShouldResume;
        VfxStartsStill = from.ShouldStartWithoutSpeed;
        VfxHeldAt = from.HeldAt;
        VfxSeed = from.Seed;
        if(from.HasResource)
        {
            VfxSpeed = from.Speed;
            VfxIntensity = from.Intensity;
        }
    }

    public void GiveVfx(StaticVfxObject to)
    {
        if(VfxEvery <= 0)
            return;
        to.VfxRefreshIntervalSeconds = VfxEvery;
        to.IsLooping = VfxLoops;
        to.Expires = DateTime.Now.AddSeconds(to.VfxRefreshIntervalSeconds);
        to.ShouldResume = !VfxStaysPut;
        to.ShouldStartWithoutSpeed = VfxStartsStill;
        if(VfxSeed != 0)
            to.Seed = VfxSeed;
        if(VfxHeldAt is { } moment)
            to.HoldAt(moment);
    }

    /// <summary>These two only stick once the effect has loaded.</summary>
    public void GiveVfxLook(StaticVfxObject to)
    {
        if(VfxSpeed is { } speed && speed != to.Speed)
            to.SetSpeed(speed);
        if(VfxIntensity is { } intensity && intensity != to.Intensity)
            to.SetIntensity(intensity);
    }
}

[Serializable]
[MessagePackObject(keyAsPropertyName: true)]
public class PropModelDTO
{
    public ushort ModelId { get; set; }
    public ushort ModelType { get; set; }
    public ushort ModelVariant { get; set; }

    public byte Stain0 { get; set; }
    public byte Stain1 { get; set; }

    public byte AnimationVariant { get; set; }

    public WeaponCreateInfo ToWeaponCreateInfo() => new()
    {
        WeaponModelId =
        {
            Id      = ModelId,
            Type    = ModelType,
            Variant = ModelVariant,
            Stain0  = Stain0,
            Stain1  = Stain1,
        },
        AnimationVariant = AnimationVariant,
    };

    public static PropModelDTO ToDTO(WeaponCreateInfo wci) => new()
    {
        ModelId = wci.WeaponModelId.Id,
        ModelType = wci.WeaponModelId.Type,
        ModelVariant = wci.WeaponModelId.Variant,
        Stain0 = wci.WeaponModelId.Stain0,
        Stain1 = wci.WeaponModelId.Stain1,
        AnimationVariant = wci.AnimationVariant,
    };
}

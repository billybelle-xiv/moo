using Brio.Core;
using Brio.Entities.World;
using Brio.Game.World;
using Brio.Game.World.Interop;
using MessagePack;
using System;
using System.Numerics;

namespace Brio.Services.Models;

[Serializable]
[MessagePackObject(keyAsPropertyName: true)]
public class LightDTO
{
    public static LightDTO? ToDTO(LightEntity entity, LightingService lightingService, Vector3 anchor)
    {
        var dto = lightingService.SaveLightDTO(entity.GameLight, anchor);
        if(dto is null)
            return null;

        dto.FriendlyName = entity.RawName;
        dto.ColorTag = entity.ColorTag;
        dto.IsHidden = LightTools.IsHidden(entity);
        if(entity.TryGetCapability<global::Brio.Capabilities.World.LightTransformCapability>(out var transform))
            dto.IsTransformFrozen = transform.IsTransformFrozen;
        return dto;
    }

    public string FriendlyName { get; set; } = string.Empty;
    public bool IsVisible { get; set; }
    public bool IsHidden { get; set; } // BillyBrio: switched off with the eye (IsVisible was never filled in)

    public bool IsGPoseLight { get; set; }
    public uint GposeLightIndex { get; set; }

    public Transform Transform { get; set; }
    public Vector3 RelativePosition { get; set; }
    public string? ParentFolderId { get; set; }

    public bool IsTransformFrozen { get; set; }

    public LightType LightType { get; set; }
    public Vector3 Color { get; set; }

    public float Intensity { get; set; }
    public float Range { get; set; }
    public float Falloff { get; set; }
    public float LightAngle { get; set; }
    public float FalloffAngle { get; set; }
    public float CharacterShadowRange { get; set; }
    public float ShadowPlaneNear { get; set; }
    public float ShadowPlaneFar { get; set; }

    // BillyBrio: these weren't saved before (flat light angles, falloff mode, shadow/reflection toggles).
    // Null in older scenes: then the light keeps its defaults.
    public Vector2? FlatSkew { get; set; }
    public FalloffType? FalloffMode { get; set; }
    public LightFlags? Flags { get; set; }

    // BillyBrio: light effects, follow and aim (null = none)
    public global::Brio.Game.World.LightFxDTO? Fx { get; set; }

    public int ColorTag { get; set; } // BillyBrio: the dot in the list
}

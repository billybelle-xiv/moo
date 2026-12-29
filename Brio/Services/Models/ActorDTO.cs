using Brio.Capabilities.Actor;
using Brio.Capabilities.Posing;
using Brio.Core;
using Brio.Entities.Actor;
using Brio.Files;
using Brio.Game.Actor.Appearance;
using Brio.Game.Actor.Extensions;
using Brio.Game.Actor.Interop;
using Brio.Game.Types;
using MessagePack;
using System;

namespace Brio.Services.Models;

[Serializable]
[MessagePackObject(keyAsPropertyName: true)]
public class ActorDTO
{
    public string Name { get; set; } = "";
    public string FriendlyName { get; set; } = "Actor";

    public required AnamnesisCharaFile AnamnesisCharaFile { get; set; }
    public required PoseFile PoseFile { get; set; }

    public bool HasChild { get; set; }
    public ChildActor? Child { get; set; }

    [Obsolete]
    public PropData? PropData { get; set; }

    public bool HeadSlotShown { get; set; }
    public bool MainHandSlotShown { get; set; }
    public bool OffHandSlotShown { get; set; }

    public bool ActorFrozen { get; set; }
    public bool HasBaseAnimation { get; set; }
    public int BaseAnimation { get; set; }

    [Obsolete]
    public bool IsProp { get; set; }

    public bool HasPenumbra { get; set; }
    public bool HasGlamourer { get; set; }
    public bool HasCustomizePlus { get; set; }

    public bool WasMCDF { get; set; } = false;
    public bool WasOtherPlayer { get; set; } = false;

    public Guid? PenumbraCollection { get; set; }
    public Guid? GlamourerDesign { get; set; }

    public Guid? CustomizePlusProfile { get; set; }

    // Only to say which one is missing (null in older scenes).
    public string? PenumbraCollectionName { get; set; }
    public string? CustomizePlusProfileName { get; set; }

    public string? ParentFolderId { get; set; }

    public bool IsTransformFrozen { get; set; }

    // BillyBrio: the .mcdf file the actor was loaded from (null for synced players and older scenes).
    public string? McdfPath { get; set; }

    public int ColorTag { get; set; } // BillyBrio: the dot in the list

    // Expression slider values (Face Control); null in older scene files.
    public System.Collections.Generic.Dictionary<string, float>? ExpressionWeights { get; set; }

    // Soft breathing (0 = off, 1 = normal) and blinking on a frozen pose.
    public float Breathing { get; set; }
    public bool Blinking { get; set; }

    // The moving face they wear (0 = none).
    public int MovingFace { get; set; }
    public float MovingFaceStrength { get; set; }
    public float MovingFaceSpeed { get; set; }
    public float MovingFacePosition { get; set; }
    public bool MovingFacePlaying { get; set; }

    public string? GlamourerDesignBase64 { get; set; }


    public static unsafe implicit operator ActorDTO(ActorEntity actorEntity)
    {
        var appearanceCapability = actorEntity.GetCapability<ActorAppearanceCapability>();
        var posingCapability = actorEntity.GetCapability<PosingCapability>();
        //var modelCapability = actorEntity.GetCapability<ModelPosingCapability>();

        ActorAppearanceExtended anaCharaFile = new() { Appearance = appearanceCapability.CurrentAppearance };
        BrioHuman.ShaderParams* shaderParams = appearanceCapability.Character.GetShaderParams();

        // append shader params to appearance if they exist
        if(shaderParams is not null)
        {
            anaCharaFile.ShaderParams = *shaderParams;
        }

        var actorFile = new ActorDTO
        {
            Name = actorEntity.RawName,
            FriendlyName = actorEntity.FriendlyName,
            AnamnesisCharaFile = anaCharaFile,
            PoseFile = posingCapability.ExportPoseAsFileData(),
        };

        (string? data, Guid? id) profile = default;
        try { profile = appearanceCapability.CurrentProfile; }
        catch(Exception ex) { Brio.Log.Debug(ex, "Customize+ profile unavailable during scene save."); }
        {
            var state = appearanceCapability.HasClollectionOverride();
            var designOverride = appearanceCapability.HasDesignOverride();

            if(appearanceCapability.HasGlamourerIntegration)
            {
                actorFile.HasGlamourer = true;
                actorFile.GlamourerDesignBase64 = appearanceCapability.GetCurrentDesign() is { Length: > 0 } design ? design : null; // (empty: Glamourer couldn't read it)

                if(designOverride.Has)
                {
                    actorFile.GlamourerDesign = designOverride.Id;
                }
            }

            if(state.Has)
            {
                actorFile.HasPenumbra = true;
                actorFile.PenumbraCollection = state.Id;
            }

            if(profile.id.HasValue)
            {
                actorFile.HasCustomizePlus = true;
                actorFile.CustomizePlusProfile = profile.id.Value;
            }
        }

        // An explicit MCDF takes priority. A live sync lock must never erase a
        // copy's reserved snapshot path during a project save or autosave.
        var path = appearanceCapability.HasMCDF ? appearanceCapability.McdfPath : null;
        if(string.IsNullOrEmpty(path))
            path = global::Brio.MCDF.Game.Services.CopySnapshots.PathFor(actorEntity.GameObject.Address);
        if(global::Brio.MCDF.Game.Services.MCDFService.Instance is { } mcdf)
            path = mcdf.Snapshots.ForSave(actorEntity, path, actorFile.GlamourerDesignBase64, profile.data, actorFile.PenumbraCollection);
        if(appearanceCapability.HasMCDF || actorEntity.IsSynced || !string.IsNullOrEmpty(path))
        {
            actorFile.WasOtherPlayer = true;
            actorFile.WasMCDF = true;
            actorFile.McdfPath = path;
        }

        CompanionContainer? companionContainer;

        if(posingCapability.Character.HasSpawnedCompanion())
        {
            var companionCapability = actorEntity.GetCapability<CompanionCapability>();

            companionContainer = companionCapability.Character.GetCompanionInfo();

            actorFile.HasChild = true;
            actorFile.Child = new ChildActor() { Companion = companionContainer.Value };

            var companionEntity = companionCapability.GetCompanionAsEntity();

            if(companionEntity is not null && companionEntity.TryGetCapability<PosingCapability>(out var companionPosingCapability))
            {
                actorFile.Child.PoseFile = companionPosingCapability.ExportPoseAsFileData();
            }
        }

        return actorFile;
    }
}

[Serializable]
[MessagePackObject(keyAsPropertyName: true)]
public class ChildActor
{
    public required CompanionContainer Companion { get; set; }

    public PoseFile? PoseFile { get; set; }

    public bool HasPenumbra { get; set; }

    public bool WasMCDF { get; set; }

    public Guid? PenumbraCollection { get; set; }

}

[Obsolete]
[Serializable]
[MessagePackObject(keyAsPropertyName: true)]
public class PropData
{
    public Transform PropTransformDifference { get; set; }
    public Transform PropTransformAbsolute { get; set; }
}

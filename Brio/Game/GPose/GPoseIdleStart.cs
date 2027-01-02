using Brio.Capabilities.Actor;
using Brio.Entities;
using Brio.Entities.Core;
using Brio.Config;
using Brio.Game.Actor;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using System;

namespace Brio.Game.GPose;

/// <summary>
/// BillyBrio: when GPose starts, your GPose character is a copy of you mid-whatever-you-were-doing
/// (an emote, sitting...). This puts it back into a fresh idle, so every GPose starts clean.
/// </summary>
public unsafe class GPoseIdleStart : IDisposable
{
    private readonly EntityManager _entities;
    private readonly IFramework _framework;
    private readonly GPoseService _gPoseService;
    private readonly IObjectTable _objectTable;
    private readonly ConfigurationService _configService;

    public GPoseIdleStart(IFramework framework, GPoseService gPoseService, IObjectTable objectTable, ConfigurationService configService, EntityManager entities)
    {
        _entities = entities;
        _framework = framework;
        _gPoseService = gPoseService;
        _objectTable = objectTable;
        _configService = configService;
        _gPoseService.OnGPoseStateChange += OnGPoseStateChange;
    }

    private void OnGPoseStateChange(bool gposing)
    {
        if(!gposing || !_configService.Configuration.Interface.StartGPoseIdle)
            return;

        // Give GPose a moment to make your GPose character first.
        _ = _framework.RunOnTick(ResetToIdle, delayTicks: 10);
    }

    private void ResetToIdle()
    {
        try
        {
            if(!_gPoseService.IsGPosing || ActorTableHelpers.GPoseStart >= _objectTable.Length)
                return;
            var obj = _objectTable[ActorTableHelpers.GPoseStart];
            if(obj is null || obj.Address == 0)
                return;
            // A manual choice during the startup delay takes precedence.
            if(_entities.TryGetEntity(new EntityId(obj), out var entity)
                && entity.TryGetCapability<ActionTimelineCapability>(out var timeline) && timeline.HasBaseOverride)
                return;

            var chara = (Character*)obj.Address;

            // Mounted, riding pillion or playing an instrument: those need their special state.
            if(chara->Mode is CharacterModes.Mounted or CharacterModes.RidingPillion or CharacterModes.Performance)
                return;

            chara->SetMode(CharacterModes.Normal, 0);
            chara->Timeline.BaseOverride = 0;
            chara->Timeline.TimelineSequencer.PlayTimeline(3); // the idle stance
            Brio.Log.Info("[BillyBrio] GPose started: your GPose character is back in its idle stance.");
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[BillyBrio] Couldn't reset your GPose character to idle.");
        }
    }

    public void Dispose()
    {
        _gPoseService.OnGPoseStateChange -= OnGPoseStateChange;
        GC.SuppressFinalize(this);
    }
}

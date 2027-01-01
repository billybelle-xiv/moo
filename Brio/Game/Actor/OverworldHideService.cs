using Brio.Game.GPose;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Brio.Game.Actor;

/// <summary>
/// Hides the "real world" characters (other players, NPCs, minions, mounts...)
/// that stay visible in GPose, so a loaded scene shows only what was saved in it.
///
/// These objects belong to the game server, so they're never destroyed, only
/// hidden. Everything hidden here is shown again when you leave GPose.
/// </summary>
public class OverworldHideService : IDisposable
{
    private readonly IObjectTable _objectTable;
    private readonly ActorRedrawService _redrawService;
    private readonly GPoseService _gPoseService;
    private readonly IFramework _framework;
    private readonly global::Brio.Config.ConfigurationService _configService;

    public static OverworldHideService? Instance { get; private set; }

    private readonly List<(int Index, ulong GameObjectId)> _hidden = [];

    public int HiddenCount => _hidden.Count;

    public OverworldHideService(IObjectTable objectTable, ActorRedrawService redrawService, GPoseService gPoseService,
        IFramework framework, global::Brio.Config.ConfigurationService configService)
    {
        Instance = this;
        _objectTable = objectTable;
        _redrawService = redrawService;
        _gPoseService = gPoseService;
        _framework = framework;
        _configService = configService;

        _gPoseService.OnGPoseStateChange += OnGPoseStateChange;
        _framework.Update += OnFrameworkUpdate;
        global::Brio.Game.Posing.SkeletonService.LateFrame += LateHide;
    }

    /// <summary>
    /// Every frame: hide what the "Hide people and things" setting asks for, and/or
    /// everything while the flat background wants it.
    /// </summary>
    private void OnFrameworkUpdate(IFramework framework)
    {
        using var speed = global::Brio.Core.SpeedMeter.Measure(global::Brio.Core.SpeedMeter.Part.Hiding);
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            OnFrameworkUpdateInner();
        }
        finally
        {
            global::Brio.Game.World.FlatBackgroundRenderer.Perf.AddPart(global::Brio.Game.World.FlatBackgroundRenderer.Perf.PartHide, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
        }
    }

    // ---------- Late in the frame: hidden people's weapons and held things ----------

    /// <summary>
    /// The game switches some hidden people's weapons and held things back on during its own
    /// update (after BillyBrio's start-of-frame hiding), so they still showed. Switched off
    /// again here, right before the frame is drawn. Only live objects from the object table.
    /// </summary>
    private unsafe void LateHide()
    {
        // An effect that started just now would be on screen for a moment before the next round finds it, and
        // everything that mixes frames (the game's smoothing, ReShade, BillyDrop's color) drags it along after that.
        if(_newEffect)
        {
            _newEffect = false;
            if(_gPoseService.IsGPosing && _lastFilter.StrayModels)
                HideStrayModels();
        }
        if(_softHidden.Count == 0 && _clearedOthers.Count == 0)
            return;
        foreach(var (index, entry) in _softHidden)
            HideLive(index, entry.GameObjectId);
        foreach(var (index, id) in _clearedOthers)
            HideLive(index, id);
    }

    private unsafe void HideLive(int index, ulong id)
    {
        if(index >= _objectTable.Length)
            return;
        var obj = _objectTable[index];
        if(obj is null || obj.Address == 0 || obj.GameObjectId != id)
            return;
        var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address;
        var draw = native->DrawObject;
        if(draw == null)
            return;
        if(draw->IsVisible)
            draw->IsVisible = false;
        // Weapons and held props hang off the body; their own effects hang off them.
        var first = ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)draw)->ChildObject;
        var child = first;
        for(int n = 0; child != null && n < 32; n++)
        {
            var d = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)child;
            if(d->IsVisible)
                d->IsVisible = false;
            // The game can still switch some back on while drawing (a drawn scythe, an emote's
            // burger...), so also shrink the model to nothing, the same way posing reshapes
            // weapons. The game redoes poses every frame, so it's back to normal once unhidden.
            if(child->GetObjectType() == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase)
                ShrinkModel((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)child);
            var grandFirst = child->ChildObject;
            var grand = grandFirst;
            for(int m = 0; grand != null && m < 32; m++)
            {
                var gd = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)grand;
                if(gd->IsVisible)
                    gd->IsVisible = false;
                grand = grand->NextSiblingObject;
                if(grand == grandFirst)
                    break;
            }
            child = child->NextSiblingObject;
            if(child == first)
                break;
        }
    }

    /// <summary>Shrinks a model's root bone (and so everything on it) to almost nothing for this frame.</summary>
    private static unsafe void ShrinkModel(FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase* model)
    {
        try
        {
            var skeleton = model->Skeleton;
            if(skeleton == null || skeleton->PartialSkeletons == null)
                return;
            for(int p = 0; p < skeleton->PartialSkeletonCount && p < 8; p++)
            {
                var pose = skeleton->PartialSkeletons[p].GetHavokPose(0);
                if(pose == null || pose->Skeleton == null || pose->Skeleton->Bones.Length == 0)
                    continue;
                var root = pose->AccessBoneModelSpace(0, FFXIVClientStructs.Havok.Animation.Rig.hkaPose.PropagateOrNot.Propagate);
                if(root == null)
                    continue;
                root->Scale.X = 0.0001f;
                root->Scale.Y = 0.0001f;
                root->Scale.Z = 0.0001f;
            }
        }
        catch
        {
            // a model without a normal skeleton: the visibility switch above is all there is
        }
    }

    // Who an effect belongs to: the game notes its caster. Matched against both a
    // character's id and its slot number (both have been seen used for this).
    private readonly HashSet<int> _hiddenCasters = [];
    private readonly HashSet<int> _yourCasters = [];

    private unsafe void FillCasters()
    {
        _hiddenCasters.Clear();
        _yourCasters.Clear();
        for(int i = 0; i < _objectTable.Length; i++)
        {
            var o = _objectTable[i];
            if(o is null || o.Address == 0)
                continue;
            bool yours = (i == 0 || (i >= ActorTableHelpers.GPoseStart - 1 && i <= ActorTableHelpers.GPoseEnd)) && !_clearedOthers.ContainsKey(i);
            bool hidden = _softHidden.ContainsKey(i) || _hardHidden.ContainsKey(i) || _clearedOthers.ContainsKey(i);
            var set = yours ? _yourCasters : hidden ? _hiddenCasters : null;
            if(set is null)
                continue;
            set.Add((int)o.EntityId);
            set.Add(i);
            // Some effects (teleport bursts, crafting finishes) note the person by where they
            // are in memory instead: the lower half of their character's and model's address.
            set.Add(unchecked((int)(long)o.Address));
            var draw = ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)o.Address)->DrawObject;
            if(draw != null)
                set.Add(unchecked((int)(long)(nint)draw));
        }
        // Something both yours and hidden can't be decided by its caster.
        _hiddenCasters.ExceptWith(_yourCasters);
    }

    private volatile bool _newEffect;

    /// <summary>The game just made an effect somewhere in the world.</summary>
    public void EffectStarted() => _newEffect = true;

    /// <summary>Does this one belong to someone who isn't in your scene (and is kept out of it)? Then their effects don't even start.</summary>
    public unsafe bool KeepsEffectsAway(FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject* who)
    {
        if(who == null || !_gPoseService.IsGPosing)
            return false;
        int index = who->ObjectIndex;
        ulong id = who->GetGameObjectId();
        if(_clearedOthers.TryGetValue(index, out var cleared))
            return cleared == id;
        if(index == 0 || (index >= ActorTableHelpers.GPoseStart - 1 && index <= ActorTableHelpers.GPoseEnd) || IsExempt(id))
            return false; // yours
        if(_softHidden.TryGetValue(index, out var soft) && soft.GameObjectId == id)
            return true;
        var c = _configService.Configuration.Interface;
        return c.HideAllOtherEffects && c.HideOverworldInGPose || WantedFilter().Wants((byte)who->ObjectKind);
    }

    /// <summary>1 = a hidden person's effect, -1 = yours, 0 = can't tell from its caster.</summary>
    private unsafe int EffectOwner(FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object* obj)
    {
        var vfx = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.VfxObject*)obj;
        // Its caster first; with no caster (teleports, crafting finishes...), whoever it plays on.
        // (Two places for each: effects that stand in the world keep them somewhere else than those stuck to someone.)
        for(int n = 0; n < 4; n++)
        {
            var who = n switch { 0 => vfx->StaticCaster, 1 => vfx->StaticTarget, 2 => vfx->ActorCaster, _ => vfx->ActorTarget };
            if(who == 0 || who == -1 || who == unchecked((int)0xE0000000))
                continue;
            if(_yourCasters.Contains(who))
                return -1;
            if(_hiddenCasters.Contains(who))
                return 1;
        }
        return 0;
    }

    // ---------- GPose actors from other plugins, hidden by Clear scene ----------
    // (Sync plugins make GPose copies of your synced people and keep working on them; deleting
    // one mid-work can leave GPose on an endless loading screen, so Clear hides them instead.)
    private readonly Dictionary<int, ulong> _clearedOthers = [];
    private static readonly HashSet<ulong> s_clearedIds = [];

    /// <summary>A GPose actor that Clear scene hid (not BillyBrio's): left off the list and the overlay.</summary>
    public static bool IsClearedActor(IGameObject? obj) => s_clearedIds.Count > 0 && obj is not null && obj.Address != 0 && s_clearedIds.Contains(obj.GameObjectId);

    /// <summary>Keep this GPose actor (and its weapons, props and effects) hidden until GPose ends.</summary>
    public void HideGPoseActor(IGameObject obj)
    {
        _clearedOthers[obj.ObjectIndex] = obj.GameObjectId;
        s_clearedIds.Add(obj.GameObjectId);
        KeepClearedHidden();
    }

    public int ClearedOthersCount => _clearedOthers.Count;
    /// <summary>Did Clear Scene take this one out of sight?</summary>
    public bool IsCleared(IGameObject obj) => _clearedOthers.TryGetValue(obj.ObjectIndex, out var id) && id == obj.GameObjectId;

    private unsafe void KeepClearedHidden(bool extras = true)
    {
        if(_clearedOthers.Count == 0)
            return;
        List<int>? gone = null;
        foreach(var (index, id) in _clearedOthers)
        {
            var obj = index < _objectTable.Length ? _objectTable[index] : null;
            if(obj is null || obj.GameObjectId != id || obj.Address == 0)
            {
                (gone ??= []).Add(index);
                continue;
            }
            var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address;
            if(native->DrawObject != null && native->DrawObject->IsVisible)
                native->DrawObject->IsVisible = false;

            // Weapons directly (not through the people-hiding bookkeeping, which puts them back
            // whenever that hiding is off).
            if(obj is ICharacter character)
            {
                foreach(var slot in WeaponSlots)
                {
                    try
                    {
                        var data = global::Brio.Game.Actor.Extensions.CharacterExtensions.GetWeaponDrawObjectData(character, slot);
                        if(data == null)
                            continue;
                        data->IsHidden = true;
                        if(data->DrawData.DrawObject != null)
                            ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)data->DrawData.DrawObject)->IsVisible = false;
                    }
                    catch { }
                }
            }
        }
        if(gone is not null)
            foreach(var index in gone)
            {
                if(_clearedOthers.TryGetValue(index, out var id))
                    s_clearedIds.Remove(id);
                _clearedOthers.Remove(index);
            }

        if(extras)
            HideClearedExtras();
    }

    // Props on their skeletons, anything attached to them, and their effects.
    private readonly HashSet<nint> _clearedModels = [];
    private readonly HashSet<nint> _clearedSkeletons = [];
    private readonly List<Vector3> _clearedAt = [];
    private readonly List<Vector3> _yoursAt = [];

    private unsafe void HideClearedExtras()
    {
        var models = _clearedModels; models.Clear();
        var skeletons = _clearedSkeletons; skeletons.Clear();
        var clearedAt = _clearedAt; clearedAt.Clear();
        var yoursAt = _yoursAt; yoursAt.Clear();

        for(int i = ActorTableHelpers.GPoseStart - 1; i <= ActorTableHelpers.GPoseEnd && i < _objectTable.Length; i++)
        {
            var obj = _objectTable[i];
            if(obj is null || obj.Address == 0)
                continue;
            var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address;
            bool cleared = _clearedOthers.TryGetValue(i, out var id) && id == obj.GameObjectId;
            (cleared ? clearedAt : yoursAt).Add(native->Position);
            if(!cleared || native->DrawObject == null)
                continue;
            models.Add((nint)native->DrawObject);
            var cb = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)native->DrawObject;
            if(((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)cb)->GetObjectType() == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase && cb->Skeleton != null)
                skeletons.Add((nint)cb->Skeleton);
        }
        if(models.Count == 0)
            return;

        var world = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.World.Instance();
        if(world == null)
            return;
        FillCasters();

        var stack = _walkStack; stack.Clear();
        var seen = _walkSeen; seen.Clear();
        var under = _clearedUnder; under.Clear();
        FillSpawned(null);
        stack.Push((nint)world);
        int guard = 0;
        while(stack.Count > 0 && guard++ < 200000)
        {
            var parent = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)stack.Pop();
            bool parentCleared = under.Contains((nint)parent) || models.Contains((nint)parent);
            var first = parent->ChildObject;
            var obj = first;
            for(int n = 0; obj != null && n < 100000; n++)
            {
                if(obj->ChildObject != null && !seen.Add((nint)obj)) // (one without anything under it can't be walked twice)
                    break;
                var type = obj->GetObjectType();
                bool theirs = parentCleared;
                if(!theirs && type == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase)
                    theirs = IsAttachedToKept((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)obj, models, skeletons);
                else if(!theirs && type == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.VfxObject)
                {
                    int owner = IsSpawnedEffect(obj, (nint)parent) ? -1 : EffectOwner(obj);
                    theirs = owner == 1 || (owner == 0 && IsNearHiddenPerson(obj->Position, yoursAt, clearedAt));
                }

                if(theirs && (type == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase || type == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.VfxObject))
                {
                    var d = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)obj;
                    if(d->IsVisible)
                        d->IsVisible = false;
                    if(type == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.VfxObject)
                    {
                        var v = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.VfxObject*)obj;
                        _clearedVfx.TryAdd((nint)obj, _vfxColors.TryGetValue((nint)obj, out var was) ? was : v->Color);
                        var clear = v->Color;
                        clear.X = 0f; clear.Y = 0f; clear.Z = 0f; clear.W = 0f;
                        v->Color = clear;
                    }
                }

                if(obj->ChildObject != null)
                {
                    if(theirs)
                        under.Add((nint)obj);
                    stack.Push((nint)obj);
                }
                obj = obj->NextSiblingObject;
                if(obj == first)
                    break;
            }
        }
    }
    private readonly HashSet<nint> _clearedUnder = [];
    private readonly Dictionary<nint, FFXIVClientStructs.FFXIV.Common.Math.Vector4> _clearedVfx = []; // some of these are the world's own: they come back after GPose
    private readonly List<Vector3> _clearedPositionsTmp = [];

    /// <summary>
    /// "/brio leftovers": writes every visible model and effect that isn't one of your actors'
    /// bodies to the log, with how far it is from your actors / hidden people and whether it
    /// counts as attached to yours. For tracking down leftovers that still show.
    /// </summary>
    public unsafe int LogLeftovers()
    {
        var yours = new HashSet<nint>();
        var yourSkeletons = new HashSet<nint>();
        var yoursAt = new List<Vector3>();
        var othersAt = new List<Vector3>();
        for(int i = 0; i < _objectTable.Length; i++)
        {
            var o = _objectTable[i];
            if(o is null || o.Address == 0)
                continue;
            var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)o.Address;
            bool mine = (i == 0 || (i >= ActorTableHelpers.GPoseStart - 1 && i <= ActorTableHelpers.GPoseEnd)) && !_clearedOthers.ContainsKey(i);
            (mine ? yoursAt : othersAt).Add(native->Position);
            if(!mine || native->DrawObject == null)
                continue;
            yours.Add((nint)native->DrawObject);
            var cb = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)native->DrawObject;
            if(((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)cb)->GetObjectType() == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase && cb->Skeleton != null)
                yourSkeletons.Add((nint)cb->Skeleton);
        }

        var world = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.World.Instance();
        if(world == null)
            return 0;
        int count = 0;
        var stack = new Stack<nint>(); var seen = new HashSet<nint>();
        stack.Push((nint)world);
        FillCasters();
        Brio.Log.Info($"[Leftovers] Your actors: {yoursAt.Count}, other people: {othersAt.Count}, hidden by Clear: {_clearedOthers.Count}, hidden people: {_softHidden.Count}.");
        while(stack.Count > 0 && seen.Count < 300000)
        {
            var parent = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)stack.Pop();
            var first = parent->ChildObject;
            var obj = first;
            for(int n = 0; obj != null && n < 100000; n++)
            {
                if(!seen.Add((nint)obj))
                    break;
                var type = obj->GetObjectType();
                if(type is FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase or FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.VfxObject)
                {
                    var d = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)obj;
                    if(d->IsVisible && !yours.Contains((nint)obj) && count < 300)
                    {
                        float near = float.MaxValue, other = float.MaxValue;
                        foreach(var p in yoursAt) near = MathF.Min(near, Vector3.Distance(obj->Position, p));
                        foreach(var p in othersAt) other = MathF.Min(other, Vector3.Distance(obj->Position, p));
                        string what = type == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.VfxObject ? "effect" : $"model ({((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)obj)->GetModelType()})";
                        string attached = type == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase
                            ? (IsAttachedToKept((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)obj, yours, yourSkeletons) ? "attached to yours" : "not attached to yours")
                            : "";
                        string parentKind = parent == (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)world ? "world" : parent->GetObjectType().ToString();
                        if(type == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.VfxObject)
                        {
                            var vfx = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.VfxObject*)obj;
                            int owner = EffectOwner(obj);
                            attached = $"caster {vfx->ActorCaster:X} target {vfx->ActorTarget:X} ({(owner == 1 ? "a hidden person's" : owner == -1 ? "yours" : "owner unknown")})";
                        }
                        else if(parent != (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)world)
                        {
                            for(int k = 0; k < _objectTable.Length; k++)
                            {
                                var ko = _objectTable[k];
                                if(ko is not null && ko.Address != 0 && (nint)((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)ko.Address)->DrawObject == (nint)parent)
                                {
                                    attached += $", held by slot {k} ({(_softHidden.ContainsKey(k) ? "hidden" : "shown")}, render flags {((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)ko.Address)->RenderFlags})";
                                    break;
                                }
                            }
                        }
                        Brio.Log.Info($"[Leftovers] {what} at {obj->Position.X:0.0},{obj->Position.Y:0.0},{obj->Position.Z:0.0}: {near:0.0} m from yours, {other:0.0} m from others, under {parentKind} {attached}");
                        count++;
                    }
                }
                if(obj->ChildObject != null)
                    stack.Push((nint)obj);
                obj = obj->NextSiblingObject;
                if(obj == first)
                    break;
            }
        }
        Brio.Log.Info($"[Leftovers] {count} visible model(s)/effect(s) that aren't your actors' bodies.");
        Brio.Log.Info($"[Leftovers] Effects BillyBrio switched off: {_vfxHidden.Count} (tinted out: {_vfxColors.Count}).");

        // Sound groups (for who still makes noise): which volume group the game puts each
        // character's sounds in (Self / Party / Other PCs...).
        int logged = 0;
        // Your GPose actors first (they must keep their sound), then everyone else.
        var order = new List<int>();
        for(int i = ActorTableHelpers.GPoseStart - 1; i <= ActorTableHelpers.GPoseEnd && i < _objectTable.Length; i++)
            order.Add(i);
        for(int i = 0; i < _objectTable.Length && order.Count < 120; i++)
            if(i < ActorTableHelpers.GPoseStart - 1 || i > ActorTableHelpers.GPoseEnd)
                order.Add(i);
        foreach(var i in order)
        {
            if(logged >= 60)
                break;
            var o = _objectTable[i];
            if(o is null || o.Address == 0 || o is not ICharacter)
                continue;
            var chara = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)o.Address;
            bool gpose = i >= ActorTableHelpers.GPoseStart - 1 && i <= ActorTableHelpers.GPoseEnd;
            string who = i == 0 ? "you (overworld)"
                : _clearedOthers.ContainsKey(i) ? "hidden by Clear"
                : gpose ? "your GPose actor"
                : _softHidden.ContainsKey(i) || _hardHidden.ContainsKey(i) ? "hidden person"
                : "other";
            Brio.Log.Info($"[Leftovers] Sound group: slot {i} {o.ObjectKind} ({who}): group {chara->SoundVolumeCategory}, override {chara->SoundVolumeCategoryOverride}{(_soundGroups.TryGetValue(i, out var had) && had.GameObjectId == o.GameObjectId ? $" (was {had.Group}, changed by BillyBrio)" : "")}");
            logged++;
        }
        return count;
    }

    // ---------- Muting everyone who isn't in your scene ----------
    // Two ways at once. Everyone gets their own sound group from the game (Self, Party, Other PCs...):
    // whoever isn't in the scene is moved to the group that never plays. And the Other PCs volume goes
    // down to 0, which also stops what was already playing when you came in.
    // The old volume is saved in BillyBrio's settings first, so it comes back even after a crash.

    private const byte SelfSounds = 0, PartySounds = 1, OtherSounds = 2, NoSounds = 5;
    private readonly Dictionary<int, (ulong GameObjectId, byte Group)> _soundGroups = []; // what they had before
    private bool _noOtherVolume; // the game didn't tell: don't keep asking

    private unsafe void UpdateSoundGroups(bool want)
    {
        if(!want && _soundGroups.Count == 0)
            return;

        if(!want)
        {
            foreach(var (index, had) in _soundGroups)
                if(index < _objectTable.Length && _objectTable[index] is ICharacter { Address: not 0 } back && back.GameObjectId == had.GameObjectId)
                    ((FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)back.Address)->SoundVolumeCategory = had.Group;
            _soundGroups.Clear();
            return;
        }

        for(int i = 1; i < _objectTable.Length; i++) // (0 is you)
        {
            if(_objectTable[i] is not ICharacter { Address: not 0 } o)
                continue;

            var chara = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)o.Address;
            byte now = chara->SoundVolumeCategory;
            bool inScene = i >= ActorTableHelpers.GPoseStart - 1 && i <= ActorTableHelpers.GPoseEnd && !_clearedOthers.ContainsKey(i);
            if(inScene)
            {
                // Copied from someone muted, or from another player: they're yours now, and keep their sound.
                if(now is not (PartySounds or OtherSounds or NoSounds))
                    continue;
            }
            else if(now == NoSounds)
                continue;

            _soundGroups[i] = (o.GameObjectId, now == NoSounds ? SelfSounds : now);
            chara->SoundVolumeCategory = inScene ? SelfSounds : NoSounds;
        }
    }

    private void UpdateMute(bool inGPose)
    {
        var c = _configService.Configuration.Interface;
        bool want = inGPose && c.MuteHiddenPeople;
        UpdateSoundGroups(want);
        want &= !_noOtherVolume;
        if(want == (c.MutedOtherSoundSaved >= 0))
            return;
        if(!global::Brio.Brio.TryGetService<Dalamud.Plugin.Services.IGameConfig>(out var gameConfig))
            return;
        try
        {
            if(want)
            {
                if(!gameConfig.System.TryGet("SoundOther", out uint volume))
                {
                    Brio.Log.Info("[Mute] Couldn't read the Other PCs volume; leaving the sound alone.");
                    _noOtherVolume = true;
                    return;
                }
                c.MutedOtherSoundSaved = (int)volume;
                _configService.ApplyChange();
                gameConfig.System.Set("SoundOther", 0u);
                Brio.Log.Info($"[Mute] Everyone outside your scene is muted (Other PCs volume {volume} -> 0).");
            }
            else
            {
                uint back = (uint)Math.Clamp(c.MutedOtherSoundSaved, 0, 100);
                gameConfig.System.Set("SoundOther", back);
                c.MutedOtherSoundSaved = -1;
                _configService.ApplyChange();
                Brio.Log.Info($"[Mute] Other PCs volume back to {back}.");
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[Mute] Couldn't change the Other PCs volume.");
        }
    }

    private HideFilter WantedFilter()
    {
        var c = _configService.Configuration.Interface;
        var filter = c.HideOverworldInGPose
            ? new HideFilter(c.HidePlayers, c.HideNpcs, c.HideMonsters, c.HideCompanions, c.HideObjects, c.HideStrayModels)
            : HideFilter.None;
        return global::Brio.Game.World.FlatBackgroundService.Instance?.WantsCreaturesHidden == true ? filter.Or(HideFilter.All) : filter;
    }

    private void OnFrameworkUpdateInner()
    {
        var filter = WantedFilter();

        UpdateMute(_gPoseService.IsGPosing);

        // (Leftover weapons and props goes through the whole map already, theirs included: once is enough.)
        if(_gPoseService.IsGPosing)
            KeepClearedHidden(extras: !filter.StrayModels);

        if((filter.Any || YoinkService.Instance?.HidesAnyone == true) && _gPoseService.IsGPosing)
        {
            // Every frame: the game keeps trying to show some things again (people close to
            // you, minions, pets), and skipping frames made them blink. It's cheap anyway.
            _lastFilter = filter;
            SoftHideAll(filter, walkStrays: true);
        }
        else
        {
            _lastFilter = HideFilter.None;
            if(_hardHidden.Count > 0 || _softHidden.Count > 0 || _strayHidden.Count > 0 || _vfxHidden.Count > 0)
                SoftRestoreAll();
        }
    }

    // People and things that walk around: players, NPCs, mobs (incl. pets/chocobos),
    // minions, mounts, retainers and fashion accessories.
    // (by number: 8 mount, 9 minion, 10 retainer, 15 fashion accessory, 17 follow mount)
    private static bool IsLivingThing(IGameObject obj) => obj is ICharacter || (byte)obj.ObjectKind is 8 or 9 or 10 or 15 or 17;

    /// <summary>Hides every visible overworld character. Only works while in GPose.</summary>
    public int HideAllOverworldCharacters(bool quiet = false)
    {
        if(!_gPoseService.IsGPosing)
            return 0;

        int count = 0;

        // Never hide your own character: Brio spawns every new actor (including
        // the ones a scene loads) as a copy of it, and copying from a hidden
        // character breaks things like the saved pose being applied.
        var localPlayerId = _objectTable.LocalPlayer?.GameObjectId;

        for(int i = ActorTableHelpers.OverworldStart; i <= ActorTableHelpers.OverworldEnd; i++)
        {
            var obj = _objectTable[i];
            if(obj is null || !IsLivingThing(obj))
                continue;

            if(localPlayerId.HasValue && obj.GameObjectId == localPlayerId.Value)
                continue;

            // Only touch things that are currently shown, so we only ever
            // re-show what we hid ourselves.
            if(!_redrawService.IsDrawing(obj))
                continue;

            try
            {
                _redrawService.DisableDraw(obj);
                _hidden.Add((i, obj.GameObjectId));
                count++;
            }
            catch(Exception ex)
            {
                Brio.Log.Warning(ex, $"Couldn't hide overworld object {i}");
            }
        }

        if(!quiet || count > 0)
            Brio.Log.Info($"Hid {count} overworld characters.");
        return count;
    }

    // ---------- Soft hide (flat background) ----------
    // Turning a character's drawing off makes the game reload it, and for other
    // players the game keeps turning it back on (they flash). Instead, the flat
    // background just marks their model invisible every frame, which is instant,
    // reloads nothing and is easy to undo.

    private readonly Dictionary<int, (ulong GameObjectId, nint DrawObject, bool WasVisible)> _softHidden = [];
    private readonly Dictionary<int, ulong> _hardHidden = [];

    /// <summary>Which kinds of things to hide.</summary>
    public readonly record struct HideFilter(bool Players, bool Npcs, bool Monsters, bool Companions, bool Objects, bool StrayModels)
    {
        public bool Any => Players || Npcs || Monsters || Companions || Objects || StrayModels;

        public static readonly HideFilter All = new(true, true, true, true, true, true);
        public static readonly HideFilter None = new(false, false, false, false, false, false);

        public HideFilter Or(HideFilter o) => new(Players || o.Players, Npcs || o.Npcs, Monsters || o.Monsters,
            Companions || o.Companions, Objects || o.Objects, StrayModels || o.StrayModels);

        // ObjectKind by number: 1 player, 2 battle NPC (monsters, pets, chocobos), 3 event NPC,
        // 4 treasure, 5 aetheryte, 6 gathering point, 7 event object, 8 mount, 9 minion,
        // 10 retainer, 11 area object, 12 housing object, 14 reaction object, 15 fashion
        // accessory, 16 card stand. 0 and 13 (cutscene actors) are never touched.
        public bool Wants(byte kind) => kind switch
        {
            1 => Players,
            2 => Monsters,
            3 or 10 => Npcs,
            8 or 9 or 15 or 17 => Companions,
            4 or 5 or 6 or 7 or 11 or 12 or 14 or 16 => Objects,
            _ => false,
        };
    }

    // Things that must stay visible for a while (e.g. someone being copied by Nearby Players).
    private readonly Dictionary<ulong, DateTime> _exempt = [];

    /// <summary>Shows this object (if hidden) and leaves it alone for a few seconds.</summary>
    public void Exempt(IGameObject obj, double seconds = 20)
    {
        _exempt[obj.GameObjectId] = DateTime.UtcNow.AddSeconds(seconds);
        for(int i = 0; i < _objectTable.Length; i++)
        {
            var o = _objectTable[i];
            if(o is not null && o.GameObjectId == obj.GameObjectId)
            {
                RestoreOne(i);
                break;
            }
        }
    }

    /// <summary>Whoever was shown for a moment can be hidden again.</summary>
    public void EndExempt(ulong id) => _exempt.Remove(id);

    private bool IsExempt(ulong id)
    {
        if(!_exempt.TryGetValue(id, out var until))
            return false;
        if(DateTime.UtcNow < until)
            return true;
        _exempt.Remove(id);
        return false;
    }

    /// <summary>Call every frame: keeps the chosen kinds of overworld things hidden.</summary>
    private HideFilter _lastFilter = HideFilter.None;

    /// <summary>Is the open-world object in this slot hidden by BillyBrio right now?</summary>
    public bool IsHiddenIndex(int index) => _softHidden.ContainsKey(index) || _hardHidden.ContainsKey(index);
    // Reused every frame (new ones every frame made the .NET memory cleanup pause the game now and then).
    private readonly HashSet<nint> _keepSet = [];
    private readonly List<int> _slotList = [];
    private readonly Stack<nint> _walkStack = new();
    private readonly HashSet<nint> _walkSeen = [];
    private readonly HashSet<int> _wanted = [];
    private readonly List<int> _toRestore = [];
    private readonly Dictionary<int, nint> _hiddenNative = [];

    public unsafe int SoftHideAll(HideFilter filter, bool walkStrays = true)
    {
        var yoink = YoinkService.Instance;
        if(!_gPoseService.IsGPosing || (!filter.Any && yoink?.HidesAnyone != true))
        {
            SoftRestoreAll();
            return 0;
        }

        var localPlayerId = _objectTable.LocalPlayer?.GameObjectId;
        int length = _objectTable.Length;
        var wanted = _wanted; wanted.Clear();
        bool allowHardHide = GPoseActorReady();
        _hardHideBudget = HardHidesPerFrame;

        for(int i = 0; i < length; i++)
        {
            // Skip GPose's own actors (yours and Brio's).
            if(i >= ActorTableHelpers.OverworldEnd + 1 && i <= ActorTableHelpers.GPoseEnd)
                continue;

            var obj = _objectTable[i];
            if(obj is null)
                continue;
            if(localPlayerId.HasValue && obj.GameObjectId == localPlayerId.Value)
                continue;
            // Yoinked: their GPose self is here, so the real one always makes room.
            if((yoink?.HidesOriginal(obj) != true && !filter.Wants((byte)obj.ObjectKind)) || IsExempt(obj.GameObjectId))
                continue;

            var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address;
            if(native == null)
                continue;

            wanted.Add(i);

            // Remember whether it was showing before we touched it (checked before switching its
            // drawing off): something else (Brio, a scene load, the game) may have hidden it
            // already, and then it must stay hidden when we let go of it.
            if(native->DrawObject != null)
            {
                var dob = native->DrawObject;
                // Whether they were showing is decided the FIRST time this person is hidden and
                // kept through redraws (sync plugins give people new models while you pose; the new
                // model is already hidden by us, so asking again said "wasn't showing" and they
                // stayed hidden after GPose).
                // (A model that's still loading reads as invisible, so only the game's own
                // "draw this" switch decides.)
                if(!_softHidden.TryGetValue(i, out var before) || before.GameObjectId != obj.GameObjectId)
                {
                    // Someone new in this spot: how the last person's weapons were says nothing about theirs.
                    for(int w = 0; w < WeaponSlots.Length; w++)
                        _weaponWasHidden.Remove((i, w));
                    _softHidden[i] = (obj.GameObjectId, (nint)dob, native->RenderFlags == 0);
                    if(native->RenderFlags == 0)
                        _hiddenThisSession.Add(obj.GameObjectId);
                }
                else if(before.DrawObject != (nint)dob)
                    _softHidden[i] = (obj.GameObjectId, (nint)dob, before.WasVisible);
                _hiddenNative[i] = (nint)native;
            }

            // Switch its drawing off completely (body, weapons, emote props, everything it
            // holds) ONCE. Doing it again every time the game switched it back on made the
            // game unload and reload those people over and over in the open world (very
            // choppy camera, and none of it showed up in BillyBrio's own timings). If the game
            // insists on drawing it, the invisible flag below keeps it hidden for free.
            if(native->RenderFlags == 0)
            {
                if(_hardHidden.TryGetValue(i, out var hardId) && hardId == obj.GameObjectId)
                {
                    System.Threading.Interlocked.Increment(ref global::Brio.Game.World.FlatBackgroundRenderer.Perf.GameReshows);
                }
                else if(allowHardHide && _hardHideBudget > 0 && yoink?.NeedsModel(obj.GameObjectId) != true)
                {
                    _hardHideBudget--;
                    try
                    {
                        _redrawService.DisableDraw(obj);
                        _hardHidden[i] = obj.GameObjectId;
                    }
                    catch(Exception ex)
                    {
                        Brio.Log.Warning(ex, $"Couldn't hide overworld object {i}");
                    }
                }
            }

            if(native->DrawObject == null)
                continue;

            var drawObject = native->DrawObject;

            if(drawObject->IsVisible)
                drawObject->IsVisible = false;

            // Weapons and other attached bits are separate models: hide them too.
            SetChildrenVisible((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)drawObject, false);
            SetWeaponsVisible(i, obj, false);
        }

        // Bring back anything whose box was just unticked (or that left the list).
        var toRestore = _toRestore; toRestore.Clear();
        foreach(var index in _hardHidden.Keys)
            if(!wanted.Contains(index)) toRestore.Add(index);
        foreach(var index in _softHidden.Keys)
            if(!wanted.Contains(index) && !toRestore.Contains(index)) toRestore.Add(index);
        foreach(var index in toRestore)
            RestoreOne(index);

        if(filter.StrayModels)
        {
            if(walkStrays)
                HideStrayModels();
        }
        else
            RestoreStrayModels();

        return _softHidden.Count;
    }

    /// <summary>Shows one object this service hid (if it's still the same object).</summary>
    private unsafe void RestoreOne(int index)
    {
        try
        {
            var obj = index < _objectTable.Length ? _objectTable[index] : null;

            if(_hardHidden.Remove(index, out var hardId) && obj is not null && obj.GameObjectId == hardId)
                _redrawService.EnableDraw(obj);

            _hiddenNative.Remove(index);
            if(_softHidden.Remove(index, out var soft) && obj is not null && obj.GameObjectId == soft.GameObjectId)
            {
                var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address;
                // Only bring back what was showing before we hid it (on whatever model they have now).
                if(soft.WasVisible && native != null && native->DrawObject != null)
                {
                    native->DrawObject->IsVisible = true;
                    SetChildrenVisible((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)native->DrawObject, true);
                }
                if(soft.WasVisible)
                    SetWeaponsVisible(index, obj, true);
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, $"Couldn't re-show overworld object {index}");
        }
    }

    // ---------- Stray models (weapons left floating, models with no owner) ----------

    private readonly HashSet<nint> _strayHidden = [];

    /// <summary>
    /// Hides every character-type model in the scene that doesn't belong to a GPose actor
    /// (yours and Brio's): leftover weapons of hidden players, NPC props and so on.
    /// </summary>
    private unsafe void HideStrayModels()
    {
        var keep = _keepSet; keep.Clear();
        // GPose's actors, plus your own overworld character (slot 0): the game handles its
        // visibility itself in GPose, and touching it showed a second copy of you afterwards.
        var slots = _slotList; slots.Clear(); slots.Add(0);
        for(int i = ActorTableHelpers.GPoseStart - 1; i <= ActorTableHelpers.GPoseEnd && i < _objectTable.Length; i++)
            slots.Add(i);
        foreach(var i in slots)
        {
            if(i >= _objectTable.Length || _clearedOthers.ContainsKey(i)) // Clear-scene-hidden copies aren't yours
                continue;
            var obj = _objectTable[i];
            if(obj is null)
                continue;
            var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address;
            if(native == null || native->DrawObject == null)
                continue;
            keep.Add((nint)native->DrawObject);

            if(obj is ICharacter character)
            {
                foreach(var slot in WeaponSlots)
                {
                    try
                    {
                        var data = global::Brio.Game.Actor.Extensions.CharacterExtensions.GetWeaponDrawObjectData(character, slot);
                        if(data != null && data->DrawData.DrawObject != null)
                            keep.Add((nint)data->DrawData.DrawObject);
                    }
                    catch { }
                }
            }
        }

        // Their skeletons too: emote props and held items hang on a skeleton, not in a weapon slot.
        var keepSkeletons = _keepSkeletons; keepSkeletons.Clear();
        foreach(var ptr in keep)
        {
            var cb = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)ptr;
            if(((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)cb)->GetObjectType() == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase && cb->Skeleton != null)
                keepSkeletons.Add((nint)cb->Skeleton);
        }

        // Where your actors and the hidden people stand (for effects floating loose in the world).
        var keptAt = _keptPositions; keptAt.Clear();
        var clearedPositions = _clearedPositionsTmp; clearedPositions.Clear();
        foreach(var i in slots)
        {
            if(i >= _objectTable.Length)
                continue;
            var o = _objectTable[i];
            if(o is null || o.Address == 0)
                continue;
            var at = ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)o.Address)->Position;
            if(_clearedOthers.ContainsKey(i))
                clearedPositions.Add(at);
            else
                keptAt.Add(at);
        }
        var hiddenAt = _hiddenPositions; hiddenAt.Clear();
        hiddenAt.AddRange(clearedPositions);
        foreach(var (index, nativePtr) in _hiddenNative)
        {
            if(_softHidden.ContainsKey(index) && nativePtr != 0 && index < _objectTable.Length && _objectTable[index] is { } ho && ho.Address == nativePtr)
                hiddenAt.Add(((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)nativePtr)->Position);
        }
        var underStray = _underStray; underStray.Clear();

        // With BillyDrop on, nothing but your own scene should show: every effect is hidden
        // unless it's on/around one of your actors (or a BillyBrio prop). Without BillyDrop the
        // world's own effects (torches, fountains...) stay, so only people's effects go.
        bool backdrop = global::Brio.Game.World.FlatBackgroundService.Instance?.WantsCreaturesHidden == true;
        bool allEffects = _configService.Configuration.Interface.HideAllOtherEffects;
        // One of them just went off: the world's own torches and fountains come back (whatever still has to go is hidden again below).
        if((_hadBackdrop && !backdrop) || (_hadAllEffects && !allEffects))
            RestoreEffects();
        (_hadBackdrop, _hadAllEffects) = (backdrop, allEffects);
        var propSpots = _propSpots; propSpots.Start(1f);
        _propAddresses.Clear();
        FillSpawned(propSpots);

        var world = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.World.Instance();
        if(world == null)
            return;
        FillCasters();

        var stack = _walkStack; stack.Clear();
        var seen = _walkSeen; seen.Clear();
        stack.Push((nint)world);
        int guard = 0;
        while(stack.Count > 0 && guard++ < 200000)
        {
            var parent = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)stack.Pop();
            bool parentIsStray = underStray.Contains((nint)parent);
            var first = parent->ChildObject;
            var obj = first;
            for(int n = 0; obj != null && n < 100000; n++)
            {
                if(obj->ChildObject != null && !seen.Add((nint)obj)) // (one without anything under it can't be walked twice)
                    break;

                var objType = obj->GetObjectType();
                if(objType == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.VfxObject)
                {
                    // Effects (modded emote glows, distortion...): hide the ones that belong to
                    // hidden people. Attached to one of them = theirs; floating loose = whoever
                    // it's sitting on.
                    // Its caster decides first (effects stuck to someone often have no real
                    // position of their own, so they sat at 0,0,0 and were never matched).
                    bool spawned = IsSpawnedEffect(obj, (nint)parent);
                    int owner = spawned ? -1 : EffectOwner(obj);
                    // "Hide all effects except my actors'": anything not clearly yours goes, unless
                    // it sits on a BillyBrio prop or right on one of your actors.
                    bool forceAll = allEffects && owner != -1 && !_propAddresses.Contains((nint)obj)
                        && !IsNearKeptActor(obj->Position, keptAt) && !propSpots.Any(obj->Position);
                    bool hideIt = !spawned && (forceAll || owner == 1 || (owner == 0 && (parentIsStray
                        || (backdrop
                            ? !_propAddresses.Contains((nint)obj) && !BelongsToYours(obj->Position, keptAt, hiddenAt, propSpots)
                            : IsNearHiddenPerson(obj->Position, keptAt, hiddenAt)))));
                    if(hideIt)
                    {
                        var vfx = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)obj;
                        if(vfx->IsVisible)
                        {
                            vfx->IsVisible = false;
                            _vfxHidden.Add((nint)obj);
                        }
                        // Particle effects (crafting sparkles, teleports...) keep drawing even when
                        // switched off; a fully transparent black tint makes them invisible.
                        if(_vfxHidden.Contains((nint)obj))
                            TintOut(obj);
                    }
                    if(obj->ChildObject != null)
                    {
                        if(parentIsStray)
                            underStray.Add((nint)obj);
                        stack.Push((nint)obj);
                    }
                }
                else if(objType == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase)
                {
                    // Held by one of your actors (an emote's spear, book, pen...): theirs, not a leftover.
                    // (It must also be right next to one of them: a dropped weapon of someone who was
                    // unloaded can still point at memory that is now one of your actors'.)
                    if(!keep.Contains((nint)obj) && IsAttachedToKept((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)obj, keep, keepSkeletons)
                        && IsNearKeptActor(obj->Position, keptAt))
                    {
                        LogKeptProp((nint)obj, obj->Position, keptAt);
                        if(_strayHidden.Remove((nint)obj))
                            ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)obj)->IsVisible = true; // hid it by mistake earlier
                    }
                    else if(!keep.Contains((nint)obj))
                    {
                        var drawObject = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)obj;
                        // Only models that were showing are ours to bring back later
                        // (already-hidden ones, like a removed or hidden actor's, stay hidden).
                        if(drawObject->IsVisible)
                        {
                            drawObject->IsVisible = false;
                            _strayHidden.Add((nint)obj);
                        }
                        if(obj->ChildObject != null)
                        {
                            underStray.Add((nint)obj); // whatever hangs off it isn't yours either
                            stack.Push((nint)obj);
                        }
                    }
                    // a kept actor: leave it and everything attached to it alone
                }
                else if(obj->ChildObject != null)
                {
                    if(parentIsStray)
                        underStray.Add((nint)obj);
                    stack.Push((nint)obj);
                }

                obj = obj->NextSiblingObject;
                if(obj == first)
                    break;
            }
        }
    }

    /// <summary>Within 4 m of one of your actors (held weapons and emote props are always that close).</summary>
    private static bool IsNearKeptActor(Vector3 at, List<Vector3> keptAt)
    {
        foreach(var p in keptAt)
            if(Vector3.DistanceSquared(at, p) <= 16f)
                return true;
        return false;
    }

    // Each kept prop is logged once per GPose session, so a stray that still slips through can be tracked down.
    private readonly HashSet<nint> _loggedKept = [];
    private void LogKeptProp(nint model, Vector3 at, List<Vector3> keptAt)
    {
        if(_loggedKept.Count >= 40 || !_loggedKept.Add(model))
            return;
        float nearest = float.MaxValue;
        foreach(var p in keptAt)
            nearest = MathF.Min(nearest, Vector3.Distance(at, p));
        Brio.Log.Debug($"[Hide] Kept a prop/weapon held by one of your actors ({nearest:0.0} m from them).");
    }

    private readonly List<Vector3> _keptPositions = [];
    private readonly List<Vector3> _hiddenPositions = [];
    private readonly HashSet<nint> _underStray = [];
    private readonly HashSet<nint> _vfxHidden = [];
    private bool _hadBackdrop, _hadAllEffects;
    private readonly Dictionary<nint, FFXIVClientStructs.FFXIV.Common.Math.Vector4> _vfxColors = [];

    /// <summary>Sets an effect's tint to fully transparent black (its own color is kept to put back).</summary>
    private unsafe void TintOut(FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object* obj)
    {
        if(obj->GetObjectType() != FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.VfxObject)
            return;
        var vfx = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.VfxObject*)obj;
        if(!_vfxColors.ContainsKey((nint)obj))
            _vfxColors[(nint)obj] = vfx->Color;
        var clear = vfx->Color;
        clear.X = 0f; clear.Y = 0f; clear.Z = 0f; clear.W = 0f;
        vfx->Color = clear;
    }

    private readonly global::Brio.Game.World.NearSpots _propSpots = new();
    private readonly HashSet<nint> _propAddresses = [];
    private readonly global::Brio.Game.World.NearSpots _furnitureSpots = new();

    /// <summary>What you spawned yourself with BillyBrio (objects, effects, furniture): never hidden here.</summary>
    private void FillSpawned(global::Brio.Game.World.NearSpots? spots)
    {
        _propAddresses.Clear();
        _furnitureSpots.Start(1f);
        if(!global::Brio.Brio.TryGetService<global::Brio.Game.WorldObjects.WorldObjectService>(out var worldObjects))
            return;
        foreach(var (address, position) in worldObjects.GetSpawnedObjectSpots())
        {
            spots?.Add(position);
            _propAddresses.Add(address);
        }
        foreach(var spot in worldObjects.GetSpawnedFurnitureSpots())
            _furnitureSpots.Add(spot);
    }

    /// <summary>
    /// An effect you spawned, or one that belongs to something you spawned. They start where your real
    /// character stands, and that one is often hidden, so they used to be taken for a hidden person's.
    /// </summary>
    private unsafe bool IsSpawnedEffect(FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object* obj, nint parent)
    {
        if(_propAddresses.Contains((nint)obj) || _propAddresses.Contains(parent))
            return true;
        return _furnitureSpots.Count > 0 && EffectOwner(obj) == 0 && _furnitureSpots.Any(obj->Position);
    }

    /// <summary>
    /// BillyDrop on: an effect that's yours. Within 8 m of one of your actors (big wings and
    /// auras reach far) and not closer to a hidden person, or sitting on a BillyBrio prop.
    /// </summary>
    private static bool BelongsToYours(Vector3 at, List<Vector3> keptAt, List<Vector3> hiddenAt, global::Brio.Game.World.NearSpots propSpots)
    {
        if(propSpots.Any(at))
            return true;
        float nearestKept = float.MaxValue;
        foreach(var p in keptAt)
            nearestKept = MathF.Min(nearestKept, Vector3.DistanceSquared(at, p));
        if(nearestKept > 64f)
            return false;
        foreach(var p in hiddenAt)
            if(Vector3.DistanceSquared(at, p) < nearestKept)
                return false;
        return true;
    }

    /// <summary>An effect within 10 m of a hidden person (modded effects can sit well away from
    /// them), and closer to them than to any of your actors.</summary>
    private static bool IsNearHiddenPerson(Vector3 at, List<Vector3> keptAt, List<Vector3> hiddenAt)
    {
        if(hiddenAt.Count == 0)
            return false;
        float nearestHidden = float.MaxValue;
        foreach(var p in hiddenAt)
            nearestHidden = MathF.Min(nearestHidden, Vector3.DistanceSquared(at, p));
        if(nearestHidden > 100f)
            return false;
        foreach(var p in keptAt)
            if(Vector3.DistanceSquared(at, p) <= nearestHidden)
                return false;
        return true;
    }

    /// <summary>Shows the effects we hid that are still in the scene.</summary>
    private unsafe void RestoreEffects()
    {
        if(_vfxHidden.Count == 0)
            return;
        var world = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.World.Instance();
        if(world != null)
        {
            var stack = new Stack<nint>();
            var seen = new HashSet<nint>();
            stack.Push((nint)world);
            int guard = 0;
            while(stack.Count > 0 && guard++ < 200000)
            {
                var parent = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)stack.Pop();
                var first = parent->ChildObject;
                var obj = first;
                for(int n = 0; obj != null && n < 100000; n++)
                {
                    if(obj->ChildObject != null && !seen.Add((nint)obj))
                        break;
                    if(_vfxHidden.Contains((nint)obj))
                    {
                        ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)obj)->IsVisible = true;
                        if(_vfxColors.TryGetValue((nint)obj, out var color) && obj->GetObjectType() == FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.VfxObject)
                            ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.VfxObject*)obj)->Color = color;
                    }
                    if(obj->ChildObject != null)
                        stack.Push((nint)obj);
                    obj = obj->NextSiblingObject;
                    if(obj == first)
                        break;
                }
            }
        }
        _vfxHidden.Clear();
        _vfxColors.Clear();
    }

    private readonly HashSet<nint> _keepSkeletons = [];

    /// <summary>
    /// Is this model attached (directly or through a chain, e.g. prop -> weapon -> actor) to one
    /// of the actors we keep? Weapons and emote props record the skeleton they hang on.
    /// </summary>
    private static unsafe bool IsAttachedToKept(FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase* model, HashSet<nint> keep, HashSet<nint> keepSkeletons)
    {
        var current = model;
        for(int depth = 0; depth < 4 && current != null; depth++)
        {
            var attach = &current->Attach;
            if(attach->ExecuteType is not (3 or 4))
                return false;

            var target = attach->TargetSkeleton;
            var owner = (nint)attach->OwnerSkeleton; // a skeleton (type 4) or a character (type 3)
            if(target != null && keepSkeletons.Contains((nint)target))
                return true;
            if(owner != 0 && (keepSkeletons.Contains(owner) || keep.Contains(owner)))
                return true;

            // Hanging on something else that might itself hang on a kept actor.
            current = target != null ? target->Owner : null;
            if(current != null && keep.Contains((nint)current))
                return true;
        }
        return false;
    }

    private unsafe void RestoreStrayModels()
    {
        RestoreEffects();
        if(_strayHidden.Count == 0)
            return;

        // Models that still belong to something in the game (a character's body, its weapons,
        // and whatever hangs off them). Anything else is a leftover: an old copy from a redraw,
        // a removed actor's model... Those stay hidden, or they'd show up as ghost duplicates
        // that nothing can hide or remove.
        var owned = new HashSet<nint>();
        for(int i = 0; i < _objectTable.Length; i++)
        {
            var o = _objectTable[i];
            if(o is null)
                continue;
            var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)o.Address;
            if(native == null || native->DrawObject == null)
                continue;
            owned.Add((nint)native->DrawObject);
            if(o is ICharacter character)
            {
                foreach(var slot in WeaponSlots)
                {
                    try
                    {
                        var data = global::Brio.Game.Actor.Extensions.CharacterExtensions.GetWeaponDrawObjectData(character, slot);
                        if(data != null && data->DrawData.DrawObject != null)
                            owned.Add((nint)data->DrawData.DrawObject);
                    }
                    catch { }
                }
            }
        }

        var world = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.World.Instance();
        if(world != null)
        {
            // Only touch objects that are still in the scene.
            var stack = new Stack<(nint Node, bool UnderOwned)>();
            var seen = new HashSet<nint>();
            stack.Push(((nint)world, false));
            int guard = 0;
            while(stack.Count > 0 && guard++ < 200000)
            {
                var (parentPtr, parentOwned) = stack.Pop();
                var parent = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)parentPtr;
                var first = parent->ChildObject;
                var obj = first;
                for(int n = 0; obj != null && n < 100000; n++)
                {
                    if(obj->ChildObject != null && !seen.Add((nint)obj))
                        break;
                    bool isOwned = parentOwned || owned.Contains((nint)obj);
                    if(isOwned && _strayHidden.Contains((nint)obj))
                        ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)obj)->IsVisible = true;
                    if(obj->ChildObject != null)
                        stack.Push(((nint)obj, isOwned));
                    obj = obj->NextSiblingObject;
                    if(obj == first)
                        break;
                }
            }
        }

        _strayHidden.Clear();
    }

    private static readonly global::Brio.Game.Actor.Appearance.ActorEquipSlot[] WeaponSlots =
    [
        global::Brio.Game.Actor.Appearance.ActorEquipSlot.MainHand,
        global::Brio.Game.Actor.Appearance.ActorEquipSlot.OffHand,
        global::Brio.Game.Actor.Appearance.ActorEquipSlot.Prop,
    ];

    // Weapons: switched off with the game's own "hide weapon" flag (the same one
    // Brio's appearance editor uses), remembering how each one was.
    private readonly Dictionary<(int Index, int Slot), bool> _weaponWasHidden = [];

    private unsafe void SetWeaponsVisible(int index, IGameObject obj, bool visible)
    {
        if(obj is not ICharacter character)
            return;

        for(int s = 0; s < WeaponSlots.Length; s++)
        {
            try
            {
                var data = global::Brio.Game.Actor.Extensions.CharacterExtensions.GetWeaponDrawObjectData(character, WeaponSlots[s]);
                if(data == null)
                    continue;

                var key = (index, s);
                if(!visible)
                {
                    if(!_weaponWasHidden.ContainsKey(key))
                        _weaponWasHidden[key] = data->IsHidden;
                    data->IsHidden = true;
                    if(data->DrawData.DrawObject != null)
                        ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)data->DrawData.DrawObject)->IsVisible = false;
                }
                else if(_weaponWasHidden.TryGetValue(key, out var was))
                {
                    data->IsHidden = was;
                    if(!was && data->DrawData.DrawObject != null)
                        ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)data->DrawData.DrawObject)->IsVisible = true;
                    _weaponWasHidden.Remove(key);
                }
            }
            catch
            {
                // no weapon in this slot
            }
        }
    }

    private static unsafe void SetChildrenVisible(FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object* parent, bool visible)
    {
        var first = parent->ChildObject;
        var child = first;
        for(int n = 0; child != null && n < 32; n++)
        {
            ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject*)child)->IsVisible = visible;
            child = child->NextSiblingObject;
            if(child == first)
                break;
        }
    }

    /// <summary>Makes everything <see cref="SoftHideAll"/> hid visible again.</summary>
    public unsafe void SoftRestoreAll()
    {
        var all = new List<int>(_hardHidden.Keys);
        foreach(var index in _softHidden.Keys)
            if(!all.Contains(index)) all.Add(index);
        foreach(var index in all)
            RestoreOne(index);

        _hardHidden.Clear();
        _softHidden.Clear();
        _hiddenNative.Clear();
        _weaponWasHidden.Clear();
        RestoreStrayModels();
    }

    public int SoftHiddenCount => _softHidden.Count;

    /// <summary>Shows everything this service hid.</summary>
    public void RestoreAll()
    {
        if(_hidden.Count == 0)
            return;

        foreach(var (index, gameObjectId) in _hidden)
        {
            try
            {
                var obj = _objectTable[index];

                // Make sure the slot still holds the same object before showing it.
                if(obj is not null && obj.GameObjectId == gameObjectId)
                    _redrawService.EnableDraw(obj);
            }
            catch(Exception ex)
            {
                Brio.Log.Warning(ex, $"Couldn't re-show overworld object {index}");
            }
        }

        Brio.Log.Info($"Restored {_hidden.Count} overworld characters.");
        _hidden.Clear();
    }

    // Everyone hidden this GPose session who was showing: checked again after GPose ends.
    private readonly HashSet<ulong> _hiddenThisSession = [];

    /// <summary>
    /// Safety sweep a couple of seconds after GPose ends: anyone BillyBrio hid this session who
    /// is still invisible (and that the game wants drawn) is switched back on.
    /// </summary>
    private unsafe void SweepAfterGPose()
    {
        if(_gPoseService.IsGPosing || _hiddenThisSession.Count == 0)
            return;
        int fixedCount = 0;
        for(int i = 0; i < _objectTable.Length; i++)
        {
            var obj = _objectTable[i];
            if(obj is null || obj.Address == 0 || !_hiddenThisSession.Contains(obj.GameObjectId))
                continue;
            var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address;
            if(native->RenderFlags != 0 || native->DrawObject == null || native->DrawObject->IsVisible)
                continue;
            native->DrawObject->IsVisible = true;
            SetChildrenVisible((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)native->DrawObject, true);
            fixedCount++;
        }
        _hiddenThisSession.Clear();
        if(fixedCount > 0)
            Brio.Log.Info($"[Hide] After GPose: brought back {fixedCount} people who were still hidden.");
    }

    private void OnGPoseStateChange(bool newState)
    {
        if(newState == false)
            _framework.RunOnTick(SweepAfterGPose, TimeSpan.FromSeconds(2));
        else
            _hiddenThisSession.Clear();

        _clearedOthers.Clear(); // they're gone with GPose
        s_clearedIds.Clear();
        if(newState == false)
        {
            foreach(var (effect, color) in _clearedVfx)
            {
                _vfxHidden.Add(effect);
                _vfxColors.TryAdd(effect, color);
            }
            _clearedVfx.Clear();
            SoftRestoreAll();
            RestoreAll();
        }
        else
        {
            _loggedKept.Clear();
            _gposeStarted.Restart();
            _gposeActorReady = false;
            _gposeActorSeenFrames = 0;
            Brio.Log.Info("[BillyBrio] GPose started.");
        }
    }

    // ---------- Entering GPose gently ----------
    // GPose's black fade waits until your GPose character has loaded. Switching off everyone's
    // drawing at that moment (100+ people in a busy area, all in one frame, with the game
    // trying to bring them back) floods the game's loading and left you on a long black screen.
    // So: until your GPose character is ready, people are only hidden with the free invisible
    // flag; after that, the full switch-off happens a few people per frame.

    private readonly System.Diagnostics.Stopwatch _gposeStarted = System.Diagnostics.Stopwatch.StartNew();
    private bool _gposeActorReady;
    private int _gposeActorSeenFrames;
    private int _hardHideBudget;
    private const int HardHidesPerFrame = 6;

    private unsafe bool GPoseActorReady()
    {
        if(_gposeActorReady)
            return true;

        bool drawn = false;
        if(ActorTableHelpers.GPoseStart < _objectTable.Length && _objectTable[ActorTableHelpers.GPoseStart] is { } me && me.Address != 0)
        {
            var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)me.Address;
            drawn = native->DrawObject != null && native->DrawObject->IsVisible && native->RenderFlags == 0;
        }
        _gposeActorSeenFrames = drawn ? _gposeActorSeenFrames + 1 : 0;

        // Drawn steadily for a moment, or (just in case) 15 seconds have passed.
        if(_gposeActorSeenFrames >= 20 || _gposeStarted.Elapsed.TotalSeconds > 15)
        {
            _gposeActorReady = true;
            Brio.Log.Info($"[BillyBrio] GPose: your character was ready {_gposeStarted.Elapsed.TotalSeconds:0.0}s after GPose started{(_gposeActorSeenFrames >= 20 ? "" : " (gave up waiting)")}.");
        }
        return _gposeActorReady;
    }

    public void Dispose()
    {
        _gPoseService.OnGPoseStateChange -= OnGPoseStateChange;
        _framework.Update -= OnFrameworkUpdate;
        global::Brio.Game.Posing.SkeletonService.LateFrame -= LateHide;
        UpdateMute(false);
        SoftRestoreAll();
        RestoreAll();
    }
}

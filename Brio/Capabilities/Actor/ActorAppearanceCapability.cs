using Brio.API;
using Brio.Config;
using Brio.Core;
using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Entities.Core;
using Brio.Files;
using Brio.Game.Actor;
using Brio.Game.Actor.Appearance;
using Brio.Game.Actor.Extensions;
using Brio.Game.Actor.Interop;
using Brio.Game.Core;
using Brio.Game.GPose;
using Brio.Game.Types;
using Brio.IPC;
using Brio.MCDF.Game.Services;
using Brio.Resources;
using Brio.UI.Widgets.Actor;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using Glamourer.Api.Enums;
using System;
using System.Text;
using System.Threading.Tasks;

namespace Brio.Capabilities.Actor;

public class ActorAppearanceCapability : ActorCharacterCapability
{
    private readonly ActorAppearanceService _actorAppearanceService;
    private readonly TargetService _targetService;
    private readonly PenumbraService _penumbraService;
    private readonly CustomizePlusService _customizePlusService;
    private readonly GlamourerService _glamourerService;

    private readonly CharacterHandlerService _characterHandlerService;
    private readonly EntityManager _entityManager;

    private readonly GPoseService _gposeService;
    private readonly IFramework _framework;
    private readonly MCDFService _mCDFService;

    public string CurrentCollection => _penumbraService.GetCollectionForObject(Character);
    public PenumbraService PenumbraService => _penumbraService;

    public bool IsCollectionOverridden { get; private set; }
    private Guid? _oldCollection = null; // null: Penumbra had none just for them

    public bool IsDesignOverridden;
    public bool IsProfileOverridden;

    public (string? data, Guid? id) CurrentDesign { get; set; } = ("None", null);
    public GlamourerService GlamourerService => _glamourerService;


    public (string? name, Guid? id) SelectedDesign { get; set; } = ("None", null);
    public (string? data, Guid? id) CurrentProfile => _customizePlusService.GetActiveProfile(Character);
    public CustomizePlusService CustomizePlusService => _customizePlusService;


    private ActorAppearance? _originalAppearance = null;
    public bool IsAppearanceOverridden => _originalAppearance.HasValue || HasMCDF || IsDesignOverridden || IsProfileOverridden | IsCollectionOverridden;

    public bool HasPenumbraIntegration => _penumbraService.IsAvailable;
    public bool HasGlamourerIntegration => _glamourerService.IsAvailable;
    public bool HasCustomizePlusIntegration => _customizePlusService.IsAvailable;

    public ActorAppearance CurrentAppearance => _actorAppearanceService.GetActorAppearance(Character);

    public ActorAppearance OriginalAppearance => _originalAppearance ?? CurrentAppearance;

    public ModelShaderOverride _modelShaderOverride = new();

    public unsafe bool IsHuman => Character.GetHuman() != null;

    public bool CanTint => _actorAppearanceService.CanTint;

    public bool HasMCDF { get; set; }

    // BillyBrio: the .mcdf file this actor was loaded from, so scenes can load it again.
    public string? McdfPath { get; set; }
    public bool CanMCDF => _mCDFService.IsIPCAvailable;
    public bool IsSelf => _targetService.IsSelf(GameObject);

    public bool IsAnyMCDFLoading => _mCDFService.IsApplyingMCDF;

    public bool IsHidden => CurrentAppearance.ExtendedAppearance.Transparency == 0;

    public ActorAppearanceCapability(ActorEntity parent, CharacterHandlerService characterHandlerService, EntityManager entityManager, MCDFService mCDFService, IFramework framework, ActorAppearanceService actorAppearanceService,
        CustomizePlusService customizePlusService, PenumbraService penumbraService, TargetService targetService, GlamourerService glamourerService,
        GPoseService gPoseService) : base(parent)
    {
        _actorAppearanceService = actorAppearanceService;
        _penumbraService = penumbraService;
        _glamourerService = glamourerService;
        _gposeService = gPoseService;
        _customizePlusService = customizePlusService;
        _framework = framework;
        _entityManager = entityManager;
        _mCDFService = mCDFService;
        _targetService = targetService;
        _characterHandlerService = characterHandlerService;

        Widget = new ActorAppearanceWidget(this);

        _gposeService.OnGPoseStateChange += OnGPoseStateChanged;
        _penumbraService.OnPenumbraRedraw += OnPenumbraRedraw;
        _glamourerService.OnGlamourerStateFinalized += OnGlamourerStateFinalized;

        SetSelectedProfile();
    }

    //

    public (bool Has, Guid Id) HasDesignOverride()
    {
        if(IsDesignOverridden && CurrentDesign.id.HasValue)
        {
            return (true, CurrentDesign.id.Value);
        }

        return (false, Guid.Empty);
    }
    public string GetCurrentDesign()
    {
        return _glamourerService.GetState(Character);
    }

    public (bool Has, Guid Id) HasProfileOverride()
    {
        if(IsProfileOverridden && CurrentProfile.id.HasValue)
        {
            return (true, CurrentProfile.id.Value);
        }

        var data = _customizePlusService.GetActiveProfile(Character);
        if(data.Item2 is not null)
        {
            return (true, data.Item2.Value);
        }

        return (false, Guid.Empty);
    }

    public (bool Has, Guid Id) HasClollectionOverride()
    {
        var collection = _penumbraService.GetCollectionGuidForObject(Character);
        if(collection is not null)
        {
            return (true, collection.Value);
        }

        return (false, Guid.Empty);
    }

    //

    /// <summary>
    /// BillyBrio: an MCDF can't go on your own character, so it gets a new actor instead
    /// (importing one with your own character selected used to do nothing, without a word).
    /// </summary>
    private async Task<BrioApiResult> LoadMCDFOnNewActor(string path)
    {
        ICharacter? spawned = null;
        bool ok = await _framework.RunOnFrameworkThread(() =>
            Brio.TryGetService<ActorSpawnService>(out var spawner) && spawner.CreateCharacter(out spawned, disableSpawnCompanion: true));
        if(!ok || spawned is null)
        {
            Brio.NotifyError("MCDFs can't go on your own character, and a new actor couldn't be spawned for it.");
            return BrioApiResult.UnknownError;
        }

        var actor = spawned;
        await _framework.RunUntilSatisfied(() => ReadyToDraw(actor), (_) => { }, 100, dontStartFor: 2);

        var capability = await _framework.RunOnFrameworkThread(() =>
        {
            if(!_entityManager.TryGetEntity<ActorEntity>(new EntityId(actor), out var entity)
                || !entity.TryGetCapability<ActorAppearanceCapability>(out var found))
                return null;
            if(ConfigurationService.Instance.Configuration.Library.UseFilenameAsActorName)
                entity.FriendlyName = System.IO.Path.GetFileNameWithoutExtension(path);
            _entityManager.SetSelectedEntity(actor);
            return found;
        });
        if(capability is null)
        {
            Brio.NotifyError("The new actor for the MCDF went missing. Try again!");
            return BrioApiResult.UnknownError;
        }

        Brio.Log.Info($"[MCDF] Your own character was selected, so {System.IO.Path.GetFileName(path)} goes on a new actor.");
        Brio.NotifyInfo("MCDFs can't go on your own character, so it's loading on a new actor.");
        return await capability.LoadMCDF(path, newActorIfSelf: false);
    }

    private static unsafe bool ReadyToDraw(ICharacter actor) => actor.IsValid() && actor.Native()->IsReadyToDraw();

    /// <summary>
    /// BillyBrio: a native GPose copy and the real person are one and the same to Glamourer, Penumbra and
    /// Customize+: changing one there would change the other too, also after GPose.
    /// </summary>
    private bool IsYoinked()
    {
        if(YoinkService.Instance?.IsCopy(GameObject) != true)
            return false;
        Brio.PopToast("This GPose copy shares its appearance with the original player. To edit it separately, load their saved MCDF on a new actor.", "BillyBrio", Dalamud.Interface.ImGuiNotification.NotificationType.Warning);
        return true;
    }

    public async Task<BrioApiResult> LoadMCDF(string path, bool newActorIfSelf = true)
    {
        if(await _framework.RunOnFrameworkThread(IsYoinked))
            return BrioApiResult.UnknownError;

        bool applied;
        bool started = false;
        try
        {
            if(_mCDFService.IsApplyingMCDF)
            {
                Brio.NotifyError("Another MCDF is loading, Please wait for it to finish.");
                return BrioApiResult.IsApplyingMCDF;
            }

            if(newActorIfSelf && await _framework.RunOnFrameworkThread(() => IsSelf))
                return await LoadMCDFOnNewActor(path);

            var load = _mCDFService.TryLoadAndApplyAsync(GameObject, path);
            if(load is null)
                return BrioApiResult.IsApplyingMCDF;

            started = true;
            Entity.LoadingDescription = "Loading MCDF...";
            Entity.IsLoading = true;
            applied = await load;

            if(applied)
            {
                HasMCDF = true;
                McdfPath = path;
            }
            else
            {
                await _framework.RunOnFrameworkThread(() =>
                {
                    var name = GameObject.IsValid() ? Entity.FriendlyName : "the missing actor";
                    Brio.Log.Warning($"[MCDF] The file wasn't applied to {(global::Brio.Services.ProblemReport.Who(name))}.");
                    Brio.NotifyError($"The MCDF couldn't be put on {name}. Try it on a spawned actor.");
                });
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "Exception while Loading MCDF");
            Brio.NotifyError("MCDF Loading failed! Try again!");

            return BrioApiResult.UnknownError;
        }
        finally
        {
            if(started) Entity.IsLoading = false;
        }

        return applied ? BrioApiResult.Success : BrioApiResult.UnknownError;
    }

    public async Task<BrioApiResult> SaveMcdf(string path, string dis)
    {
        try
        {
            Entity.LoadingDescription = "Saving MCDF...";
            Entity.IsLoading = true;
            return await _mCDFService.SaveMCDF(path, dis, GameObject)
                ? BrioApiResult.Success : BrioApiResult.UnknownError;
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "Exception while saving MCDF");
            Brio.NotifyError("MCDF Export failed! Try again!");

            return BrioApiResult.UnknownError;
        }
        finally
        {
            Entity.IsLoading = false;
        }
    }

    public void SetCollection(Guid collection)
    {
        if(IsYoinked())
            return;

        if(IsCollectionOverridden && collection == _oldCollection)
        {
            ResetCollection();
            return;
        }

        try
        {
            if(!UseCollection(collection))
            {
                Brio.NotifyError("Penumbra didn't take the new collection. Try again in a moment.");
                return;
            }

            _ = _actorAppearanceService.Redraw(Character, HasMCDF);
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "Couldn't change the Penumbra collection.");
            Brio.NotifyError("Penumbra didn't take the new collection. Try again in a moment.");
        }
    }
    // Remembers what Penumbra had for them, so it's put back after GPose. Otherwise the next "Brio One" would still wear it.
    internal bool UseCollection(Guid collection)
    {
        if(!_penumbraService.SetCollectionForObject(Character, collection, out var old))
            return false;
        if(!IsCollectionOverridden && old != collection)
            (IsCollectionOverridden, _oldCollection) = (true, old);
        return true;
    }

    public void ResetCollection(bool redraw = true)
    {
        if(IsCollectionOverridden)
        {
            try
            {
                _penumbraService.SetCollectionForObject(Character, _oldCollection, out _);
                (IsCollectionOverridden, _oldCollection) = (false, null);
                if(redraw)
                    _ = _actorAppearanceService.Redraw(Character, HasMCDF);
            }
            catch(Exception ex)
            {
                Brio.Log.Error(ex, "Couldn't put the Penumbra collection back.");
            }
        }
    }

    public void SetDesign(Guid design)
    {
        if(IsYoinked())
            return;

        IsDesignOverridden = true;
        CurrentDesign = (null, design);
        _ = _glamourerService.ApplyDesign(design, Character);
    }
    public void ResetDesign(bool checkResetLock = true)
    {
        if(IsDesignOverridden)
        {
            HasMCDF = false;
            McdfPath = null;
            IsDesignOverridden = false;
            _glamourerService.RevertCharacter(Character);

            if(checkResetLock && _glamourerService.CheckForLock(Character))
            {
                ResetCollection();
                ResetProfile(false);
            }
        }
    }
    public void SetProfile(string data)
    {
        if(IsYoinked())
            return;

        IsProfileOverridden = true;

        _customizePlusService.SetProfile(Character, data);
    }
    public void ResetProfile(bool checkResetLock = true)
    {
        if(IsProfileOverridden)
        {
            IsProfileOverridden = false;
            _customizePlusService.RemoveTemporaryProfile(Character);

            if(checkResetLock && _glamourerService.CheckForLock(Character))
            {
                ResetCollection();
                ResetDesign(false);
            }

            SetSelectedProfile();
        }
    }
    public Guid? GetActiveProfile()
    {
        return _customizePlusService.GetActiveProfile(Character).Item2;
    }
    public void SetSelectedProfile()
    {
        var profiles = _customizePlusService.GetProfiles();

        var activeProfile = GetActiveProfile();
        if(activeProfile is not null)
        {
            // One that isn't in your list (from a sync plugin, or only for now) had no name: then this was looked up again in every frame.
            SelectedDesign = ("Not one of yours", activeProfile.Value);
            foreach(IPCProfileDataTuple item in profiles)
            {
                if(item.UniqueId == activeProfile.Value)
                {
                    SelectedDesign = (item.Name, activeProfile.Value);
                }
            }
        }
        else
        {
            SelectedDesign = ("None", null);
        }
    }
    public void SetProfileToNone(bool force = false)
    {
        var profile = _customizePlusService.GetActiveProfile(Character);

        if(profile.Item1 is null && force is false)
        {
            ResetProfile();
        }
        else
        {
            SetProfile("{}"); // an empty profile, in plain JSON (it used to be encoded, and Customize+ threw it away)
        }
    }

    public async void SetAppearanceAsTask(ActorAppearance appearance, AppearanceImportOptions options)
    {
        // Nobody waits for this one: an error in here would close the whole game.
        try
        {
            await SetAppearance(appearance, options);
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "Couldn't change the appearance.");
            Brio.NotifyError("Couldn't change that character's appearance.");
        }
    }

    public async Task SetAppearance(ActorAppearance appearance, AppearanceImportOptions options, bool forceRedaw = false)
    {
        Brio.Log.Debug($"Setting appearance for gameobject {GameObject.ObjectIndex}...");

        _originalAppearance ??= _actorAppearanceService.GetActorAppearance(Character);
        _ = await _actorAppearanceService.SetCharacterAppearance(Character, appearance, options, forceRedaw);

        // Hiding someone or changing their clothes leaves your own skin, hair and eye colors alone.
        if(options.HasFlag(AppearanceImportOptions.Shaders) || !options.HasFlag(AppearanceImportOptions.Customize))
        {
            ApplyShaderOverride();
        }
        else
        {
            _modelShaderOverride.Reset();
        }

        Brio.Log.Debug($"Appearance set for gameobject {GameObject.ObjectIndex}.");
    }

    public void ImportAppearance(string file, AppearanceImportOptions options)
    {
        AnamnesisCharaFile? doc = null;
        try
        {
            doc = ResourceProvider.Instance.GetFileDocument<AnamnesisCharaFile>(file);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "Couldn't read the character appearance file.");
        }
        if(doc is null || (doc.Race == 0 && doc.ModelType == 0))
        {
            Brio.NotifyError("Invalid character appearance file.");
            return;
        }

        _ = SetAppearance(doc, options);
    }

    public unsafe void ExportAppearance(string file)
    {
        var currentAppearance = CurrentAppearance;
        BrioHuman.ShaderParams* shaders = Character.GetShaderParams();

        ActorAppearanceExtended actor = new() { Appearance = currentAppearance };
        if(shaders != null)
        {
            actor.ShaderParams = *shaders;
        }

        AnamnesisCharaFile appearance = actor;
        ResourceProvider.Instance.SaveFileDocument(file, appearance);
    }

    public Task MakeHuman() => SetAppearance(new ActorAppearanceUnion(SpecialAppearances.DefaultHumanEventNpc), AppearanceImportOptions.All);

    public PoseMetaData GetPoseMetaData()
    {
        var appearance = _actorAppearanceService.GetActorAppearance(Character);
        return new PoseMetaData
        (
            appearance.ModelCharaId,
            DataPathResolver.ToDataPath(appearance.Customize.Tribe, appearance.Customize.Gender, false).ToString(),
            appearance.Customize.FaceType
        );
    }

    public Task RemoveAllEquipment()
    {
        //

        var appearance = _actorAppearanceService.GetActorAppearance(Character);
        appearance.Equipment = new ActorEquipment();
        appearance.Weapons.MainHand = SpecialAppearances.EmperorsMainHand;
        appearance.Weapons.OffHand = SpecialAppearances.EmperorsOffHand;
        appearance.Facewear = 0;
        return SetAppearance(appearance, AppearanceImportOptions.Gear);
    }

    public Task ApplySmallclothes()
    {
        var appearance = _actorAppearanceService.GetActorAppearance(Character);
        appearance.Equipment = ActorEquipment.Smallclothes();
        appearance.Weapons.MainHand = SpecialAppearances.EmperorsMainHand;
        appearance.Weapons.OffHand = SpecialAppearances.EmperorsOffHand;
        appearance.Facewear = 0;
        return SetAppearance(appearance, AppearanceImportOptions.Gear);
    }

    public Task ApplyInvisibleClothes()
    {
        var appearance = _actorAppearanceService.GetActorAppearance(Character);
        appearance.Equipment = ActorEquipment.Invisible();
        appearance.Facewear = 0;
        return SetAppearance(appearance, AppearanceImportOptions.Gear);
    }

    public Task ToggleHide()
    {
        var appearance = _actorAppearanceService.GetActorAppearance(Character);

        return appearance.ExtendedAppearance.Transparency == 0 ? Show() : Hide();
    }

    private float _alphaBeforeHiding = 1f; // someone half see-through comes back half see-through

    public Task Hide()
    {
        var appearance = _actorAppearanceService.GetActorAppearance(Character);
        if(appearance.ExtendedAppearance.Transparency > 0f)
            _alphaBeforeHiding = appearance.ExtendedAppearance.Transparency;
        appearance.ExtendedAppearance.Transparency = 0f;
        return SetAppearance(appearance, AppearanceImportOptions.ExtendedAppearance);
    }

    public Task Show()
    {
        var appearance = _actorAppearanceService.GetActorAppearance(Character);
        if(appearance.ExtendedAppearance.Transparency > 0f)
            return Task.CompletedTask; // showing already
        appearance.ExtendedAppearance.Transparency = _alphaBeforeHiding;
        return SetAppearance(appearance, AppearanceImportOptions.ExtendedAppearance);
    }

    public Task ApplyEmperors()
    {
        var appearance = _actorAppearanceService.GetActorAppearance(Character);
        appearance.Equipment = ActorEquipment.Emperors();
        appearance.Weapons.MainHand = SpecialAppearances.EmperorsMainHand;
        appearance.Weapons.OffHand = SpecialAppearances.EmperorsOffHand;
        appearance.Facewear = 0;
        return SetAppearance(appearance, AppearanceImportOptions.Gear);
    }

    public async Task Redraw()
    {
        await _actorAppearanceService.Redraw(Character, HasMCDF);

        ApplyShaderOverride();

        return;
    }

    public async Task ResetAppearance()
    {
        if(HasMCDF)
        {
            _ = _characterHandlerService.Revert(GameObject);
            HasMCDF = false;
            McdfPath = null;
        }
        else
        {
            ResetDesign();
            ResetCollection();
            ResetProfile();
        }

        _modelShaderOverride.Reset();
        if(_originalAppearance.HasValue)
        {
            var oldAppearance = _originalAppearance.Value;
            _originalAppearance = null;
            await _actorAppearanceService.SetCharacterAppearance(Character, oldAppearance, AppearanceImportOptions.All, true);
        }
    }

    public unsafe void AttachWeapon()
    {
        _framework.RunOnTick(() =>
        {
            if(!Entity.IsAttached || !Character.IsValid())
                return; // removed in the meantime
            Character.Native()->Timeline.TimelineSequencer.PlayTimeline(5616);
        }, delayTicks: 5);
    }

    public Task SetProp(WeaponModelId modelId)
    {
        var appearance = _actorAppearanceService.GetActorAppearance(Character);
        appearance.Weapons.MainHand = modelId;
        return SetAppearance(appearance, AppearanceImportOptions.Weapon);
    }

    public WeaponModelId GetProp()
    {
        var appearance = _actorAppearanceService.GetActorAppearance(Character);
        return appearance.Weapons.MainHand;
    }

    private unsafe void ApplyShaderOverride()
    {
        var shaders = Character.GetShaderParams();
        if(shaders != null)
        {
            _modelShaderOverride.Apply(ref *shaders);
        }
    }

    private void OnGPoseStateChanged(bool newState)
    {
        if(newState)
            return;

        ResetCollection(redraw: !GameObject.IsGPose()); // (GPose's own actors are about to go)
        ResetProfile();
        _ = ResetAppearance();
    }

    private void OnGlamourerStateFinalized(nint actorAddress, StateFinalizationType type)
    {
        if(actorAddress != Character.Address)
            return;

        //_originalAppearance = _actorAppearanceService.GetActorAppearance(Character);

        //CurrentDesign = (_glamourerService.GetState(Character), Guid.Empty);
    }
    private void OnPenumbraRedraw(int gameObjectId)
    {
        if(Character.ObjectIndex == gameObjectId && IsAppearanceOverridden)
            _ = SetAppearance(CurrentAppearance, AppearanceImportOptions.All);
    }

    public override void Dispose()
    {
        _gposeService.OnGPoseStateChange -= OnGPoseStateChanged;
        _penumbraService.OnPenumbraRedraw -= OnPenumbraRedraw;
        _glamourerService.OnGlamourerStateFinalized -= OnGlamourerStateFinalized;

        ResetCollection(redraw: !GameObject.IsGPose()); // (GPose's own actors are about to go)
        ResetProfile();
        _ = ResetAppearance();
        base.Dispose();
    }
}

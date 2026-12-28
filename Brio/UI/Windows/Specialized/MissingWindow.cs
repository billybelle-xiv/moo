using Brio.Capabilities.Actor;
using Brio.Config;
using Brio.Game.GPose;
using Brio.IPC;
using Brio.Services;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;

namespace Brio.UI.Windows.Specialized;

/// <summary>BillyBrio "What's missing?": opens after a scene that couldn't find everything it needs.</summary>
public class MissingWindow : Window
{
    private readonly GPoseService _gPose;
    private readonly SceneService _scenes;
    private readonly PenumbraService _penumbra;
    private readonly CustomizePlusService _customizePlus;
    private int _shown;

    // Asked once in a while, not every frame.
    private List<(Guid Id, string Name)> _collections = [];
    private List<(Guid Id, string Name)> _profiles = [];
    private long _listsAt = -100000;
    private string _search = "";

    private static readonly Vector4 s_warm = new(0.95f, 0.62f, 0.25f, 1f);
    private static readonly Vector4 s_good = new(0.55f, 0.85f, 0.55f, 1f);

    public MissingWindow(GPoseService gPose, SceneService scenes, PenumbraService penumbra, CustomizePlusService customizePlus)
        : base("What's missing?###billybrio_missing_window", ImGuiWindowFlags.NoCollapse)
    {
        Namespace = "billybrio_missing_namespace";
        AllowBackgroundBlur = false;
        Size = new Vector2(440, 320);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(320, 160), MaximumSize = new Vector2(900, 1200) };
        _gPose = gPose;
        _scenes = scenes;
        _penumbra = penumbra;
        _customizePlus = customizePlus;
    }

    public override void PreOpenCheck()
    {
        if(!_gPose.IsGPosing && IsOpen)
        {
            MissingThings.Clear(); // that scene is gone
            IsOpen = false;
        }
        if(_shown == MissingThings.Shown)
            return;
        _shown = MissingThings.Shown;
        IsOpen = MissingThings.Any;
    }

    public override bool DrawConditions() => _gPose.IsGPosing && base.DrawConditions();

    public override void Draw()
    {
        ImBrio.BlurWindow();
        var entries = MissingThings.All;
        if(entries.Count == 0)
        {
            ImGui.TextWrapped("Nothing is missing. Everything in the scene was found.");
            return;
        }

        ImGui.TextWrapped("The rest of the scene is there. These need a hand:");
        ImBrio.VerticalPadding(2);

        for(int i = 0; i < entries.Count; i++)
        {
            using var id = ImRaii.PushId(i);
            DrawEntry(entries[i]);
            ImGui.Separator();
        }

        if(ImGui.Button("Done###missing_done"))
        {
            MissingThings.Clear();
            IsOpen = false;
        }
        ImBrio.AttachToolTip("Clears this list. Nothing in your scene changes.");
    }

    private void DrawEntry(MissingThings.Entry e)
    {
        ImBrio.Icon(e.Kind switch
        {
            MissingThings.Kind.Mcdf => FontAwesomeIcon.FileCircleQuestion,
            MissingThings.Kind.Collection => FontAwesomeIcon.BoxOpen,
            MissingThings.Kind.Profile => FontAwesomeIcon.Child,
            MissingThings.Kind.Glamourer => FontAwesomeIcon.Tshirt,
            MissingThings.Kind.Person => FontAwesomeIcon.UserSlash,
            _ => FontAwesomeIcon.Cube,
        });
        ImGui.SameLine();
        using(ImRaii.PushColor(ImGuiCol.Text, e.Fixed ? s_good : s_warm))
            ImGui.TextUnformatted(e.Count > 1 ? $"{e.Who} (x{e.Count})" : e.Who);
        ImGui.TextWrapped(e.Fixed ? "Fixed!" : e.What);
        if(!e.Fixed && !string.IsNullOrEmpty(e.Tip))
            using(ImRaii.PushColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.TextDisabled)))
                ImGui.TextWrapped(e.Tip);
        if(e.Fixed || e.Actor is null || e.Saved is null)
            return;

        if(!e.Actor.IsAttached || !e.Actor.GameObject.IsValid())
        {
            ImGui.TextDisabled("They're not in the scene anymore.");
            return;
        }

        using var wait = ImRaii.Disabled(_scenes.IsLoading || e.Actor.IsLoading);
        switch(e.Kind)
        {
            case MissingThings.Kind.Mcdf:
                if(ImBrio.Button("Find the file###missing_find", FontAwesomeIcon.FolderOpen, new Vector2(150 * ImGuiHelpers.GlobalScale, 0), "Pick the .mcdf. They get their look, and then the pose from the scene again.\nSave the scene afterwards and it knows the new place."))
                    FindMcdf(e);
                break;

            case MissingThings.Kind.Collection when !e.PluginOff:
                Pick("Pick another collection", _collections, e, chosen => Look(e)?.SetCollection(chosen.Id));
                break;

            case MissingThings.Kind.Profile when !e.PluginOff:
                Pick("Pick another profile", _profiles, e, chosen =>
                {
                    var (_, data) = _customizePlus.GetProfile(chosen.Id);
                    if(string.IsNullOrEmpty(data) || Look(e) is not { } look)
                        throw new InvalidOperationException("that profile couldn't be read");
                    look.SelectedDesign = (chosen.Name, chosen.Id);
                    look.SetProfile(data);
                });
                break;

            default:
                if(ImBrio.Button("Try again###missing_again", FontAwesomeIcon.Redo, new Vector2(150 * ImGuiHelpers.GlobalScale, 0), "Turned the plugin on? This gives them their saved look and pose again."))
                    _scenes.TryActorAgain(e.Actor, e.Saved, e.Exact);
                break;
        }
    }

    private static ActorAppearanceCapability? Look(MissingThings.Entry e)
        => e.Actor is not null && e.Actor.TryGetCapability<ActorAppearanceCapability>(out var look) ? look : null;

    private void Pick(string label, List<(Guid Id, string Name)> list, MissingThings.Entry e, Action<(Guid Id, string Name)> use)
    {
        ImGui.SetNextItemWidth(-1);
        using var combo = ImRaii.Combo("###missing_pick", label, ImGuiComboFlags.HeightLarge);
        if(!combo.Success)
            return;
        Refresh();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("###missing_search", "Search", ref _search, 60);
        foreach(var one in list)
        {
            if(_search.Length > 0 && !one.Name.Contains(_search, StringComparison.OrdinalIgnoreCase))
                continue;
            if(!ImGui.Selectable($"{one.Name}###{one.Id}"))
                continue;
            try
            {
                use(one);
                e.Fixed = true;
                _search = "";
            }
            catch(Exception ex)
            {
                Brio.Log.Warning(ex, "[What's missing] Couldn't use that one.");
                Brio.NotifyError($"\"{one.Name}\" couldn't be used: {ex.Message}.");
            }
        }
    }

    private void Refresh()
    {
        if(Environment.TickCount64 - _listsAt < 3000)
            return;
        _listsAt = Environment.TickCount64;
        try
        {
            var collections = _penumbra.IsAvailable ? _penumbra.GetCollections() : null;
            _collections.Clear();
            if(collections is not null)
                _collections.AddRange(collections.Where(c => c.Key != Guid.Empty).Select(c => (c.Key, c.Value)).OrderBy(c => c.Value, StringComparer.OrdinalIgnoreCase));
            _profiles.Clear();
            if(_customizePlus.IsAvailable)
                _profiles.AddRange(_customizePlus.GetProfiles().Select(p => (p.UniqueId, p.Name)).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase));
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[What's missing] Couldn't read the collections and profiles.");
        }
    }

    private void FindMcdf(MissingThings.Entry e)
    {
        var config = ConfigurationService.Instance;
        UIManager.Instance.FileDialogManager.OpenFileDialog($"Find {e.Who}'s MCDF###missing_mcdf", "Mare Character Data File (*.mcdf){.mcdf}", (success, paths) =>
        {
            if(!success || paths.Count != 1 || e.Actor is null || e.Saved is null)
                return;
            if(Path.GetDirectoryName(paths[0]) is { } folder)
            {
                config.Configuration.LastMCDFPath = folder;
                config.Save();
            }
            e.Saved.McdfPath = paths[0];
            _scenes.TryActorAgain(e.Actor, e.Saved, e.Exact);
        }, 1, config.Configuration.LastMCDFPath, true);
    }
}

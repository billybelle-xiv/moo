using Brio.Capabilities.Actor;
using Brio.Capabilities.Posing;
using Brio.Config;
using Brio.Core;
using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Entities.Core;
using Brio.Game.Actor;
using Brio.Game.Actor.Appearance;
using Brio.Game.Actor.Extensions;
using Brio.Game.Core;
using Brio.Resources.Extra;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

namespace Brio.UI.Windows;

// BillyBrio: monsters, enemies, mounts and minions, spawned with one click.
public partial class CatalogWindow
{
    private const string CreatureStore = "creatures";
    private const int CreaturesTab = 5;

    private Task<List<CreatureCatalog.Creature>>? _creaturesTask;
    private List<CreatureCatalog.Creature> _creaturesShown = [];
    private (object? From, int Group, string Search, bool Once, bool Fav, int Favs) _creaturesShownFor;
    private int _creatureGroup;
    private string _creatureSearch = string.Empty;
    private bool _eachLookOnce = true;
    private bool _creatureFavorites;
    private bool _oneCreature = true;
    private bool _realSize = true;
    private bool _spawningCreature;
    private EntityId? _triedCreature;

    /// <summary>Opens the Catalog right on Creatures.</summary>
    public void ShowCreatures()
    {
        categorySelection = CreaturesTab;
        IsOpen = true;
        BringToFront();
    }

    private void DrawCreaturesTab()
    {
        _creaturesTask ??= Task.Run(() => Brio.TryGetService<CreatureCatalog>(out var catalog) ? catalog.Read() : []);
        if(!Ready(_creaturesTask, "Counting all the monsters...", () => _creaturesTask = null))
            return;
        var all = _creaturesTask.Result;

        ImBrio.ButtonSelectorStrip("creature_group", Vector2.Zero, ref _creatureGroup, CreatureCatalog.Groups);

        ImBrio.Checkbox("Try one at a time###creature_try", ref _oneCreature);
        ImBrio.AttachToolTip("On: the next one you click takes the place of the last one, so you can look through the list quickly.\nOff: everyone you click stays.");
        if(_oneCreature && TriedCreature() is not null)
        {
            ImGui.SameLine();
            if(ImGui.Button("Keep this one###creature_keep"))
                _triedCreature = null;
            ImBrio.AttachToolTip("It stays, and the next one you click is a new one.");
        }
        ImGui.SameLine();
        ImBrio.Checkbox("Real size###creature_size", ref _realSize);
        ImBrio.AttachToolTip("On: as big as it is in the game. Bosses can be huge!\nOff: the plain size of its model.");

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("###creature_search", _creatureGroup == 0 ? "Search a name or a place, like goblin or Thavnair..." : _creatureGroup == CreatureCatalog.Story ? "Search, like Alphinaud..." : "Search...", ref _creatureSearch, 128);

        var favorites = _quickAccess.GetFavorites(CreatureStore);
        var wanted = (all, _creatureGroup, _creatureSearch, _eachLookOnce, _creatureFavorites, favorites.Count);
        if(!wanted.Equals(_creaturesShownFor))
        {
            _creaturesShownFor = wanted;
            var words = _creatureSearch.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var liked = favorites.Select(f => f.Id).ToHashSet();
            var found = all.Where(c => c.Group == _creatureGroup && (!_creatureFavorites || liked.Contains(c.Id))
                && Array.TrueForAll(words, w => c.Name.Contains(w, StringComparison.OrdinalIgnoreCase) || c.Places.Contains(w, StringComparison.OrdinalIgnoreCase)));
            _creaturesShown = [.. _eachLookOnce && !_creatureFavorites && _creatureGroup != CreatureCatalog.Story ? found.DistinctBy(c => c.Look) : found];
        }

        ImGui.TextDisabled($"{_creaturesShown.Count:N0} {CreatureCatalog.Groups[_creatureGroup].ToLowerInvariant()}");
        if(_creatureGroup != CreatureCatalog.Story)
        {
            ImGui.SameLine();
            ImBrio.Checkbox("Each look once###creature_once", ref _eachLookOnce);
            ImBrio.AttachToolTip("Lots of them look exactly the same and only have another name.");
        }
        ImGui.SameLine();
        ImBrio.Checkbox("Favorites###creature_favorites", ref _creatureFavorites);
        ImBrio.AttachToolTip("Right-click one to add it to your favorites.");

        using var list = ImRaii.Child("###creature_list");
        if(!list.Success)
            return;
        if(_creaturesShown.Count == 0)
            ImGui.TextWrapped(_creatureFavorites ? "No favorites here yet. Right-click a creature to add it." : "Nobody here by that name.");
        else if(_creatureGroup == CreatureCatalog.Story)
            DrawStoryList();
        else if(_creatureGroup == CreatureCatalog.People)
            DrawPeopleList();
        else
            DrawCreatureGrid();
    }

    // One row for everyone, with a button for each outfit.
    private void DrawStoryList()
    {
        ImGui.TextDisabled("The numbers are their outfits, in the order of the story.");
        float scale = ImGuiHelpers.GlobalScale, names = 170 * scale, button = 30 * scale, gap = 3 * scale;
        for(int i = 0; i < _creaturesShown.Count;)
        {
            var who = _creaturesShown[i].Who;
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(who);
            ImGui.SameLine(names);
            for(bool first = true; i < _creaturesShown.Count && _creaturesShown[i].Who == who; i++, first = false)
            {
                var creature = _creaturesShown[i];
                if(!first)
                {
                    ImGui.SameLine(0, gap);
                    if(ImGui.GetContentRegionAvail().X < button)
                    {
                        ImGui.NewLine();
                        ImGui.SameLine(names);
                    }
                }
                if(ImGui.Button($"{creature.Number}###creature_{i}", new Vector2(button, 0)))
                    SpawnCreature(creature);
                if(ImGui.IsItemHovered())
                    DrawCreatureTip(creature);
                CreatureRightClick(creature, i);
            }
        }
    }

    private unsafe void DrawPeopleList()
    {
        var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper());
        clipper.Begin(_creaturesShown.Count);
        while(clipper.Step())
        {
            for(int i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
            {
                var creature = _creaturesShown[i];
                if(ImGui.Selectable($"{creature.Name}###creature_{i}"))
                    SpawnCreature(creature);
                if(ImGui.IsItemHovered())
                    DrawCreatureTip(creature);
                CreatureRightClick(creature, i);
            }
        }
        clipper.End();
        clipper.Destroy();
    }

    private unsafe void DrawCreatureGrid()
    {
        float tile = 92 * ImGuiHelpers.GlobalScale, gap = ImGui.GetStyle().ItemSpacing.X, text = ImGui.GetTextLineHeight();
        int across = Math.Max(1, (int)((ImGui.GetContentRegionAvail().X + gap) / (tile + gap)));
        int rows = (_creaturesShown.Count + across - 1) / across;

        var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper());
        clipper.Begin(rows, tile + text + (ImGui.GetStyle().ItemSpacing.Y * 2));
        while(clipper.Step())
        {
            for(int r = clipper.DisplayStart; r < clipper.DisplayEnd; r++)
            {
                for(int i = r * across; i < Math.Min((r + 1) * across, _creaturesShown.Count); i++)
                {
                    if(i > r * across)
                        ImGui.SameLine();
                    var creature = _creaturesShown[i];
                    using(ImRaii.Group())
                    {
                        var at = ImGui.GetCursorScreenPos();
                        if(ImGui.InvisibleButton($"###creature_{i}", new Vector2(tile)))
                            SpawnCreature(creature);
                        bool hovered = ImGui.IsItemHovered();
                        CreatureRightClick(creature, i);
                        var draw = ImGui.GetWindowDrawList();
                        bool ready = true;
                        if(creature.Picture.Length > 0 && _worldCatalog.Picture(creature.Picture, out ready, out _) is { } picture)
                        {
                            draw.AddImage(picture.Handle, at, at + new Vector2(tile));
                        }
                        else
                        {
                            draw.AddRectFilled(at, at + new Vector2(tile), ImGui.GetColorU32(ImGuiCol.FrameBg));
                            if(ready && creature.Icon != 0 && UIManager.Instance.TextureProvider.TryGetFromGameIcon(creature.Icon, out var icon))
                                draw.AddImage(icon.GetWrapOrEmpty().Handle, at + new Vector2(tile * 0.15f), at + new Vector2(tile * 0.85f));
                            else
                                draw.AddText(at + new Vector2(6 * ImGuiHelpers.GlobalScale), ImGui.GetColorU32(ImGuiCol.TextDisabled), ready ? "No picture" : "...");
                        }
                        if(hovered)
                        {
                            draw.AddRect(at, at + new Vector2(tile), ImGui.GetColorU32(ImGuiCol.ButtonHovered), 0f, ImDrawFlags.None, 2f);
                            DrawCreatureTip(creature);
                        }
                        ImBrio.TruncatedText(creature.Name, tile);
                    }
                }
            }
        }
        clipper.End();
        clipper.Destroy();
    }

    private void DrawCreatureTip(CreatureCatalog.Creature creature)
    {
        using var tip = ImRaii.Tooltip();
        var size = Vector3.Zero;
        if(creature.Picture.Length > 0 && _worldCatalog.Picture(creature.Picture, out _, out size) is { } picture)
            ImGui.Image(picture.Handle, new Vector2(200 * ImGuiHelpers.GlobalScale));
        ImGui.TextUnformatted(creature.Name);
        if(size != Vector3.Zero)
        {
            size *= creature.Scale;
            ImGui.TextUnformatted($"About {MathF.Max(size.X, size.Z):0.#} m wide and {size.Y:0.#} m tall");
        }
        if(creature.Places.Length > 0)
            ImGui.TextDisabled($"Lives in {(creature.Places.Length > 120 ? $"{creature.Places[..120]}..." : creature.Places)}");
        if(_quickAccess.IsFavorite(CreatureStore, creature.Id))
            ImGui.TextDisabled("One of your favorites");
    }

    private void CreatureRightClick(CreatureCatalog.Creature creature, int i)
    {
        using var menu = ImRaii.ContextPopupItem($"###creature_menu_{i}");
        if(!menu.Success)
            return;
        ImGui.TextDisabled(creature.Name);
        if(ImGui.MenuItem("Spawn a new one"))
            SpawnCreature(creature, anotherOne: true);
        if(ImGui.MenuItem(_quickAccess.IsFavorite(CreatureStore, creature.Id) ? "Remove from favorites" : "Add to favorites"))
            _quickAccess.ToggleFavorite(new QuickAccessEntry(CreatureStore, creature.Id, creature.Name, creature.Icon, creature.Id));
    }

    // ---------- Spawning ----------

    private ActorEntity? TriedCreature()
        => _triedCreature is { } id && Brio.TryGetService<EntityManager>(out var entities) && entities.TryGetEntity<ActorEntity>(id, out var actor) && actor.IsAttached ? actor : null;

    private async void SpawnCreature(CreatureCatalog.Creature creature, bool anotherOne = false)
    {
        if(_spawningCreature)
            return;
        if(!_gPoseService.IsGPosing)
        {
            Brio.NotifyInfo("Open GPose first, then you can spawn creatures.");
            return;
        }
        if(!Brio.TryGetService<ActorSpawnService>(out var spawner) || !Brio.TryGetService<EntityManager>(out var entities) || !Brio.TryGetService<IFramework>(out var framework))
            return;

        _spawningCreature = true;
        try
        {
            var actor = _oneCreature && !anotherOne ? TriedCreature() : null;
            bool isNew = actor is null;
            if(actor is null)
            {
                if(!spawner.CreateCharacter(out var made, disableSpawnCompanion: true))
                    return; // (that one says so itself)
                await framework.RunUntilSatisfied(() => IsReady(made), _ => { }, 100, dontStartFor: 2);
                actor = await framework.RunOnFrameworkThread(() => made.IsValid() && entities.TryGetEntity<ActorEntity>(new EntityId(made), out var found) ? found : null);
            }
            if(actor is null || !actor.TryGetCapability<ActorAppearanceCapability>(out var appearance))
            {
                Brio.NotifyError($"{creature.Name} couldn't be spawned.");
                return;
            }

            await framework.RunOnFrameworkThread(() =>
            {
                actor.FriendlyName = creature.Name;
                // A pose or emote from the one before doesn't fit on this one.
                if(!isNew && actor.TryGetCapability<PosingCapability>(out var posing))
                    posing.ResetPoseOnly(false);
                if(!isNew && actor.TryGetCapability<ActionTimelineCapability>(out var timeline))
                    timeline.Reset();
            });
            await appearance.SetAppearance(creature.Appearance, AppearanceImportOptions.All, true);

            // How far it reaches, so a big one doesn't end up around your camera.
            float scale = _realSize ? creature.Scale : 1f;
            var bounds = creature.Picture.Length > 0 && isNew ? await Task.Run(() => _worldCatalog.BoundsOf(creature.Picture)) : null;
            await framework.RunOnFrameworkThread(() =>
            {
                if(!actor.IsAttached || !actor.TryGetCapability<ModelPosingCapability>(out var model))
                    return;
                var place = model.Transform;
                place.Scale = new Vector3(scale);
                if(bounds is { } b)
                {
                    float reach = MathF.Max(MathF.Max(-b.Min.X, b.Max.X), MathF.Max(-b.Min.Z, b.Max.Z)) * scale;
                    // It faces the camera, so backwards is away from it.
                    if(reach > 1.5f && float.IsFinite(reach))
                        place.Position -= Vector3.Transform(Vector3.UnitZ, place.Rotation) * MathF.Min(reach - 1.5f, 40f);
                }
                model.Transform = place;
                _triedCreature = _oneCreature ? actor.Id : (EntityId?)null;
                entities.SetSelectedEntity(actor.Id);
            });
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[Creatures] Couldn't spawn one.");
            Brio.NotifyError($"{creature.Name} couldn't be spawned.");
        }
        finally
        {
            _spawningCreature = false;
        }
    }

    private static unsafe bool IsReady(ICharacter actor) => actor.IsValid() && actor.Native()->IsReadyToDraw();
}

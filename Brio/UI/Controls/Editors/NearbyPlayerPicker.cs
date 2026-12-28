using Brio.Entities.Core;
using Brio.Entities.Actor;
using Brio.Entities;
using Brio.Capabilities.Actor;
using Brio.UI.Controls.Stateless;
using System.Threading.Tasks;
using Brio.Game.Actor;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Brio.UI.Controls.Editors;

/// <summary>
/// "Nearby Player...": a searchable list of players around you in the open world.
/// Picking one spawns a GPose copy of them (their look, standing where they are).
/// </summary>
public static class NearbyPlayerPicker
{
    private static string _search = string.Empty;
    private static nint _lastPointed;

    /// <summary>Draws the search box and list. Returns true when a player was spawned.</summary>
    public static bool Draw(ActorSpawnService spawnService, IObjectTable objectTable)
    {
        var local = objectTable.LocalPlayer;
        var origin = local?.Position ?? Vector3.Zero;

        ImGui.SetNextItemWidth(260 * ImGuiHelpers_GlobalScale());
        if(ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        ImGui.InputTextWithHint("###nearby_player_search", "Search by name...", ref _search, 64);

        // BillyBrio: names on hover (point at someone in the world to see who they are)
        if(global::Brio.Game.Actor.HoverNamesService.Instance is { } names)
        {
            bool on = names.Enabled;
            if(ImBrio.Checkbox("Show names when I hover people###nearby_hover_names", ref on))
                names.Enabled = on;
            if(ImGui.IsItemHovered())
                ImGui.SetTooltip("Point at someone in GPose and their name shows next to your mouse,\nand they light up in this list. Hover a name here to find them in the world.\n/brio names turns it on and off too.");
        }

        var players = new List<(IPlayerCharacter Player, float Distance, string World)>();
        for(int i = ActorTableHelpers.OverworldStart; i <= ActorTableHelpers.OverworldEnd; i++)
        {
            if(objectTable[i] is not IPlayerCharacter player)
                continue;

            if(local is not null && player.Address == local.Address)
                continue;

            var name = player.Name.TextValue;
            if(string.IsNullOrWhiteSpace(name))
                continue;

            if(_search.Length > 0 && !name.Contains(_search, StringComparison.OrdinalIgnoreCase))
                continue;

            string world = string.Empty;
            try
            {
                world = player.HomeWorld.ValueNullable?.Name.ExtractText() ?? string.Empty;
            }
            catch
            {
                // world name is only a nice-to-have
            }

            players.Add((player, Vector3.Distance(origin, player.Position), world));
        }

        ImGui.Separator();

        if(players.Count == 0)
        {
            ImGui.TextDisabled(_search.Length > 0 ? "No one by that name nearby." : "No other players nearby.");
            return false;
        }

        ImGui.TextDisabled($"{players.Count} nearby, closest first. Click to spawn a copy.");

        bool spawned = false;
        using(var child = Dalamud.Interface.Utility.Raii.ImRaii.Child("###nearby_player_list", new Vector2(260 * ImGuiHelpers_GlobalScale(), MathF.Min(300, players.Count * ImGui.GetTextLineHeightWithSpacing() + 8)), false))
        {
            if(child.Success)
            {
                foreach(var (player, distance, world) in players.OrderBy(p => p.Distance))
                {
                    var label = string.IsNullOrEmpty(world)
                        ? $"{player.Name.TextValue}  [{distance:0.0}m]"
                        : $"{player.Name.TextValue} @ {world}  [{distance:0.0}m]";

                    bool pointedAt = player.Address == global::Brio.Game.Actor.HoverNamesService.WorldHovered;
                    bool clicked = ImGui.Selectable($"{label}###nearby_{player.GameObjectId}", pointedAt);
                    if(pointedAt && player.Address != _lastPointed)
                        ImGui.SetScrollHereY(); // you're pointing at them in the world: bring them into view
                    if(ImGui.IsItemHovered())
                        global::Brio.Game.Actor.HoverNamesService.HighlightFromList(player.Address);
                    if(clicked)
                    {
                        // If they're hidden (Hide people / flat background), show them while we copy:
                        // their look can only be read while they're drawn.
                        global::Brio.Game.Actor.OverworldHideService.Instance?.Exempt(player, 30);

                        if(spawnService.CloneCharacter(player, out var copy, SpawnFlags.CopyPosition | SpawnFlags.InFrontOfCamera, disableSpawnCompanion: true))
                        {
                            Brio.Log.Info($"[Nearby] Spawned a copy of {(global::Brio.Services.ProblemReport.Who(player.Name.TextValue))}.");
                            spawned = true;

                            // Give them their own mods (never yours).
                            // Yoink works because the game spawns a real GPose clone that already carries the
                            // live look. Nearby clones a fresh actor, so we must dress it:
                            // 1) Penumbra cutscene-parent link = same live mods as Yoink sees
                            // 2) Glamourer CopyTo for design on top
                            // 3) Only if the link fails: full MCDF read+apply (CopyLiveLookAsync)
                            // Applying a full MCDF *after* a successful link often replaces Penumbra's
                            // parent collection with an incomplete temp set and strips the modded look.
                            var source = player;
                            var mcdf = global::Brio.MCDF.Game.Services.MCDFService.Instance;
                            if(mcdf is not null)
                                _ = Task.Run(async () =>
                                {
                                    await Task.Delay(200).ConfigureAwait(false); // let the clone exist in the object table

                                    // Base face/gear ids from what's drawn (vanilla slots; Penumbra still owns meshes).
                                    try { await CopyVisibleLookAsync(source, copy).ConfigureAwait(false); }
                                    catch(Exception ex) { Brio.Log.Warning(ex, "[Nearby] Couldn't copy how they look on screen."); }

                                    bool linked = false;
                                    try { linked = await mcdf.LinkCopyToPlayerAsync(source, copy).ConfigureAwait(false); }
                                    catch(Exception ex) { Brio.Log.Warning(ex, "[Nearby] Couldn't link the copy to its player."); }

                                    // Design (hair, dyes, etc.) on top of the Penumbra collection.
                                    try
                                    {
                                        if(Brio.TryGetService<global::Brio.IPC.GlamourerService>(out var glam)
                                           && Brio.TryGetService<Dalamud.Plugin.Services.IFramework>(out var fw))
                                        {
                                            await fw.RunOnFrameworkThread(() => glam.CopyTo(source, copy)).ConfigureAwait(false);
                                        }
                                    }
                                    catch(Exception ex) { Brio.Log.Debug(ex, "[Nearby] Glamourer CopyTo failed (ok if locked)."); }

                                    // Second link+redraw after Glamourer — some clients need it.
                                    if(linked)
                                    {
                                        await Task.Delay(400).ConfigureAwait(false);
                                        try { await mcdf.LinkCopyToPlayerAsync(source, copy).ConfigureAwait(false); }
                                        catch { /* ignore */ }
                                    }

                                    string? savedPath = null;
                                    if(linked)
                                    {
                                        // Capture from the GPose *copy*, not the overworld source.
                                        // The source is often Glamourer-locked by Mare (empty design, partial
                                        // resource list). The copy is unlocked, already got Glamourer CopyTo,
                                        // and resolves mods via the Penumbra cutscene-parent link.
                                        Brio.Log.Info($"[Nearby] {(global::Brio.Services.ProblemReport.Who(source.Name.TextValue))}: live Penumbra link ok — snapshot from GPose copy.");
                                        try
                                        {
                                            await Task.Delay(500).ConfigureAwait(false); // let copy finish drawing linked mods
                                            savedPath = await mcdf.SavePlayerSnapshotAsync(copy, source.Name.TextValue).ConfigureAwait(false);
                                            if(string.IsNullOrEmpty(savedPath))
                                                savedPath = await mcdf.SavePlayerSnapshotAsync(source, source.Name.TextValue).ConfigureAwait(false);
                                        }
                                        catch(Exception ex)
                                        {
                                            Brio.Log.Warning(ex, "[Nearby] Linked look is fine; scene snapshot failed.");
                                        }
                                    }
                                    else
                                    {
                                        // No live link: fall back to reading + applying their look (and snapshot).
                                        try
                                        {
                                            savedPath = await mcdf.CopyLiveLookAsync(source, copy, saveSnapshot: true, snapshotName: source.Name.TextValue).ConfigureAwait(false);
                                        }
                                        catch(Exception ex)
                                        {
                                            Brio.Log.Warning(ex, "[Nearby] Couldn't copy live look / snapshot.");
                                        }
                                    }

                                    if(!string.IsNullOrEmpty(savedPath))
                                        AttachMcdfToCopy(copy, source.Name.TextValue, savedPath);
                                    else if(!linked)
                                    {
                                        await SaveMcdfForCopy(mcdf, source, copy).ConfigureAwait(false);
                                    }
                                });
                        }
                        else
                        {
                            Brio.Log.Warning($"[Nearby] Couldn't spawn a copy of {(global::Brio.Services.ProblemReport.Who(player.Name.TextValue))} (out of GPose actor slots?).");
                        }
                    }
                }
            }
        }

        _lastPointed = global::Brio.Game.Actor.HoverNamesService.WorldHovered;
        return spawned;
    }

    // ---------- Copying how they look on screen ----------

    /// <summary>
    /// Copies the face/body settings and gear that are actually drawn for <paramref name="source"/>
    /// (what you see, after Glamourer) onto the copy. Only the model numbers you can already see:
    /// nothing is read from sync plugins and nothing is saved. Waits up to 3 s for them to be drawn.
    /// </summary>
    private static async Task CopyVisibleLookAsync(IPlayerCharacter source, Dalamud.Game.ClientState.Objects.Types.ICharacter copy)
    {
        if(!Brio.TryGetService<IFramework>(out var framework))
            return;

        for(int attempt = 0; attempt < 30; attempt++)
        {
            bool done = await framework.RunOnFrameworkThread(() => TryCopyVisibleLook(source, copy)).ConfigureAwait(false);
            if(done)
                return;
            await Task.Delay(100).ConfigureAwait(false);
        }
        Brio.Log.Info($"[Nearby] {(global::Brio.Services.ProblemReport.Who(source.Name.TextValue))} wasn't drawn in time; the copy keeps their in-game gear.");
    }

    private static unsafe bool TryCopyVisibleLook(IPlayerCharacter source, Dalamud.Game.ClientState.Objects.Types.ICharacter copy)
    {
        if(source.Address == 0 || copy.Address == 0)
            return true; // gone: nothing to do

        var src = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)source.Address;
        var dst = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)copy.Address;
        var drawObject = src->GameObject.DrawObject;
        if(drawObject == null)
            return false;
        var charaBase = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)drawObject;
        if(charaBase->GetModelType() != FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase.ModelType.Human)
            return true; // not a regular character model: the normal copy is all there is
        var human = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Human*)charaBase;

        int changed = 0;
        dst->DrawData.CustomizeData = human->Customize;
        for(int i = 0; i < 10; i++)
        {
            var seen = human->EquipmentModels[i];
            ref var mine = ref dst->DrawData.EquipmentModelIds[i];
            if(mine.Value != seen.Value)
            {
                mine = seen;
                changed++;
            }
        }
        if(dst->DrawData.GlassesIds[0] != human->Glasses0.Id)
        {
            dst->DrawData.GlassesIds[0] = human->Glasses0.Id;
            changed++;
        }
        Brio.Log.Info($"[Nearby] Copied how {(global::Brio.Services.ProblemReport.Who(source.Name.TextValue))} looks on screen ({changed} gear pieces different from their in-game gear).");
        return true;
    }

    // ---------- Keeping an MCDF of each copy ----------
    // So a scene with this copy can bring them back later, even when the real player is gone.

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<nint, (string Name, string Path)> _copyMcdfs = new();
    private static readonly System.Threading.SemaphoreSlim _exportGate = new(1, 1);

    public static string NearbyMcdfFolder =>
        global::Brio.Config.InterfaceConfiguration.ResolveMcdfSaveFolder();

    /// <summary>The MCDF saved for this GPose copy, if any (checked against its name, since actor slots get reused).</summary>
    public static string? GetMcdfFor(Dalamud.Game.ClientState.Objects.Types.IGameObject? copy)
    {
        if(copy is null || copy.Address == 0 || !_copyMcdfs.TryGetValue(copy.Address, out var entry))
            return null;
        if(!string.Equals(entry.Name, copy.Name.TextValue, StringComparison.Ordinal) || !System.IO.File.Exists(entry.Path))
            return null;
        return entry.Path;
    }

    /// <summary>
    /// Yoink / manual: capture an MCDF of <paramref name="source"/> and attach it to the GPose copy
    /// so scenes can restore them later. Tries even when Glamourer reports a lock; if the look cannot
    /// be read, returns a completed task after logging (no silent skip).
    /// </summary>
    internal static Task? KeepMcdfOf(IPlayerCharacter source, Dalamud.Game.ClientState.Objects.Types.ICharacter copy)
    {
        if(global::Brio.MCDF.Game.Services.MCDFService.Instance is not { } mcdf)
            return null;
        return Task.Run(() => SaveMcdfForCopy(mcdf, source, copy));
    }

    /// <summary>Remember the path on the actor so scene capture always finds it (not only the address map).</summary>
    private static void AttachMcdfToCopy(Dalamud.Game.ClientState.Objects.Types.ICharacter copy, string name, string path)
    {
        if(string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
            return;

        try
        {
            _copyMcdfs[copy.Address] = (name, path);
        }
        catch { /* address may be gone */ }

        try
        {
            if(Brio.TryGetService<EntityManager>(out var em)
               && em.TryGetEntity(new EntityId(copy), out var entity)
               && entity is ActorEntity
               && entity.TryGetCapability<ActorAppearanceCapability>(out var appearance))
            {
                appearance.HasMCDF = true;
                appearance.McdfPath = path;
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, "[Nearby] MCDF file was saved but couldn't be attached to the actor entity.");
        }

        Brio.Log.Info($"[Nearby] Scene snapshot ready for {(global::Brio.Services.ProblemReport.Who(name))}: {path}");
        Brio.NotifyInfo($"Saved {name}'s look for scenes.");
    }

    private static async Task SaveMcdfForCopy(global::Brio.MCDF.Game.Services.MCDFService mcdf, IPlayerCharacter source, Dalamud.Game.ClientState.Objects.Types.ICharacter copy)
    {
        if(global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.SaveNearbyPlayerMcdfs != true)
            return;

        string name;
        try { name = source.Name.TextValue; }
        catch { return; }

        await _exportGate.WaitAsync().ConfigureAwait(false);
        try
        {
            Brio.Log.Info($"[Nearby] Saving an MCDF of {(global::Brio.Services.ProblemReport.Who(name))} so scenes can bring them back.");

            // Prefer the GPose copy: not Mare-locked, has Penumbra parent link + any Glamourer CopyTo.
            string? path = await mcdf.SavePlayerSnapshotAsync(copy, name).ConfigureAwait(false);
            if(string.IsNullOrEmpty(path))
            {
                Brio.Log.Info($"[Nearby] Copy snapshot failed for {name}; trying the overworld source.");
                path = await mcdf.SavePlayerSnapshotAsync(source, name).ConfigureAwait(false);
            }

            if(!string.IsNullOrEmpty(path) && System.IO.File.Exists(path))
                AttachMcdfToCopy(copy, name, path);
            else
            {
                Brio.Log.Warning($"[Nearby] The MCDF of {(global::Brio.Services.ProblemReport.Who(name))} wasn't saved.");
                Brio.NotifyError($"Couldn't save {name}'s look for scenes. If Glamourer has them locked, unlock or use a non-locked source.");
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, $"[Nearby] Couldn't save an MCDF of {(global::Brio.Services.ProblemReport.Who(name))}.");
            Brio.NotifyError($"Couldn't save {name}'s look for scenes.");
        }
        finally
        {
            _exportGate.Release();
        }
    }

    private static float ImGuiHelpers_GlobalScale() => Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
}

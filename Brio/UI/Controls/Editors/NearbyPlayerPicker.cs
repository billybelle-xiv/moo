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

                            // Give them their own mods, effects, Glamourer and Customize+ (never yours).
                            var source = player;
                            var mcdf = global::Brio.MCDF.Game.Services.MCDFService.Instance;
                            if(mcdf is not null)
                                _ = Task.Run(async () =>
                                {
                                    // Ktisis-style: tell Penumbra this copy belongs to that player, so it
                                    // wears their current mods live (works for synced players too).
                                    // First, dress the copy the way they look on screen right now. Sync
                                    // plugins dress people through Glamourer, which only changes the drawn
                                    // model, so the copy would otherwise wear their plain in-game gear.
                                    try { await CopyVisibleLookAsync(source, copy).ConfigureAwait(false); }
                                    catch(Exception ex) { Brio.Log.Warning(ex, "[Nearby] Couldn't copy how they look on screen."); }

                                    bool linked = false;
                                    try { linked = await mcdf.LinkCopyToPlayerAsync(source, copy).ConfigureAwait(false); }
                                    catch(Exception ex) { Brio.Log.Warning(ex, "[Nearby] Couldn't link the copy to its player."); }

                                    await Task.Delay(1500).ConfigureAwait(false); // let the copy finish drawing

                                    // Synced players (Mare and other sync services): the live link above shows
                                    // their mods, but Brio never reads or saves their files, on purpose.
                                    bool locked;
                                    try { locked = mcdf.IsLockedBySyncService(source); }
                                    catch { locked = false; }
                                    if(locked)
                                    {
                                        Brio.Log.Info($"[Nearby] {(global::Brio.Services.ProblemReport.Who(source.Name.TextValue))} is synced through a sync service: their copy shows their mods live, nothing is saved.");
                                        Brio.NotifyInfo(linked
                                            ? $"{source.Name.TextValue} is synced: their copy shows their mods live while they're here, but can't be saved for scenes."
                                            : $"{source.Name.TextValue} is synced through a sync service, so their mods can't be copied. The copy keeps their plain in-game look.");
                                        return;
                                    }

                                    await mcdf.CopyLiveLookAsync(source, copy).ConfigureAwait(false);
                                    await SaveMcdfForCopy(mcdf, source, copy).ConfigureAwait(false);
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
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "BillyBrio", "Nearby Player MCDFs");

    /// <summary>The MCDF saved for this GPose copy, if any (checked against its name, since actor slots get reused).</summary>
    public static string? GetMcdfFor(Dalamud.Game.ClientState.Objects.Types.IGameObject? copy)
    {
        if(copy is null || copy.Address == 0 || !_copyMcdfs.TryGetValue(copy.Address, out var entry))
            return null;
        if(!string.Equals(entry.Name, copy.Name.TextValue, StringComparison.Ordinal) || !System.IO.File.Exists(entry.Path))
            return null;
        return entry.Path;
    }

    /// <summary>Same for someone who was yoinked. Synced people are never read or saved.</summary>
    internal static Task? KeepMcdfOf(IPlayerCharacter source, Dalamud.Game.ClientState.Objects.Types.ICharacter copy)
    {
        if(global::Brio.MCDF.Game.Services.MCDFService.Instance is not { } mcdf)
            return null;
        try
        {
            if(mcdf.IsLockedBySyncService(source))
                return null;
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, "[Yoink] Couldn't tell if they're synced, so nothing is saved.");
            return null;
        }
        return Task.Run(() => SaveMcdfForCopy(mcdf, source, copy));
    }

    private static async Task SaveMcdfForCopy(global::Brio.MCDF.Game.Services.MCDFService mcdf, IPlayerCharacter source, Dalamud.Game.ClientState.Objects.Types.ICharacter copy)
    {
        if(global::Brio.Config.ConfigurationService.Instance?.Configuration.Interface.SaveNearbyPlayerMcdfs != true)
            return;

        string name = string.Empty;
        nint copyAddress = 0;
        try
        {
            name = source.Name.TextValue;
            copyAddress = copy.Address;
        }
        catch
        {
            return;
        }

        await _exportGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var folder = NearbyMcdfFolder;
            System.IO.Directory.CreateDirectory(folder);
            var safe = string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' || c == '\'' ? c : '_')).Trim();
            if(safe.Length == 0)
                safe = "Player";
            var path = System.IO.Path.Combine(folder, $"{safe} {DateTime.Now:yyyy-MM-dd HH-mm-ss}.mcdf");

            Brio.Log.Info($"[Nearby] Saving an MCDF of {(global::Brio.Services.ProblemReport.Who(name))} so scenes can bring them back.");
            await mcdf.SaveCharaFileAsync($"{name} (saved by BillyBrio Nearby Player)", path, source).ConfigureAwait(false);

            if(System.IO.File.Exists(path))
                _copyMcdfs[copyAddress] = (name, path);
            else
                Brio.Log.Warning($"[Nearby] The MCDF of {(global::Brio.Services.ProblemReport.Who(name))} wasn't saved.");
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, $"[Nearby] Couldn't save an MCDF of {(global::Brio.Services.ProblemReport.Who(name))}.");
        }
        finally
        {
            _exportGate.Release();
        }
    }

    private static float ImGuiHelpers_GlobalScale() => Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
}

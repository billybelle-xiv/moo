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

    /// <summary>Draws the search box and list. Returns true when a player was spawned.</summary>
    public static bool Draw(ActorSpawnService spawnService, IObjectTable objectTable)
    {
        var local = objectTable.LocalPlayer;
        var origin = local?.Position ?? Vector3.Zero;

        ImGui.SetNextItemWidth(260 * ImGuiHelpers_GlobalScale());
        if(ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        ImGui.InputTextWithHint("###nearby_player_search", "Search by name...", ref _search, 64);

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

                    if(ImGui.Selectable($"{label}###nearby_{player.GameObjectId}"))
                    {
                        // If they're hidden (Hide people / flat background), show them while we copy:
                        // their look can only be read while they're drawn.
                        global::Brio.Game.Actor.OverworldHideService.Instance?.Exempt(player, 30);

                        if(spawnService.CloneCharacter(player, out var copy, SpawnFlags.CopyPosition, disableSpawnCompanion: true))
                        {
                            Brio.Log.Info($"[Nearby] Spawned a copy of {player.Name.TextValue}.");
                            spawned = true;

                            // Give them their own mods, effects, Glamourer and Customize+ (never yours).
                            var source = player;
                            var mcdf = global::Brio.MCDF.Game.Services.MCDFService.Instance;
                            if(mcdf is not null)
                                _ = Task.Run(async () =>
                                {
                                    await Task.Delay(1500).ConfigureAwait(false); // let the copy finish drawing
                                    await mcdf.CopyLiveLookAsync(source, copy).ConfigureAwait(false);
                                });
                        }
                        else
                        {
                            Brio.Log.Warning($"[Nearby] Couldn't spawn a copy of {player.Name.TextValue} (out of GPose actor slots?).");
                        }
                    }
                }
            }
        }

        return spawned;
    }

    private static float ImGuiHelpers_GlobalScale() => Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
}

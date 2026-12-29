using Brio.UI.Controls.Stateless;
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
/// Picking one spawns a GPose copy of them (their live look, standing in front of the camera).
/// </summary>
public static class NearbyPlayerPicker
{
    private static string _search = string.Empty;
    private static nint _lastPointed;

    /// <summary>Draws the search box and list. Returns true when a player was spawned.</summary>
    public static bool Draw(IObjectTable objectTable)
    {
        if(YoinkService.Instance is not { Available: true } copies)
        {
            ImGui.TextDisabled("Nearby Player needs a BillyBrio update for this game version.");
            return false;
        }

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
                    if(clicked && copies.SpawnNearby(player))
                        spawned = true;
                }
            }
        }

        _lastPointed = global::Brio.Game.Actor.HoverNamesService.WorldHovered;
        return spawned;
    }

    private static float ImGuiHelpers_GlobalScale() => Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
}

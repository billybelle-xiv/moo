using Brio.Entities.Core;
using Brio.Game.Actor;
using Brio.UI.Controls.Stateless;
using Brio.MCDF.Game.Services;
using Brio.UI.Modals;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Brio.UI.Controls.Editors;

/// <summary>
/// Nearby player MCDF saver: list of players around you. Clicking one opens the save name modal for their full modded look.
/// Used when /bb is typed outside of GPose.
/// </summary>
public static class NearbyMcdfSaver
{
    private static string _search = string.Empty;
    private static bool _open;

    public static void Open()
    {
        _open = true;
        _search = string.Empty;
    }

    public static void Draw()
    {
        if(!_open)
            return;

        ImGui.SetNextWindowSize(new Vector2(320, 400), ImGuiCond.FirstUseEver);
        if(!ImGui.Begin("Save Nearby Player MCDF###nearby_mcdf_saver", ref _open))
        {
            ImGui.End();
            return;
        }

        ImGui.TextDisabled("Click a nearby player to save their full modded look as an MCDF.");
        ImGui.Separator();

        ImGui.SetNextItemWidth(260);
        if(ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        ImGui.InputTextWithHint("###nearby_mcdf_search", "Search by name...", ref _search, 64);

        if(!Brio.TryGetService<IObjectTable>(out var objectTable))
        {
            ImGui.TextDisabled("Object table unavailable.");
            ImGui.End();
            return;
        }

        var local = objectTable.LocalPlayer;
        var origin = local?.Position ?? Vector3.Zero;

        var players = new List<(IPlayerCharacter Player, float Distance, string World)>();
        for(int i = ActorTableHelpers.OverworldStart; i <= ActorTableHelpers.OverworldEnd; i++)
        {
            if(objectTable[i] is not IPlayerCharacter pc || pc.Address == 0 || pc == local)
                continue;
            if(!string.IsNullOrEmpty(_search) && !pc.Name.TextValue.Contains(_search, StringComparison.OrdinalIgnoreCase))
                continue;
            float dist = Vector3.Distance(origin, pc.Position);
            string world = pc.HomeWorld.Value.Name.ToString();
            players.Add((pc, dist, world));
        }
        players.Sort((a, b) => a.Distance.CompareTo(b.Distance));

        if(players.Count == 0)
        {
            ImGui.TextDisabled(_search.Length > 0 ? "No one by that name nearby." : "No other players nearby.");
        }
        else
        {
            ImGui.TextDisabled($"{players.Count} nearby, closest first. Click to save MCDF.");
            using var child = Dalamud.Interface.Utility.Raii.ImRaii.Child("###nearby_mcdf_list", new Vector2(0, 280), false);
            foreach(var (player, dist, world) in players)
            {
                bool fullyLoaded = false;
                if(Brio.TryGetService<MareCaptureService>(out var mare))
                    fullyLoaded = mare.IsFullyLoaded(player);

                string label = $"{player.Name.TextValue} ({world})  {dist:0.0}y";
                using(ImRaii.Disabled(!fullyLoaded))
                using(ImRaii.PushColor(ImGuiCol.Text, new Vector4(0.55f, 0.55f, 0.55f, 1f), !fullyLoaded))
                {
                    if(ImGui.Selectable($"{label}###mcdf_{player.GameObjectId}"))
                    {
                        if(fullyLoaded && Brio.TryGetService<SaveMcdfNameModal>(out var modal))
                            modal.Open(player, player.Name.TextValue);
                        _open = false;
                    }
                }

                // Status icon
                ImGui.SameLine();
                if(fullyLoaded)
                {
                    ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.2f, 0.85f, 0.3f, 1f));
                    ImGui.TextUnformatted("✓");
                    ImGui.PopStyleColor();
                    if(ImGui.IsItemHovered())
                        ImGui.SetTooltip("Full modded look ready");
                }
                else
                {
                    // Simple spinning indicator
                    float t = (float)(ImGui.GetTime() * 3f) % (MathF.PI * 2);
                    ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.7f, 0.7f, 0.7f, 1f));
                    ImGui.TextUnformatted(MathF.Sin(t) > 0 ? "◐" : "◑");
                    ImGui.PopStyleColor();
                    if(ImGui.IsItemHovered())
                        ImGui.SetTooltip("Still downloading… wait for the green check");
                }
            }
        }

        ImGui.End();
    }
}

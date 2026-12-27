using Brio.Config;
using Brio.Game.Actor;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Brio.UI.Controls.Editors;

/// <summary>
/// "Yoink...": take people out of the scene exactly as they are (see <see cref="YoinkService"/>).
/// Click them in the world, pick them from the list, or take everyone nearby.
/// </summary>
public static class YoinkPicker
{
    public const string Tooltip = "Grab someone exactly as they are right now: same spot, same pose, mid-dance or sitting at the bar.\n"
        + "For a fresh copy that stands in front of your camera, use Nearby Player.";

    private static string _search = string.Empty;
    private static nint _lastPointed;

    /// <summary>Draws the picker. Returns true when it should close.</summary>
    public static bool Draw(IObjectTable objectTable)
    {
        var yoink = YoinkService.Instance;
        var config = ConfigurationService.Instance;
        if(yoink is null || !yoink.Available)
        {
            ImGui.TextDisabled("Yoink needs a BillyBrio update for this version of the game.");
            return false;
        }

        var ui = config.Configuration.Interface;
        float width = 280 * ImGuiHelpers.GlobalScale;

        if(ImBrio.IconButtonWithText(FontAwesomeIcon.HandPointer, "Click people in the world", new Vector2(width, 0)))
        {
            if(global::Brio.Game.WorldObjects.MapObjectPicker.Instance is { } mapPicker)
                mapPicker.Picking = false; // one kind of clicking at a time
            HoverNamesService.Yoinking = true;
            return true;
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Point at someone and click. Keep clicking to grab more.\nRight-click when you're done.");

        bool changed = false;
        bool freeze = ui.YoinkFreezes;
        if(ImBrio.Checkbox("Freeze the moment###yoink_freeze", ref freeze))
        {
            ui.YoinkFreezes = freeze;
            changed = true;
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("They stay at the exact moment you clicked. Press Play on them to let them move again.\nOff: they keep dancing.");
        ImGui.SameLine();
        bool hide = ui.YoinkHidesOriginal;
        if(ImBrio.Checkbox("Hide the real one###yoink_hide", ref hide))
        {
            ui.YoinkHidesOriginal = hide;
            changed = true;
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("So there aren't two of them in the same spot. Only on your screen.\nRemove the yoinked one (or leave GPose) and the real one is back.");
        bool npcs = ui.YoinkNpcs;
        if(ImBrio.Checkbox("NPCs too###yoink_npcs", ref npcs))
        {
            ui.YoinkNpcs = npcs;
            changed = true;
        }

        ImGui.Separator();

        var origin = objectTable.LocalPlayer?.Position ?? Vector3.Zero;
        var people = new List<(ICharacter Person, float Distance, bool Here)>();
        for(int i = ActorTableHelpers.OverworldStart; i <= ActorTableHelpers.OverworldEnd; i++)
        {
            if(objectTable[i] is not ICharacter person || (person is not IPlayerCharacter && !npcs) || !yoink.CanYoink(person))
                continue;
            if(string.IsNullOrWhiteSpace(person.Name.TextValue))
                continue;
            people.Add((person, Vector3.Distance(origin, person.Position), yoink.IsYoinked(person)));
        }
        people.Sort((a, b) => a.Distance.CompareTo(b.Distance));

        float range = ui.YoinkRange;
        ImGui.SetNextItemWidth(width);
        if(ImBrio.FillSlider("###yoink_range", ref range, 2f, 50f, "Within %.0f m of you"))
            ui.YoinkRange = range;
        if(ImGui.IsItemDeactivatedAfterEdit())
            changed = true;

        var close = new List<IGameObject>();
        foreach(var (person, distance, here) in people)
            if(!here && distance <= range && close.Count < YoinkService.MostAtOnce)
                close.Add(person);

        bool picked = false;
        if(yoink.Waiting is var waiting && waiting > 0)
        {
            if(ImBrio.IconButtonWithText(FontAwesomeIcon.Stop, $"Stop ({waiting} to go)###yoink_stop", new Vector2(width, 0)))
                yoink.Stop();
        }
        else using(ImRaii.Disabled(close.Count == 0))
        {
            string label = close.Count == 0 ? "Nobody that close" : close.Count == 1 ? "Yoink 1 person" : $"Yoink all {close.Count}";
            if(ImBrio.IconButtonWithText(FontAwesomeIcon.Users, $"{label}###yoink_all", new Vector2(width, 0)))
            {
                yoink.Yoink(close);
                picked = true;
            }
        }
        if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip($"Up to {YoinkService.MostAtOnce} at a time, closest first. They come over one by one,\nbut all from the same moment.");

        ImGui.SetNextItemWidth(width);
        ImGui.InputTextWithHint("###yoink_search", "Search by name...", ref _search, 64);

        int shown = 0;
        using(var child = ImRaii.Child("###yoink_list", new Vector2(width, MathF.Min(260 * ImGuiHelpers.GlobalScale, Math.Max(1, people.Count) * ImGui.GetTextLineHeightWithSpacing() + 8)), false))
        {
            if(child.Success)
            {
                foreach(var (person, distance, here) in people)
                {
                    var name = person.Name.TextValue;
                    if(_search.Length > 0 && !name.Contains(_search, StringComparison.OrdinalIgnoreCase))
                        continue;
                    shown++;
                    bool pointedAt = person.Address == HoverNamesService.WorldHovered;
                    bool clicked;
                    using(ImRaii.Disabled(here))
                        clicked = ImGui.Selectable($"{name}  [{(here ? "yoinked" : $"{distance:0.0}m")}]###yoink_{person.GameObjectId}", pointedAt);
                    if(pointedAt && person.Address != _lastPointed)
                        ImGui.SetScrollHereY();
                    if(ImGui.IsItemHovered())
                        HoverNamesService.HighlightFromList(person.Address);
                    if(clicked)
                    {
                        yoink.Yoink(person);
                        picked = true;
                    }
                }
                if(shown == 0)
                    ImGui.TextDisabled(_search.Length > 0 ? "No one by that name nearby." : "Nobody nearby.");
            }
        }
        _lastPointed = HoverNamesService.WorldHovered;

        if(changed)
            config.ApplyChange();
        return picked;
    }
}

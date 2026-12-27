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
    public static bool Draw(IObjectTable objectTable, bool inWindow = false)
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

        // In the menu there's a pin next to it: the same thing as a window that stays open.
        float pin = inWindow ? 0 : 25 * ImGuiHelpers.GlobalScale, gap = inWindow ? 0 : ImGui.GetStyle().ItemSpacing.X;
        bool clicking = HoverNamesService.Yoinking;
        bool pressed;
        using(ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.93f, 0.42f, 0.66f, 0.7f), clicking))
            pressed = ImBrio.Button(clicking ? "Clicking is on. Stop###yoink_click" : "Click people in the world###yoink_click", FontAwesomeIcon.HandPointer, new Vector2(width - pin - gap, 0),
                clicking ? "Clicking someone yoinks them. Press to stop."
                : inWindow ? "Point at someone and click. Keep clicking to grab more.\nPress this again when you're done."
                : "Point at someone and click. Keep clicking to grab more.\nRight-click when you're done.");
        if(pressed)
        {
            HoverNamesService.Yoinking = !clicking;
            if(!clicking)
            {
                // One kind of clicking at a time.
                if(global::Brio.Game.WorldObjects.MapObjectPicker.Instance is { } mapPicker)
                    mapPicker.Picking = false;
                global::Brio.UI.Windows.Specialized.ScatterBrushWindow.Instance?.StopClicking();
                return true;
            }
        }
        if(!inWindow && global::Brio.UI.Windows.Specialized.YoinkWindow.Instance is { } window)
        {
            ImGui.SameLine();
            if(ImBrio.FontIconButton("yoink_pin", FontAwesomeIcon.Thumbtack, "Keep Yoink open as its own window"))
            {
                window.IsOpen = true;
                return true;
            }
        }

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
            if(ImBrio.Button($"Stop ({waiting} to go)###yoink_stop", FontAwesomeIcon.Stop, new Vector2(width, 0), "Whoever hasn't come over yet stays where they are."))
                yoink.Stop();
        }
        else using(ImRaii.Disabled(close.Count == 0))
        {
            string label = close.Count == 0 ? "Nobody that close" : close.Count == 1 ? "Yoink 1 person" : $"Yoink all {close.Count}";
            if(ImBrio.Button($"{label}###yoink_all", FontAwesomeIcon.Users, new Vector2(width, 0),
                $"Up to {YoinkService.MostAtOnce} at a time, closest first. They come over one by one,\nbut all from the same moment."))
            {
                yoink.Yoink(close);
                picked = true;
            }
        }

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

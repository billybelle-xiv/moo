using Brio.Game.Actor;
using Brio.MCDF.Game.Services;
using Brio.UI.Modals;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;

namespace Brio.UI.Controls.Editors;

/// <summary>
/// Nearby player MCDF saver: list of players around you. Clicking one opens the save name modal for their full modded look.
/// Used when /bb is typed outside of GPose.
/// </summary>
public static class NearbyMcdfSaver
{
    private static string _search = string.Empty;
    private static bool _open;

    private readonly record struct PlayerKey(ulong Id, nint Address, string Name);
    private enum Look { Unknown, Incomplete, Ready }
    private static readonly Dictionary<PlayerKey, (Look State, long Checked, string Detail)> Status = [];
    private static Task<MareCaptureResult?>? _probe;
    private static PlayerKey _checking;
    private static long _nextProbe;

    private static void Reset()
    {
        _probe = null;
        Status.Clear();
    }

    public static void Open()
    {
        Reset();
        _nextProbe = Environment.TickCount64 + 100;
        _open = true;
        _search = string.Empty;
    }

    public static void Draw()
    {
        if(!_open)
            return;

        ImGui.SetNextWindowSize(new Vector2(520, 420), ImGuiCond.FirstUseEver);
        if(!ImGui.Begin("Save Nearby Player MCDF###nearby_mcdf_saver", ref _open))
        {
            if(!_open) Reset();
            ImGui.End();
            return;
        }

        ImGui.TextDisabled("Hover a circle for file counts. Green checks mean ready.");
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

        var players = new List<(IPlayerCharacter Player, PlayerKey Key, float Distance, string World, Look State, long Last)>();
        for(int i = ActorTableHelpers.OverworldStart; i <= ActorTableHelpers.OverworldEnd; i++)
        {
            if(objectTable[i] is not IPlayerCharacter pc || pc.Address == 0 || pc == local)
                continue;
            if(!string.IsNullOrEmpty(_search) && !pc.Name.TextValue.Contains(_search, StringComparison.OrdinalIgnoreCase))
                continue;
            float dist = Vector3.Distance(origin, pc.Position);
            string world = pc.HomeWorld.Value.Name.ToString();
            var key = new PlayerKey(pc.GameObjectId, pc.Address, pc.Name.TextValue);
            var status = Status.GetValueOrDefault(key);
            players.Add((pc, key, dist, world, status.State, status.Checked));
        }
        players.Sort((a, b) =>
        {
            int order = b.State.CompareTo(a.State);
            return order != 0 ? order : a.Distance.CompareTo(b.Distance);
        });

        var now = Environment.TickCount64;
        IPlayerCharacter? candidate = null;
        PlayerKey candidateKey = default;
        long oldest = long.MaxValue;
        if(players.Count == 0)
        {
            ImGui.TextDisabled(_search.Length > 0 ? "No one by that name nearby." : "No other players nearby.");
        }
        else
        {
            ImGui.TextDisabled($"{players.Count} nearby, modded first, then by distance.");
            using var child = ImRaii.Child("###nearby_mcdf_list", Vector2.Zero, false);
            foreach(var (player, key, dist, world, state, last) in players)
            {
                // Include off-screen players so distant modded looks can rise to the top.
                bool ready = state == Look.Ready;
                if(last < oldest && (last == 0 || now - last >= (ready ? 5000 : 2000)))
                {
                    candidate = player;
                    candidateKey = key;
                    oldest = last;
                }
                float h = ImGui.GetTextLineHeight();
                ImGui.Dummy(new Vector2(h));
                if(ImGui.IsItemVisible())
                {
                    DrawStatus(ImGui.GetItemRectMin() + new Vector2(h / 2), h, ready);
                    if(ImGui.IsItemHovered())
                        ImGui.SetTooltip(Status.TryGetValue(key, out var status)
                            ? status.Detail : "Checking for synced files...");
                }

                ImGui.SameLine();
                float button = ImGui.CalcTextSize("Save MCDF").X + 2 * ImGui.GetStyle().FramePadding.X;
                float width = Math.Max(h, ImGui.GetContentRegionAvail().X - button - ImGui.GetStyle().ItemSpacing.X);
                bool modded;
                using(ImRaii.Disabled(!ready))
                using(ImRaii.PushColor(ImGuiCol.Text, new Vector4(0.7f, 0.7f, 0.7f, 1f), !ready))
                    modded = ImGui.Selectable($"{key.Name} ({world})  {dist:0.0}y###mcdf_{key.Id}",
                        false, ImGuiSelectableFlags.None, new Vector2(width, h));

                ImGui.SameLine();
                bool save = ImGui.SmallButton($"Save MCDF###save_{key.Id}");
                if((save || (ready && modded)) && Brio.TryGetService<SaveMcdfNameModal>(out var modal))
                {
                    modal.Open(player, key.Name);
                    _open = false;
                    break;
                }
            }
        }

        ImGui.End();
        if(!_open)
        {
            Reset();
            return;
        }

        if(_probe is { IsCompleted: true })
        {
            var package = _probe.IsCompletedSuccessfully ? _probe.Result : null;
            if(_probe.IsFaulted)
                _ = _probe.Exception;
            var state = package == null ? Look.Unknown : package.Complete ? Look.Ready : Look.Incomplete;
            if(Status.Count >= 256)
                Status.Clear();
            var detail = package == null
                ? (_probe.IsFaulted ? "Cache lookup failed. Retrying..." : "No synced look found. Check pairing or save vanilla.")
                : $"{package.Provider} — {package.CachedCount} files cached, {package.MissingCount} missing"
                    + (package.InvalidCount > 0 ? $"\n{package.InvalidCount} invalid file entries." : "")
                    + (package.Complete ? "\nReady to save." : "\nAll files are required for a modded save.");
            Status[_checking] = (state, now, detail);
            _probe = null;
            return;
        }

        if(_probe == null && candidate != null && now >= _nextProbe
            && Brio.TryGetService<MareCaptureService>(out var mare))
        {
            _checking = candidateKey;
            _nextProbe = now + 150;
            _probe = mare.CaptureAsync(candidate, preview: true);
        }
    }

    private static void DrawStatus(Vector2 center, float height, bool ready)
    {
        var draw = ImGui.GetWindowDrawList();
        float r = height * 0.38f;
        if(ready)
        {
            var corner = center + new Vector2(-0.28f, 0.62f) * r;
            draw.AddLine(center - new Vector2(r, 0), corner, 0xFF50DA35, 2f);
            draw.AddLine(corner, center + new Vector2(1, -0.8f) * r, 0xFF50DA35, 2f);
            return;
        }

        float angle = (float)(ImGui.GetTime() * 5 % Math.Tau);
        var previous = center + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * r;
        for(int i = 1; i <= 18; i++)
        {
            angle += MathF.PI / 12;
            var next = center + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * r;
            draw.AddLine(previous, next, 0xFFAAAAAA, 2f);
            previous = next;
        }
    }
}

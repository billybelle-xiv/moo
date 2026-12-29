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
    private readonly record struct Check(Look State, long Checked, string Detail, int Missing, long UnchangedSince);
    private static readonly Dictionary<PlayerKey, Check> Status = [];
    private static readonly Dictionary<PlayerKey, Task<MareCaptureResult?>> Probes = [];
    private static HashSet<nint> _online = [];
    private static long _nextRoster;
    private static long _nextRows;
    private static readonly List<(int Index, PlayerKey Key, float Distance, string World)> Rows = [];
    private static long _nextProbe;
    private static int _priorityChecks;

    private static void Reset()
    {
        Probes.Clear();
        _online.Clear();
        Rows.Clear();
        _nextRows = _nextRoster = 0;
        _priorityChecks = 0;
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

        ImGui.TextDisabled("Hover a status icon for file counts. Green checks mean ready.");
        ImGui.Separator();

        ImGui.SetNextItemWidth(260);
        if(ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        if(ImGui.InputTextWithHint("###nearby_mcdf_search", "Search by name...", ref _search, 64))
            _nextRows = 0;

        if(!Brio.TryGetService<IObjectTable>(out var objectTable))
        {
            ImGui.TextDisabled("Object table unavailable.");
            ImGui.End();
            return;
        }

        var now = Environment.TickCount64;
        if(now >= _nextRoster && Brio.TryGetService<MareCaptureService>(out var sync))
        {
            _nextRoster = now + 1000;
            _online = sync.OnlineAddresses();
        }
        // Dictionary.Remove is safe during enumeration on .NET Core 3+.
        foreach(var (key, probe) in Probes)
        {
            if(!probe.IsCompleted)
                continue;
            Probes.Remove(key);
            var package = probe.IsCompletedSuccessfully ? probe.Result : null;
            if(probe.IsFaulted)
                _ = probe.Exception;
            var state = package == null ? Look.Unknown : package.Complete ? Look.Ready : Look.Incomplete;
            if(Status.Count >= 256)
                Status.Clear();
            var detail = package == null
                ? (probe.IsFaulted ? "Cache lookup failed. Retrying..." : "No synced look found. Check pairing or save vanilla.")
                : $"{package.Provider} — {package.CachedCount} files cached, {package.MissingCount} missing"
                    + (package.InvalidCount > 0 ? $"\n{package.InvalidCount} invalid file entries." : "")
                    + (package.Complete ? "\nReady to save." : "\nAll files are required for a modded save.");
            int missing = package?.SkippedCount ?? 0;
            var last = Status.GetValueOrDefault(key);
            var since = last.Checked != 0 && last.State == state && last.Missing == missing ? last.UnchangedSince : now;
            if(state == Look.Incomplete && now - since >= 6000)
                detail += "\nStill missing files. BillyBrio will keep checking automatically.";
            Status[key] = new Check(state, now, detail, missing, since);
        }

        // Cache display values only. Table slots can be reused between updates.
        if(now >= _nextRows)
        {
            _nextRows = now + 250;
            Rows.Clear();
            var local = objectTable.LocalPlayer;
            var origin = local?.Position ?? Vector3.Zero;
            for(int i = ActorTableHelpers.OverworldStart; i <= ActorTableHelpers.OverworldEnd; i++)
            {
                if(objectTable[i] is not IPlayerCharacter pc || pc.Address == 0 || pc == local)
                    continue;
                var name = pc.Name.TextValue;
                if(!name.Contains(_search, StringComparison.OrdinalIgnoreCase)) continue;
                Rows.Add((i, new(pc.GameObjectId, pc.Address, name), Vector3.Distance(origin, pc.Position), pc.HomeWorld.Value.Name.ToString()));
            }
            Rows.Sort((a, b) =>
            {
                int order = Status.GetValueOrDefault(b.Key).State.CompareTo(Status.GetValueOrDefault(a.Key).State);
                return order != 0 ? order : a.Distance.CompareTo(b.Distance);
            });
        }

        IPlayerCharacter? Current(int index, PlayerKey key) =>
            objectTable[index] is IPlayerCharacter pc && pc.Address == key.Address && pc.GameObjectId == key.Id
                && pc.Name.TextValue == key.Name ? pc : null;

        bool priority = false;
        int candidateIndex = -1;
        PlayerKey candidateKey = default;
        long oldest = long.MaxValue;
        if(Rows.Count == 0)
        {
            ImGui.TextDisabled(_search.Length > 0 ? "No one by that name nearby." : "No other players nearby.");
        }
        else
        {
            ImGui.TextDisabled($"{Rows.Count} nearby, modded first, then by distance.");
            using var child = ImRaii.Child("###nearby_mcdf_list", Vector2.Zero, false);
            foreach(var (index, key, dist, world) in Rows)
            {
                var check = Status.GetValueOrDefault(key);
                var state = check.State;
                long last = check.Checked;
                // Include off-screen players so distant modded looks can rise to the top.
                bool ready = state == Look.Ready;
                bool paired = _online.Contains(key.Address) || state == Look.Incomplete;
                long interval = ready ? 5000 : paired ? 750 : 3000;
                // Reserve regular turns for new pairs and other sync providers.
                bool preferred = _priorityChecks >= 8 ? !paired : paired;
                if(!Probes.ContainsKey(key) && (last == 0 || now - last >= interval)
                    && ((preferred && !priority) || (preferred == priority && last < oldest)))
                {
                    candidateIndex = index;
                    candidateKey = key;
                    oldest = last;
                    priority = preferred;
                }
                float h = ImGui.GetTextLineHeight();
                ImGui.Dummy(new Vector2(h));
                if(ImGui.IsItemVisible())
                {
                    var center = ImGui.GetItemRectMin() + new Vector2(h / 2);
                    if(state == Look.Incomplete && now - check.UnchangedSince >= 6000)
                    {
                        var draw = ImGui.GetWindowDrawList();
                        draw.AddLine(center - new Vector2(0, h * 0.35f), center + new Vector2(0, h * 0.1f), 0xFF40BCFF, 2.5f);
                        draw.AddCircleFilled(center + new Vector2(0, h * 0.32f), 1.6f, 0xFF40BCFF);
                    }
                    else if(state == Look.Unknown && last != 0)
                        ImGui.GetWindowDrawList().AddLine(center - new Vector2(h / 3, 0), center + new Vector2(h / 3, 0), 0xFF999999, 2f);
                    else
                        DrawStatus(center, h, ready);
                    if(ImGui.IsItemHovered())
                        ImGui.SetTooltip(check.Detail ?? "Checking for synced files...");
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
                if((save || (ready && modded)) && Current(index, key) is { } player && Brio.TryGetService<SaveMcdfNameModal>(out var modal))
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

        // Rate-limit framework work, but allow independent cache queries to overlap.
        if(Probes.Count < 3 && candidateIndex >= 0 && now >= _nextProbe
            && Current(candidateIndex, candidateKey) is { } candidate
            && Brio.TryGetService<MareCaptureService>(out var mare))
        {
            bool paired = _online.Contains(candidateKey.Address) || Status.GetValueOrDefault(candidateKey).State == Look.Incomplete;
            _priorityChecks = paired ? _priorityChecks + 1 : 0;
            _nextProbe = now + (paired ? 40 : 100);
            Probes[candidateKey] = mare.CaptureAsync(candidate, preview: true);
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

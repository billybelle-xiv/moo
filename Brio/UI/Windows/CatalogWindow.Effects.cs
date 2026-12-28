using Brio.Core;
using Brio.Game.Core;
using Brio.Game.WorldObjects;
using Brio.Game.WorldObjects.Objects;
using Brio.Resources.Extra;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

namespace Brio.UI.Windows;

// BillyBrio: the effects of skills and spells, with names and pictures.
public partial class CatalogWindow
{
    private static readonly string[] s_effectKinds = ["World", .. EffectCatalog.Groups];

    private Task<List<EffectCatalog.Effect>>? _effectsTask;
    private float _effectsRead;
    private List<EffectCatalog.Effect> _effectsShown = [];
    private (object? From, int Group, string Search, bool Hide) _effectsShownFor;
    private Task? _effectsChecked;
    private int _effectsCheckedCount, _effectsHidden;
    private bool _hideEmptyEffects = true;
    private int _effectKind; // 0: the ones from the world
    private string _effectSearch = string.Empty;
    private bool _oneEffect = true;
    private bool _spawningEffect;
    private IWorldObject? _triedEffect;

    /// <summary>True when it drew one of the lists, so the usual one isn't needed.</summary>
    private bool DrawEffectsTab()
    {
        ImBrio.ButtonSelectorStrip("effect_kind", Vector2.Zero, ref _effectKind, s_effectKinds);
        if(_effectKind == 0)
            return false;

        _effectsTask ??= Task.Run(() => Brio.TryGetService<EffectCatalog>(out var catalog) ? catalog.Read(part => _effectsRead = part, _placesStop.Token) : []);
        if(!Ready(_effectsTask, $"Looking up which skill has which effect... {_effectsRead:P0}\nOnly the first time after you start the game.", () => _effectsTask = null))
            return true;
        var all = _effectsTask.Result;
        int group = _effectKind - 1;

        ImBrio.Checkbox("Try one at a time###effect_try", ref _oneEffect);
        ImBrio.AttachToolTip("On: the next one you click takes the place of the last one, so you can look through the list quickly.\nOff: every one you click stays.");
        if(_oneEffect && _triedEffect is { IsValid: true })
        {
            ImGui.SameLine();
            if(ImGui.Button("Keep this one###effect_keep"))
                _triedEffect = null;
            ImBrio.AttachToolTip("It stays, and the next one you click is a new one.");
        }

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("###effect_search", group == EffectCatalog.Skills ? "Search a skill or a job, like Holy or black mage..." : "Search...", ref _effectSearch, 128);

        // Which of them have anything to see: reads every file once, on the side.
        _effectsChecked ??= Task.Run(() => Parallel.ForEach(all, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = _placesStop.Token }, e =>
        {
            EffectSense.Of(e.Path);
            System.Threading.Interlocked.Increment(ref _effectsCheckedCount);
        }));
        bool known = _effectsChecked.IsCompletedSuccessfully;
        ImBrio.Checkbox("Hide the ones with nothing to see###effect_hide", ref _hideEmptyEffects);
        ImBrio.AttachToolTip("Some are only a sound or a shaking camera." + (known ? "" : $"\nStill checking them: {_effectsCheckedCount / (float)Math.Max(1, all.Count):P0}."));

        var wanted = (all, group, _effectSearch, known && _hideEmptyEffects);
        if(!wanted.Equals(_effectsShownFor))
        {
            _effectsShownFor = wanted;
            var words = _effectSearch.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var fitting = all.Where(e => e.Group == group && Array.TrueForAll(words, w => e.Name.Contains(w, StringComparison.OrdinalIgnoreCase) || e.Also.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
            _effectsShown = wanted.Item4 ? [.. fitting.Where(e => EffectSense.Of(e.Path).Shows)] : fitting;
            _effectsHidden = fitting.Count - _effectsShown.Count;
        }

        ImGui.TextDisabled($"{_effectsShown.Count:N0} effects{(_effectsHidden > 0 ? $" ({_effectsHidden:N0} hidden)" : "")}. The pictures show what they're made of.");

        using var list = ImRaii.Child("###effect_list");
        if(!list.Success)
            return true;
        if(_effectsShown.Count == 0)
            ImGui.TextWrapped("Nothing here by that name.");
        else
            DrawEffectGrid();
        return true;
    }

    private unsafe void DrawEffectGrid()
    {
        float tile = 92 * ImGuiHelpers.GlobalScale, gap = ImGui.GetStyle().ItemSpacing.X, text = ImGui.GetTextLineHeight();
        int across = Math.Max(1, (int)((ImGui.GetContentRegionAvail().X + gap) / (tile + gap)));

        var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper());
        clipper.Begin((_effectsShown.Count + across - 1) / across, tile + text + (ImGui.GetStyle().ItemSpacing.Y * 2));
        while(clipper.Step())
        {
            for(int r = clipper.DisplayStart; r < clipper.DisplayEnd; r++)
            {
                for(int i = r * across; i < Math.Min((r + 1) * across, _effectsShown.Count); i++)
                {
                    if(i > r * across)
                        ImGui.SameLine();
                    var effect = _effectsShown[i];
                    using(ImRaii.Group())
                    {
                        var at = ImGui.GetCursorScreenPos();
                        if(ImGui.InvisibleButton($"###effect_{i}", new Vector2(tile)))
                            SpawnEffect(effect);
                        bool hovered = ImGui.IsItemHovered();
                        IconRightClick($"###effect_menu_{i}", ObjectPathKind.VFX, effect.Path, effect.Name, 0);
                        var draw = ImGui.GetWindowDrawList();
                        if(_worldCatalog.Picture(effect.Path, out bool ready, out _) is { } picture)
                        {
                            draw.AddImage(picture.Handle, at, at + new Vector2(tile));
                        }
                        else
                        {
                            draw.AddRectFilled(at, at + new Vector2(tile), ImGui.GetColorU32(ImGuiCol.FrameBg));
                            draw.AddText(at + new Vector2(6 * ImGuiHelpers.GlobalScale), ImGui.GetColorU32(ImGuiCol.TextDisabled), ready ? "No picture" : "...");
                        }
                        if(hovered)
                        {
                            draw.AddRect(at, at + new Vector2(tile), ImGui.GetColorU32(ImGuiCol.ButtonHovered), 0f, ImDrawFlags.None, 2f);
                            using var tip = ImRaii.Tooltip();
                            ImGui.TextUnformatted(effect.Name);
                            if(effect.Also.Length > 0)
                                ImGui.TextDisabled($"Also: {(effect.Also.Length > 120 ? $"{effect.Also[..120]}..." : effect.Also)}");
                            ImGui.TextDisabled("Click to play it, right-click for more.");
                        }
                        ImBrio.TruncatedText(effect.Name, tile);
                    }
                }
            }
        }
        clipper.End();
        clipper.Destroy();
    }

    private async void SpawnEffect(EffectCatalog.Effect effect)
    {
        if(_spawningEffect)
            return;
        if(!_gPoseService.IsGPosing)
        {
            Brio.NotifyInfo("Open GPose first, then you can play effects.");
            return;
        }
        _spawningEffect = true;
        try
        {
            var path = effect.Path;
            int length = await Task.Run(() => EffectLength.Of(path));
            var made = await _worldObjectService.SpawnPieceAsync(ObjectPathKind.VFX, path, effect.Name, Vector3.One, _oneEffect ? _triedEffect : null);
            if(made is not StaticVfxObject vfx)
            {
                Brio.NotifyError($"{effect.Name} couldn't be played.");
                return;
            }
            // Most are over in a second or two: again and again, until you scrub to a moment you like.
            vfx.VfxRefreshIntervalSeconds = Math.Clamp((length + 59) / 60, 2, 31);
            vfx.Expires = DateTime.Now.AddSeconds(vfx.VfxRefreshIntervalSeconds);
            vfx.IsLooping = true;
            _triedEffect = _oneEffect ? made : null;
            _quickAccess.PushRecent(MakeEntry(ObjectPathKind.VFX, path, effect.Name, 0));
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "[Effects] Couldn't play one.");
            Brio.NotifyError($"{effect.Name} couldn't be played.");
        }
        finally
        {
            _spawningEffect = false;
        }
    }
}

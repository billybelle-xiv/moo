using Brio.Game.Actor;
using Brio.Game.GPose;
using Brio.IPC;
using Brio.MCDF.Game.Services;
using Brio.UI.Controls.Core;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

namespace Brio.UI.Modals;

/// <summary>
/// Name an .mcdf saved from a world (or GPose) player via the right-click menu.
/// Files go under the folder set in Settings (default Documents/BillyBrio/Saved MCDFs).
/// </summary>
public class SaveMcdfNameModal : Modal
{
    private readonly MCDFService _mcdfService;
    private readonly IFramework _framework;
    private readonly IToastGui _toastGui;

    private IGameObject? _source;
    private string _playerName = string.Empty;
    private string _fileName = string.Empty;
    private bool _focusInput;
    private bool _busy;

    public static string SavedMcdfFolder =>
        global::Brio.Config.InterfaceConfiguration.ResolveMcdfSaveFolder();

    public SaveMcdfNameModal(MCDFService mcdfService, IFramework framework, IToastGui toastGui)
        : base("Save MCDF##brio_save_mcdf_modal", new(420, 130), ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDecoration)
    {
        _mcdfService = mcdfService;
        _framework = framework;
        _toastGui = toastGui;
    }

    public void Open(IGameObject source, string playerName)
    {
        _source = source;
        _playerName = playerName ?? "Player";
        _fileName = Sanitize(_playerName);
        _focusInput = true;
        _busy = false;
        base.Open();
    }

    public override void OnClose()
    {
        _source = null;
        _playerName = string.Empty;
        _fileName = string.Empty;
        _busy = false;
    }

    public override void DrawContent()
    {
        ImBrio.SeparatorText($"Save MCDF: {_playerName}");
        ImBrio.VerticalPadding(5);

        ImGui.TextUnformatted($"File name (saved under {SavedMcdfFolder})");
        ImGui.SetNextItemWidth(-float.Epsilon);
        if(_focusInput)
        {
            ImGui.SetKeyboardFocusHere();
            _focusInput = false;
        }
        ImGui.InputTextWithHint("##brio_save_mcdf_name", "Name for this look...", ref _fileName, 80);

        ImBrio.VerticalPadding(8);

        float buttonW = (MinimumSize.X / 2) - 10;
        var canSave = !_busy && !string.IsNullOrWhiteSpace(_fileName) && _source is { } s && s.Address != 0;

        using(ImRaii.Disabled(!canSave))
        {
            if(ImGui.Button(_busy ? "Saving..." : "Save", new Vector2(buttonW, 0)))
                _ = SaveAsync();
        }

        ImGui.SameLine();

        if(ImGui.Button("Cancel", new Vector2(buttonW, 0)))
            Close();

        if(!_busy && (ImGui.IsKeyPressed(ImGuiKey.Enter) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter)))
        {
            if(canSave)
                _ = SaveAsync();
        }

        if(ImGui.IsKeyPressed(ImGuiKey.Escape))
            Close();
    }

    private async Task SaveAsync()
    {
        if(_busy || _source is not { } source || source.Address == 0)
            return;

        if(!_mcdfService.IsIPCAvailable)
        {
            _toastGui.ShowError("Penumbra and Glamourer need to be available to save an MCDF.");
            return;
        }

        _busy = true;
        var name = Sanitize(_fileName);
        if(string.IsNullOrEmpty(name))
            name = "Player";

        try
        {
            Directory.CreateDirectory(SavedMcdfFolder);
            var path = Path.Combine(SavedMcdfFolder, name + ".mcdf");
            // Avoid overwrite without notice: append a short stamp if the name is taken.
            if(File.Exists(path))
                path = Path.Combine(SavedMcdfFolder, $"{name} {DateTime.Now:yyyy-MM-dd HH-mm-ss}.mcdf");

            var description = $"{_playerName} (saved by BillyBrio)";
            // Right-click outside GPose: temporarily enter GPose, clone+link like Nearby/Yoink,
            // capture from the unlocked copy, then leave. Gives the full modded look.
            var data = await CaptureFullLookAsync(source).ConfigureAwait(false);
            var ok = data != null && await _mcdfService.WriteCharacterDataToFileAsync(data, description, path).ConfigureAwait(false);

            await _framework.RunOnFrameworkThread(() =>
            {
                if(ok)
                    _toastGui.ShowNormal($"Saved MCDF as {Path.GetFileName(path)}");
                else
                    _toastGui.ShowError("Couldn't save the MCDF. Make sure they're on screen (drawn) and Penumbra can see their mods.");
            }).ConfigureAwait(false);

            if(ok)
                await _framework.RunOnFrameworkThread(Close).ConfigureAwait(false);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "Save MCDF from context menu failed");
            await _framework.RunOnFrameworkThread(() =>
                _toastGui.ShowError("Couldn't save the MCDF. Check the log for details.")).ConfigureAwait(false);
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>
    /// Captures an MCDF without entering GPose. Creates a temporary overworld character,
    /// assigns the source's Penumbra collection to it, copies the visible look, reads from
    /// that temporary actor, then destroys it. Falls back to a multi-sample read of the
    /// source if the temporary actor can't be drawn.
    /// </summary>
    private async Task<global::Brio.MCDF.API.Data.CharacterData?> CaptureFullLookAsync(IGameObject source)
    {
        if(!Brio.TryGetService<ActorSpawnService>(out var spawn) || !Brio.TryGetService<GPoseService>(out var gpose))
            return await _mcdfService.CreatePlayerData(source, keepAllEffects: true).ConfigureAwait(false);

        // Already in GPose: just read the actor (no flash needed).
        if(gpose.IsGPosing)
            return await _mcdfService.CreatePlayerData(source, keepAllEffects: true).ConfigureAwait(false);

        ICharacter? temp = null;
        try
        {
            // Create a temporary battle character outside GPose.
            bool made = false;
            await _framework.RunOnFrameworkThread(() =>
            {
                made = source is ICharacter ic && spawn.CloneCharacter(ic, out temp, SpawnFlags.CopyPosition, disableSpawnCompanion: true);
            }).ConfigureAwait(false);

            if(!made || temp is null)
            {
                Brio.Log.Info("[MCDF] No-flash temporary character failed; using direct source read.");
                return await _mcdfService.CreatePlayerData(source, keepAllEffects: true).ConfigureAwait(false);
            }

            // Give it a moment to exist.
            await Task.Delay(200).ConfigureAwait(false);

            // Assign the source's Penumbra collection so it resolves the same mods.
            if(Brio.TryGetService<global::Brio.IPC.PenumbraService>(out var penumbra))
            {
                try
                {
                    var coll = await _framework.RunOnFrameworkThread(() => penumbra.GetCollectionGuidForObject(source)).ConfigureAwait(false);
                    if(coll is { } id)
                        await _framework.RunOnFrameworkThread(() => penumbra.SetCollectionForObject(temp, id)).ConfigureAwait(false);
                }
                catch(Exception ex) { Brio.Log.Debug(ex, "[MCDF] Couldn't assign collection to temporary character."); }
            }

            // Copy visible equipment/customize so the temporary actor draws the right slots.
            if(source is IPlayerCharacter player)
            {
                for(int i = 0; i < 15; i++)
                {
                    bool ok = await _framework.RunOnFrameworkThread(() => TryCopyVisibleLook(player, temp)).ConfigureAwait(false);
                    if(ok) break;
                    await Task.Delay(80).ConfigureAwait(false);
                }
            }

            // Redraw and wait for resources.
            try { await _mcdfService.Penumbra.Redraw(temp).ConfigureAwait(false); } catch { /* ignore */ }
            await Task.Delay(500).ConfigureAwait(false);

            Brio.Log.Info("[MCDF] Reading full look from temporary overworld character (no GPose).");
            var data = await _mcdfService.CreatePlayerData(temp, keepAllEffects: true).ConfigureAwait(false);
            if(data != null)
                return data;

            Brio.Log.Info("[MCDF] Temporary character returned no data; falling back to source.");
            return await _mcdfService.CreatePlayerData(source, keepAllEffects: true).ConfigureAwait(false);
        }
        finally
        {
            if(temp is not null)
            {
                try { await _framework.RunOnFrameworkThread(() => spawn.DestroyObject(temp)).ConfigureAwait(false); }
                catch { /* ignore */ }
            }
        }
    }

    private static unsafe bool TryCopyVisibleLook(IPlayerCharacter source, ICharacter copy)
    {
        if(source.Address == 0 || copy.Address == 0)
            return false;
        var src = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)source.Address;
        var dst = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)copy.Address;
        var draw = src->GameObject.DrawObject;
        if(draw == null)
            return false;
        var baseChara = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)draw;
        if(baseChara->GetModelType() != FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase.ModelType.Human)
            return true;
        var human = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Human*)baseChara;
        dst->DrawData.CustomizeData = human->Customize;
        for(int i = 0; i < 10; i++)
        {
            dst->DrawData.EquipmentModelIds[i] = human->EquipmentModelIds[i];
            dst->DrawData.EquipmentStainIds[i] = human->EquipmentStainIds[i];
        }
        return true;
    }

    private static string Sanitize(string? name)
    {
        var safe = string.Concat((name ?? "Player").Select(c =>
            char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' || c == '\'' ? c : '_')).Trim();
        return safe.Length == 0 ? "Player" : safe;
    }
}

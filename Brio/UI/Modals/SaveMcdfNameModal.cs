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
    /// Captures a full MCDF. Outside GPose, briefly enters GPose, clones and links
    /// the target (same as Nearby/Yoink), reads from the unlocked copy, then leaves.
    /// Also tries unlocking Glamourer first so the design is available.
    /// </summary>
    private async Task<global::Brio.MCDF.API.Data.CharacterData?> CaptureFullLookAsync(IGameObject source)
    {
        // Try Mare first — it has the full package cached outside GPose.
        if(Brio.TryGetService<MareCaptureService>(out var mare))
        {
            var mareData = await _framework.RunOnFrameworkThread(() => mare.TryCapture(source)).ConfigureAwait(false);
            if(mareData is not null && mareData.FileReplacements.Count > 0)
            {
                Brio.Log.Info("[MCDF] Using Mare package: {n} files", mareData.FileReplacements.Count);
                return await BuildFromMareAsync(source, mareData).ConfigureAwait(false);
            }
        }

        if(!Brio.TryGetService<GPoseService>(out var gpose) || !Brio.TryGetService<ActorSpawnService>(out var spawn))
            return await _mcdfService.CreatePlayerData(source, keepAllEffects: true).ConfigureAwait(false);

        // Try unlocking Glamourer so GetState returns the design.
        if(Brio.TryGetService<GlamourerService>(out var glam))
        {
            try { await _framework.RunOnFrameworkThread(() => glam.UnlockOnly(source)).ConfigureAwait(false); }
            catch { /* locked by another key is fine */ }
        }

        bool wasInGPose = gpose.IsGPosing;
        ICharacter? tempCopy = null;

        try
        {
            if(!wasInGPose)
            {
                Brio.Log.Info("[MCDF] Right-click outside GPose — brief enter to capture full look.");
                await _framework.RunOnFrameworkThread(() => gpose.EnterGPose()).ConfigureAwait(false);
                for(int i = 0; i < 40 && !gpose.IsGPosing; i++)
                    await Task.Delay(50).ConfigureAwait(false);
                if(!gpose.IsGPosing)
                {
                    Brio.Log.Warning("[MCDF] Couldn't enter GPose; falling back to direct read.");
                    return await _mcdfService.CreatePlayerData(source, keepAllEffects: true).ConfigureAwait(false);
                }
            }

            bool cloned = false;
            await _framework.RunOnFrameworkThread(() =>
            {
                cloned = source is ICharacter ic && spawn.CloneCharacter(ic, out tempCopy, SpawnFlags.CopyPosition | SpawnFlags.InFrontOfCamera, disableSpawnCompanion: true);
            }).ConfigureAwait(false);

            if(!cloned || tempCopy is null)
            {
                Brio.Log.Warning("[MCDF] Couldn't spawn temporary copy; falling back to direct read.");
                return await _mcdfService.CreatePlayerData(source, keepAllEffects: true).ConfigureAwait(false);
            }

            await Task.Delay(500).ConfigureAwait(false);

            try { await _mcdfService.LinkCopyToPlayerAsync(source, tempCopy).ConfigureAwait(false); }
            catch(Exception ex) { Brio.Log.Debug(ex, "[MCDF] Temporary link failed."); }

            if(Brio.TryGetService<GlamourerService>(out var glam2))
            {
                try { await _framework.RunOnFrameworkThread(() => glam2.CopyTo(source, tempCopy)).ConfigureAwait(false); }
                catch { /* locked is fine */ }
            }

            // Give Penumbra time to finish applying the full mod set to the temporary copy.
            await Task.Delay(1500).ConfigureAwait(false);
            try { await _mcdfService.LinkCopyToPlayerAsync(source, tempCopy).ConfigureAwait(false); }
            catch { /* ignore */ }

            // Force a redraw so resources fully resolve, then wait again.
            try
            {
                if(Brio.TryGetService<PenumbraService>(out var pen))
                    await _framework.RunOnFrameworkThread(() => pen.Redraw(tempCopy)).ConfigureAwait(false);
            }
            catch { /* redraw optional */ }

            await Task.Delay(2000).ConfigureAwait(false);

            Brio.Log.Info("[MCDF] Reading full look from temporary GPose copy (after extended wait).");
            return await _mcdfService.CreatePlayerData(tempCopy, keepAllEffects: true).ConfigureAwait(false);
        }
        finally
        {
            if(tempCopy is not null)
            {
                try { await _framework.RunOnFrameworkThread(() => spawn.DestroyObject(tempCopy)).ConfigureAwait(false); }
                catch { /* ignore */ }
            }
            if(!wasInGPose && gpose.IsGPosing)
            {
                try { await _framework.RunOnFrameworkThread(() => gpose.ExitGPose()).ConfigureAwait(false); }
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
            dst->DrawData.EquipmentModelIds[i] = human->EquipmentModels[i];
        }
        return true;
    }

    private async Task<global::Brio.MCDF.API.Data.CharacterData?> BuildFromMareAsync(IGameObject source, MareCaptureResult mare)
    {
        // Build a CharacterData the same way CreatePlayerData does, but with Mare's files.
        var data = await _mcdfService.CreatePlayerData(source, keepAllEffects: true).ConfigureAwait(false);
        if(data is null)
            return null;

        // Overlay Mare's file set and design.
        if(mare.FileReplacements.Count > 0)
        {
            data.FileReplacements[global::Brio.MCDF.API.Data.Enum.ObjectKind.Player] =
                mare.FileReplacements.Select(f => f.ToFileReplacementDto()).ToList();
        }
        if(!string.IsNullOrEmpty(mare.GlamourerString))
            data.GlamourerData[global::Brio.MCDF.API.Data.Enum.ObjectKind.Player] = mare.GlamourerString;
        if(!string.IsNullOrEmpty(mare.ManipulationString))
            data.ManipulationData = mare.ManipulationString;
        if(!string.IsNullOrEmpty(mare.CustomizePlusString))
            data.CustomizePlusData[global::Brio.MCDF.API.Data.Enum.ObjectKind.Player] = mare.CustomizePlusString;

        Brio.Log.Info("[MCDF] Mare overlay applied: {files} files", mare.FileReplacements.Count);
        return data;
    }

    private static string Sanitize(string? name)
    {
        var safe = string.Concat((name ?? "Player").Select(c =>
            char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' || c == '\'' ? c : '_')).Trim();
        return safe.Length == 0 ? "Player" : safe;
    }
}

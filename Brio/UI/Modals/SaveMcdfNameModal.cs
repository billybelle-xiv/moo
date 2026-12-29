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
    private MareCaptureResult? lastMareResult;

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
            // Reflection into the loaded sync service for the full package.
            var data = await CaptureFullLookAsync(source).ConfigureAwait(false);
            bool fullLook = data != null
                            && (lastMareResult?.SkippedCount ?? 0) == 0
                            && (lastMareResult?.FileReplacements.Count ?? 0) > 50;

            bool ok = false;
            if(fullLook)
                ok = await _mcdfService.WriteCharacterDataToFileAsync(data!, description, path).ConfigureAwait(false);

            await _framework.RunOnFrameworkThread(() =>
            {
                if(ok && fullLook)
                    _toastGui.ShowNormal($"Saved full modded MCDF as {Path.GetFileName(path)}");
                else
                    _toastGui.ShowError("Couldn't save the MCDF. Wait until the green check appears (full modded look must be fully downloaded).");
            }).ConfigureAwait(false);

            if(ok && fullLook)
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
        // Reflection into the loaded sync service (same approach as Snappy).
        // This is the only path that can get the full package outside GPose.
        if(Brio.TryGetService<MareCaptureService>(out var mare))
        {
            var mareData = await _framework.RunOnFrameworkThread(() => mare.TryCapture(source)).ConfigureAwait(false);
            if(mareData is not null && mareData.FileReplacements.Count > 0)
            {
                lastMareResult = mareData;
                Brio.Log.Info("[MCDF] Using sync package: {n} files, skipped {s}", mareData.FileReplacements.Count, mareData.SkippedCount);
                return await BuildFromMareAsync(source, mareData).ConfigureAwait(false);
            }
        }

        Brio.Log.Warning("[MCDF] No sync service returned a package for this player. They must be paired on a supported service (PlayerSync, Lightless Sync, Sundouleia, etc.).");
        return null;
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
            // Store path mapping for export
            data.HashToPath = mare.HashToPath;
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

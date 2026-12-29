using Brio.MCDF.Game.Services;
using Brio.UI.Controls.Core;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using CharacterData = Brio.MCDF.API.Data.CharacterData;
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
    private bool _vanilla;
    private ulong _sourceId;
    private int _sourceIndex;
    private readonly IObjectTable _objects;

    public static string SavedMcdfFolder =>
        global::Brio.Config.InterfaceConfiguration.ResolveMcdfSaveFolder();

    public SaveMcdfNameModal(MCDFService mcdfService, IFramework framework, IToastGui toastGui, IObjectTable objects)
        : base("Save MCDF##brio_save_mcdf_modal", new(420, 130), ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDecoration)
    {
        _mcdfService = mcdfService;
        _framework = framework;
        _toastGui = toastGui;
        _objects = objects;
    }

    public void Open(IGameObject source, string playerName, bool vanilla = false)
    {
        _source = source;
        _sourceId = source.GameObjectId;
        _sourceIndex = source.ObjectIndex;
        _vanilla = vanilla;
        _playerName = playerName ?? "Player";
        _fileName = Sanitize(_playerName) + (vanilla ? " Vanilla" : "");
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
        ImBrio.SeparatorText(_vanilla ? $"Save Vanilla MCDF: {_playerName}" : $"Save MCDF: {_playerName}");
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

        if(_objects[_sourceIndex] is not ICharacter current || current.Address != source.Address
            || current.GameObjectId != _sourceId || current.Name.TextValue != _playerName)
        {
            _toastGui.ShowError("That player is no longer available.");
            return;
        }

        var vanilla = _vanilla;
        if(!vanilla && !_mcdfService.IsIPCAvailable)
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
            if(!Brio.TryGetService<MareCaptureService>(out var mare))
                return;

            // SaveAsync starts on the framework thread. Capture before yielding.
            CharacterData? data;
            if(vanilla)
            {
                data = mare.CaptureVanilla(current);
                if(data is null)
                {
                    _toastGui.ShowError("Couldn't read the base appearance. Check that Glamourer is loaded and compatible.");
                    return;
                }
            }
            else
            {
                // Always recheck the complete package. Popup status may be stale.
                var package = mare.TryCapture(current);
                if(package is null || package.SkippedCount != 0 || package.FileReplacements.Count <= 50)
                {
                    _toastGui.ShowError("Full modded look unavailable. Check pairing and wait for all files to download.");
                    return;
                }
                data = await BuildFromMareAsync(current, package).ConfigureAwait(false);
            }

            var ok = data is not null && await _mcdfService.WriteCharacterDataToFileAsync(data, description, path).ConfigureAwait(false);
            await _framework.RunOnFrameworkThread(() =>
            {
                if(ok)
                {
                    var kind = vanilla ? "vanilla" : "full modded";
                    _toastGui.ShowNormal($"Saved {kind} MCDF as {Path.GetFileName(path)}");
                    Close();
                }
                else
                    _toastGui.ShowError("Couldn't save the MCDF. Check the log for details.");
            }).ConfigureAwait(false);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "Save MCDF failed");
            await _framework.RunOnFrameworkThread(() =>
                _toastGui.ShowError("Couldn't save the MCDF. Check the log for details.")).ConfigureAwait(false);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task<CharacterData?> BuildFromMareAsync(IGameObject source, MareCaptureResult mare)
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

        return data;
    }

    private static string Sanitize(string? name)
    {
        var safe = string.Concat((name ?? "Player").Select(c =>
            char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' || c == '\'' ? c : '_')).Trim();
        return safe.Length == 0 ? "Player" : safe;
    }
}

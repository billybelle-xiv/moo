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
using System.Collections.Generic;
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
    private volatile bool _busy;
    private volatile bool _verifying;
    private bool _retry;
    private bool _vanilla;
    private ulong _sourceId;
    private int _sourceIndex;
    private readonly IObjectTable _objects;

    public static string SavedMcdfFolder =>
        global::Brio.Config.InterfaceConfiguration.ResolveMcdfSaveFolder();

    public SaveMcdfNameModal(MCDFService mcdfService, IFramework framework, IToastGui toastGui, IObjectTable objects)
        : base("Save MCDF##brio_save_mcdf_modal", new(440, 165), ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDecoration)
    {
        _mcdfService = mcdfService;
        _framework = framework;
        _toastGui = toastGui;
        _objects = objects;
    }

    public void Open(IGameObject source, string playerName)
    {
        if(_busy)
        {
            _toastGui.ShowError("Wait for the current MCDF save to finish.");
            return;
        }
        _source = source;
        _sourceId = source.GameObjectId;
        _sourceIndex = source.ObjectIndex;
        _retry = false;
        _vanilla = false;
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
    }

    public override void DrawContent()
    {
        ImBrio.SeparatorText($"Save MCDF: {_playerName}");
        using(ImRaii.Disabled(_busy))
        {
            if(ImGui.Checkbox("Save vanilla instead (no mods)", ref _vanilla))
            {
                var name = Sanitize(_playerName);
                if(_fileName == name || _fileName == name + " Vanilla")
                    _fileName = _vanilla ? name + " Vanilla" : name;
            }
        }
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
            if(ImGui.Button(_busy ? (_verifying ? "Verifying..." : "Saving...") : (_retry ? "Retry" : "Save"), new Vector2(buttonW, 0)))
                _ = SaveAsync();
        }

        ImGui.SameLine();

        using(ImRaii.Disabled(_busy))
            if(ImGui.Button("Cancel", new Vector2(buttonW, 0)))
                Close();

        if(!_busy && (ImGui.IsKeyPressed(ImGuiKey.Enter) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter)))
        {
            if(canSave)
                _ = SaveAsync();
        }

        if(!_busy && ImGui.IsKeyPressed(ImGuiKey.Escape))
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

        var sourceIndex = _sourceIndex;
        var sourceId = _sourceId;
        var playerName = _playerName;
        var vanilla = _vanilla;
        if(!vanilla && !_mcdfService.IsIPCAvailable)
        {
            _toastGui.ShowError("Penumbra and Glamourer need to be available to save an MCDF.");
            return;
        }

        _verifying = false;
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
                path = Path.Combine(SavedMcdfFolder, $"{name} {DateTime.Now:yyyy-MM-dd HH-mm-ss-fff}.mcdf");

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
                var package = await mare.CaptureAsync(current, preview: false).ConfigureAwait(false);
                if(package is null || !package.Complete)
                {
                    var reason = package == null ? "No synced look found. Check pairing or select vanilla."
                        : $"{package.CachedCount} cached, {package.MissingCount} missing, {package.InvalidCount} invalid. No MCDF saved.";
                    await _framework.RunOnFrameworkThread(() => _toastGui.ShowError(reason)).ConfigureAwait(false);
                    return;
                }
                data = await _framework.RunOnTick(async () =>
                {
                    if(_objects[sourceIndex] is not ICharacter player || player.Address != current.Address
                        || player.GameObjectId != sourceId || player.Name.TextValue != playerName)
                        return null;
                    return await BuildFromMareAsync(player, package).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }

            var ok = data is not null && await _mcdfService.WriteCharacterDataToFileAsync(data, description, path, () => _verifying = true, overwrite: false).ConfigureAwait(false);
            await _framework.RunOnFrameworkThread(() =>
            {
                if(ok)
                {
                    var kind = vanilla ? "vanilla" : "full modded";
                    var files = data!.FileReplacements.GetValueOrDefault(global::Brio.MCDF.API.Data.Enum.ObjectKind.Player);
                    var count = files?.Select(f => f.Hash).Where(h => h.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count() ?? 0;
                    _toastGui.ShowNormal($"Saved and verified {kind} MCDF • {count} files • {Path.GetFileName(path)}");
                    Close();
                }
                else
                {
                    _retry = true;
                    _toastGui.ShowError("Save or verification failed. Check the log and retry.");
                }
            }).ConfigureAwait(false);
        }
        catch(Exception ex)
        {
            _retry = true;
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
        // A complete sync package already includes the design. Avoid redrawing
        // the player and re-hashing every visible resource just to replace it.
        var data = string.IsNullOrEmpty(mare.GlamourerString)
            ? await _mcdfService.CreatePlayerData(source, keepAllEffects: true).ConfigureAwait(false)
            : new CharacterData();
        if(data is null)
            return null;

        mare.ApplyTo(data);
        return data;
    }

    private static string Sanitize(string? name)
    {
        var safe = string.Concat((name ?? "Player").Select(c =>
            char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' || c == '\'' ? c : '_')).Trim();
        return global::Brio.Core.SafeFile.Name(safe, "Player");
    }
}

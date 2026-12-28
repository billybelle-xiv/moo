using Brio.MCDF.Game.Services;
using Brio.UI.Controls.Core;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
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
            // keepAllEffects so VFX/effects on the look are kept when you load this later.
            var data = await _mcdfService.CreatePlayerData(source, keepAllEffects: true).ConfigureAwait(false);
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

    private static string Sanitize(string? name)
    {
        var safe = string.Concat((name ?? "Player").Select(c =>
            char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' || c == '\'' ? c : '_')).Trim();
        return safe.Length == 0 ? "Player" : safe;
    }
}

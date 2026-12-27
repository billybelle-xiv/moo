using Brio.Config;
using Brio.Resources;
using Dalamud.Game;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Collections.Generic;

namespace Brio.Game.GPose;

/// <summary>
/// BillyBrio: hides the game's own windows while in GPose (Group Pose Settings, the
/// GPose tips panel, the chat and the rest), so only BillyBrio's windows are on screen.
/// Hidden windows are switched off the same way the game hides them, so they can't be
/// clicked either. They come back when you turn it off or leave GPose.
/// </summary>
public unsafe class GameWindowHider : IDisposable
{
    private readonly IFramework _framework;
    private readonly GPoseService _gPoseService;
    private readonly ConfigurationService _configService;

    // Windows we hid -> whether they were already on screen before GPose started.
    private readonly Dictionary<(nint, ushort), bool> _hidden = [];

    // Windows on screen in the normal game (outside GPose), refreshed every frame.
    private readonly HashSet<(nint, ushort)> _shownOutsideGPose = [];

    public int HiddenCount => _hidden.Count;

    /// <summary>
    /// While true (a BillyBrio screenshot is being taken), every game window and HUD element
    /// is hidden; they all come back when it's set back to false.
    /// </summary>
    public static volatile bool CaptureHideAll;

    /// <summary>BillyBrio's portrait previewer couldn't keep the game's windows upright: hide them (End Group Pose stays).</summary>
    public static volatile bool PreviewHide;
    private readonly HashSet<(nint, ushort)> _captureHidden = [];

    public GameWindowHider(IFramework framework, GPoseService gPoseService, ConfigurationService configService)
    {
        _framework = framework;
        _gPoseService = gPoseService;
        _configService = configService;

        _framework.Update += OnFrameworkUpdate;
        _gPoseService.OnGPoseStateChange += OnGPoseStateChange;
    }

    // Its number too: a window that opens later can get the place in memory of one that closed.
    private static (nint, ushort) Key(AtkUnitBase* addon) => ((nint)addon, addon->Id);

    private readonly Dictionary<(nint, ushort), bool> _isChat = []; // reading a window's name every frame adds up

    private bool IsChat(AtkUnitBase* addon)
    {
        var key = Key(addon);
        if(!_isChat.TryGetValue(key, out var chat))
            _isChat[key] = chat = addon->NameString.StartsWith("ChatLog", StringComparison.Ordinal);
        return chat;
    }

    // ---------- The End Group Pose window is never hidden ----------

    private HashSet<string>? _endTexts;
    private readonly Dictionary<(nint, ushort), bool> _keepCache = [];
    private bool _loggedWindows;

    /// <summary>The game's own "End Group Pose" button text, in English and your game's language.</summary>
    private HashSet<string> EndTexts()
    {
        if(_endTexts != null)
            return _endTexts;

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var english = GameDataProvider.Instance.GetExcelSheet<Lumina.Excel.Sheets.Addon>(ClientLanguage.English);
            var local = GameDataProvider.Instance.GetExcelSheet<Lumina.Excel.Sheets.Addon>();
            foreach(var row in english)
            {
                var text = row.Text.ToString().Trim().TrimEnd('?', '\uFF1F', '.', '!').Trim();
                if(text.Length == 0 || text.Length > 40 || !text.Contains("Group Pose", StringComparison.OrdinalIgnoreCase))
                    continue;
                if(!(text.StartsWith("End", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Exit", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Quit", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Leave", StringComparison.OrdinalIgnoreCase)))
                    continue;
                set.Add(text);
                if(local.TryGetRow(row.RowId, out var localRow))
                {
                    var localText = localRow.Text.ToString().Trim().TrimEnd('?', '\uFF1F', '.', '!').Trim();
                    if(localText.Length > 0)
                        set.Add(localText);
                }
            }
            Brio.Log.Info($"[BillyBrio] Windows showing these are never hidden: {string.Join(" | ", set)}");
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "[BillyBrio] Couldn't read the game's End Group Pose text.");
        }
        _endTexts = set;
        return set;
    }

    /// <summary>Is this the End Group Pose window? (Checked by name, then by the button text it shows.)</summary>
    private bool IsEndGroupPoseWindow(AtkUnitBase* addon)
    {
        var key = Key(addon);
        if(_keepCache.TryGetValue(key, out var keep))
            return keep;

        keep = false;
        try
        {
            var name = addon->NameString;
            // Confirmation boxes ("End group pose?  Yes / No" and the like) are never hidden:
            // a hidden question can't be answered.
            if(name.StartsWith("SelectYesno", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("SelectOk", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("SelectString", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("SelectIconString", StringComparison.OrdinalIgnoreCase))
            {
                _keepCache[key] = true;
                return true;
            }
            bool gposeName = name.Contains("GPose", StringComparison.OrdinalIgnoreCase) || name.Contains("GroupPose", StringComparison.OrdinalIgnoreCase);
            if(gposeName && (name.Contains("End", StringComparison.OrdinalIgnoreCase) || name.Contains("Exit", StringComparison.OrdinalIgnoreCase)))
                keep = true;
            else
                keep = ShowsText(&addon->UldManager, EndTexts(), 0);
            if(keep)
                Brio.Log.Info($"[BillyBrio] \"{name}\" is the End Group Pose window: it stays on screen.");
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, "[BillyBrio] Couldn't check a game window.");
        }
        _keepCache[key] = keep;
        return keep;
    }

    private static bool ShowsText(AtkUldManager* uld, HashSet<string> texts, int depth)
    {
        if(uld == null || texts.Count == 0 || depth > 4 || uld->NodeList == null)
            return false;
        int count = Math.Min((int)uld->NodeListCount, 512);
        for(int i = 0; i < count; i++)
        {
            var node = uld->NodeList[i];
            if(node == null)
                continue;
            if(node->Type == NodeType.Text)
            {
                var text = ((AtkTextNode*)node)->NodeText.ToString().Trim().TrimEnd('?', '\uFF1F', '.', '!').Trim();
                if(text.Length > 0 && texts.Contains(text))
                    return true;
            }
            else if((ushort)node->Type >= 1000)
            {
                var component = ((AtkComponentNode*)node)->Component;
                if(component != null && ShowsText(&component->UldManager, texts, depth + 1))
                    return true;
            }
        }
        return false;
    }

    private uint _outsideFrame;

    private void OnFrameworkUpdate(IFramework framework)
    {
        // Outside GPose this only takes note of which windows are open: a few times a second is plenty.
        if(!_gPoseService.IsGPosing && ++_outsideFrame % 10 != 0)
            return;

        var manager = RaptureAtkUnitManager.Instance();
        if(manager == null)
            return;

        var list = manager->AtkUnitManager.AllLoadedUnitsList;
        int count = Math.Min((int)list.Count, 256);

        if(!_gPoseService.IsGPosing)
        {
            // Remember what the normal game shows, so leaving GPose can put back
            // exactly that (and not GPose's own windows, which the game closes itself).
            _shownOutsideGPose.Clear();
            for(int i = 0; i < count; i++)
            {
                var addon = list.Entries[i].Value;
                if(addon != null && addon->IsVisible)
                    _shownOutsideGPose.Add(Key(addon));
            }
            return;
        }

        // Screenshot in progress: hide the whole HUD (put back right after).
        if(CaptureHideAll)
        {
            for(int i = 0; i < count; i++)
            {
                var addon = list.Entries[i].Value;
                if(addon == null || !addon->IsVisible)
                    continue;
                addon->IsVisible = false;
                _captureHidden.Add(Key(addon));
            }
            return;
        }
        if(_captureHidden.Count > 0)
        {
            for(int i = 0; i < count; i++)
            {
                var addon = list.Entries[i].Value;
                if(addon != null && _captureHidden.Contains(Key(addon)))
                    addon->IsVisible = true;
            }
            _captureHidden.Clear();
        }

        var config = _configService.Configuration.Interface;
        if(!config.HideGameWindowsInGPose && !PreviewHide)
        {
            RestoreAll(onlyNormalGameWindows: false);
            return;
        }

        var screen = Dalamud.Bindings.ImGui.ImGui.GetIO().DisplaySize;
        float screenArea = Math.Max(1f, screen.X * screen.Y);

        // Once per GPose: note the game's windows in the log (helps if one needs special treatment).
        if(!_loggedWindows)
        {
            _loggedWindows = true;
            var names = new List<string>();
            for(int i = 0; i < count; i++)
            {
                var addon = list.Entries[i].Value;
                if(addon != null && addon->IsVisible)
                    names.Add(addon->NameString);
            }
            Brio.Log.Info($"[BillyBrio] Game windows in GPose: {string.Join(", ", names)}");
        }

        // The End Group Pose window always stays (and comes back if an older version hid it).
        for(int i = 0; i < count; i++)
        {
            var addon = list.Entries[i].Value;
            if(addon != null && !addon->IsVisible && _hidden.ContainsKey(Key(addon)) && IsEndGroupPoseWindow(addon))
            {
                addon->IsVisible = true;
                _hidden.Remove(Key(addon));
            }
        }

        for(int i = 0; i < count; i++)
        {
            var addon = list.Entries[i].Value;
            if(addon == null || !addon->IsVisible)
                continue;

            if(config.KeepChatWhenHidingGameWindows && IsChat(addon))
                continue;

            if(IsEndGroupPoseWindow(addon))
                continue;

            // Only real windows: leave full-screen layers (fades, loading screens,
            // name plates) and invisible helpers alone.
            if(!global::Brio.Game.World.FlatBackgroundRenderer.VisibleBounds(addon, out var x0, out var y0, out var x1, out var y1))
                continue;
            float area = (x1 - x0) * (y1 - y0);
            if(area > screenArea * 0.5f)
                continue;

            addon->IsVisible = false;
            _hidden[Key(addon)] = _shownOutsideGPose.Contains(Key(addon));
        }

        // Turned chat back on: show it again.
        if(config.KeepChatWhenHidingGameWindows && _hidden.Count > 0)
        {
            for(int i = 0; i < count; i++)
            {
                var addon = list.Entries[i].Value;
                if(addon != null && _hidden.ContainsKey(Key(addon)) && IsChat(addon))
                {
                    addon->IsVisible = true;
                    _hidden.Remove(Key(addon));
                }
            }
        }
    }

    /// <summary>GPose ended (or the plugin closed) in the middle of a shot: the HUD that was hidden for it comes back.</summary>
    private void RestoreCaptured(bool onlyNormalGameWindows)
    {
        if(_captureHidden.Count == 0)
            return;
        var manager = RaptureAtkUnitManager.Instance();
        if(manager != null)
        {
            var list = manager->AtkUnitManager.AllLoadedUnitsList;
            int count = Math.Min((int)list.Count, 256);
            for(int i = 0; i < count; i++)
            {
                var addon = list.Entries[i].Value;
                if(addon != null && _captureHidden.Contains(Key(addon)) && (!onlyNormalGameWindows || _shownOutsideGPose.Contains(Key(addon))))
                    addon->IsVisible = true;
            }
        }
        _captureHidden.Clear();
    }

    /// <summary>Shows the windows we hid that are still loaded.</summary>
    private void RestoreAll(bool onlyNormalGameWindows)
    {
        if(_hidden.Count == 0)
            return;

        int restored = 0;
        var manager = RaptureAtkUnitManager.Instance();
        if(manager != null)
        {
            var list = manager->AtkUnitManager.AllLoadedUnitsList;
            int count = Math.Min((int)list.Count, 256);
            for(int i = 0; i < count; i++)
            {
                var addon = list.Entries[i].Value;
                if(addon == null || !_hidden.TryGetValue(Key(addon), out var wasNormal))
                    continue;
                if(onlyNormalGameWindows && !wasNormal)
                    continue;
                addon->IsVisible = true;
                // Make sure its contents are switched on too, so it really shows again.
                if(addon->RootNode != null && !addon->RootNode->IsVisible())
                    addon->RootNode->ToggleVisibility(true);
                restored++;
            }
        }

        Brio.Log.Info($"[BillyBrio] Brought back {restored} of {_hidden.Count} hidden game windows.");
        _hidden.Clear();
    }

    private void OnGPoseStateChange(bool newState)
    {
        // Leaving GPose: bring back the normal game's windows (chat etc.);
        // GPose's own windows are closed by the game.
        if(!newState)
        {
            RestoreCaptured(onlyNormalGameWindows: true);
            RestoreAll(onlyNormalGameWindows: true);
        }
        _isChat.Clear();
        _keepCache.Clear(); // windows get rebuilt between GPose sessions
        _loggedWindows = false;
    }

    public void Dispose()
    {
        _framework.Update -= OnFrameworkUpdate;
        _gPoseService.OnGPoseStateChange -= OnGPoseStateChange;
        RestoreCaptured(onlyNormalGameWindows: !_gPoseService.IsGPosing);
        RestoreAll(onlyNormalGameWindows: !_gPoseService.IsGPosing);
        GC.SuppressFinalize(this);
    }
}

using Brio.Core;
using Brio.UI.Theming;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Newtonsoft.Json;
using System;
using System.Numerics;

namespace Brio.UI.Controls.Stateless;

public static partial class ImBrio
{
    /// <summary>
    /// The little eye: click to see how it was before, click again for how it is now. It lights up while "before" shows.
    /// Right-click makes how it is now the new "before".
    /// </summary>
    public static void CompareEye(string id, bool canCompare, bool showsBefore, Action toggle, Action fromHere, Vector2? size = null, string? text = null)
    {
        using(ImRaii.Disabled(!canCompare && !showsBefore))
        using(ImRaii.PushColor(ImGuiCol.Button, ThemeManager.CurrentTheme.Accent.AccentColor, showsBefore))
        {
            bool clicked = text is null
                ? FontIconButton(id, FontAwesomeIcon.Eye, size: size)
                : ImGui.Button($"{(showsBefore ? "Before" : text)}###{id}", size ?? default);
            if(clicked)
                toggle();
        }
        if(ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            fromHere();
            Brio.PopToast("The eye now compares with how it is right now.", "BillyBrio");
        }
        AttachToolTip(showsBefore ? "This is how it was before. Click to go back to how it is now."
            : canCompare ? "Compare: click to see how it was before your changes, click again to come back.\nRight-click: compare with how it is right now from here on."
            : "Compare: change something first, then this flips between before and now.");
    }
}

/// <summary>The compare eye for a panel of settings that has no undo of its own.</summary>
public sealed class SettingsCompare<T> where T : class, new()
{
    private static readonly T s_blank = new();
    private readonly Func<T?> _get;
    private readonly Action<T> _set;
    private readonly Func<T, T> _clone;
    private readonly Action<T, T> _keep; // (from, to): what stays as it is on both sides, like on and off
    private T? _other;                   // the side that isn't showing
    private bool _showsBefore;
    private string _shown = "";

    public SettingsCompare(Func<T?> get, Action<T> set, Func<T, T> clone, Action<T, T> keep)
    {
        _get = get;
        _set = set;
        _clone = clone;
        _keep = keep;
        BeforeView.Forgotten += () => { _other = null; _showsBefore = false; };
    }

    private string Print(T settings)
    {
        var copy = _clone(settings);
        _keep(s_blank, copy);
        return JsonConvert.SerializeObject(copy);
    }

    public void Draw(string id)
    {
        if(_get() is not { } now)
            return;
        _other ??= _clone(now); // the first look at the panel is "before"
        if(_showsBefore && Print(now) != _shown)
        {
            // You changed something while looking at "before": keep that, and the eye flips to what you had.
            _showsBefore = false;
            BeforeView.End(this);
        }
        ImBrio.CompareEye(id, true, _showsBefore, Toggle, FromHere);
    }

    private void Toggle()
    {
        if(_get() is not { } now || _other is null)
            return;
        if(!_showsBefore && Print(now) == Print(_other))
        {
            Brio.PopToast("Nothing has changed yet. Move some sliders, then click the eye to compare.", "BillyBrio");
            return;
        }
        var next = _clone(_other);
        _keep(now, next);
        _other = _clone(now);
        _set(next);
        _showsBefore = !_showsBefore;
        if(_showsBefore)
        {
            _shown = Print(next);
            BeforeView.Begin(this, Toggle, settings: true);
        }
        else
        {
            BeforeView.End(this);
        }
    }

    private void FromHere()
    {
        if(_showsBefore)
            Toggle();
        if(_get() is { } now)
            _other = _clone(now);
    }
}

using Dalamud.Interface.ImGuiFileDialog;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace Brio.Core;

/// <summary>
/// The file window forgets what you searched for as soon as you open a folder. This remembers it for every
/// folder you were in: go back, and your words and what they found are there again, until you delete them.
/// </summary>
public class FileSearchKeeper(FileDialogManager manager)
{
    private const BindingFlags Inside = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
    private static readonly FieldInfo? s_window = typeof(FileDialogManager).GetField("dialog", Inside);
    private static readonly FieldInfo? s_words = typeof(FileDialog).GetField("searchBuffer", Inside);
    private static readonly FieldInfo? s_folder = typeof(FileDialog).GetField("currentPath", Inside);
    private static readonly MethodInfo? s_search = typeof(FileDialog).GetMethod("ApplyFilteringOnFileList", Inside, []);

    private readonly Dictionary<string, string> _searched = new(StringComparer.OrdinalIgnoreCase);
    private object? _window;
    private string _folder = "", _words = "";
    private bool _broken = s_window is null || s_words is null || s_folder is null || s_search is null;

    /// <summary>Right after the window was drawn.</summary>
    public void Look()
    {
        if(_broken)
            return;
        try
        {
            Look(s_window!.GetValue(manager));
        }
        catch(Exception ex)
        {
            _broken = true; // (the window itself goes on like before)
            Brio.Log?.Warning(ex, "[BillyBrio] The file window can't remember searches with this version of Dalamud.");
        }
    }

    private void Look(object? window)
    {
        if(!ReferenceEquals(window, _window))
        {
            _window = window;
            _searched.Clear();
            _folder = _words = "";
        }
        if(window is null)
            return;

        string folder = s_folder!.GetValue(window) as string ?? "", words = s_words!.GetValue(window) as string ?? "";
        if(folder == _folder)
        {
            _words = words; // typing, or deleting: that's up to you
            return;
        }

        // Somewhere else now. What you typed stays with the folder you typed it in.
        if(_folder.Length > 0)
        {
            if(_words.Length > 0)
                _searched[_folder] = _words;
            else
                _searched.Remove(_folder);
        }
        (_folder, _words) = (folder, words);
        if(words.Length > 0 || !_searched.TryGetValue(folder, out var before))
            return;
        s_words.SetValue(window, before);
        s_search!.Invoke(window, null);
        _words = before;
    }
}

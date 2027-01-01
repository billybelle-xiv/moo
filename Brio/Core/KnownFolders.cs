using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Brio.Core;

/// <summary>Where Windows really keeps your folders.</summary>
public static class KnownFolders
{
    private static readonly Guid s_downloads = new("374DE290-123F-4565-9164-39C4925E467B");

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);

    /// <summary>Your Downloads folder, also when you moved it somewhere else.</summary>
    public static string Downloads { get; } = FindDownloads();

    /// <summary>
    /// For everyone's file windows. Their own Downloads button looks next to your Documents folder. With
    /// your Documents in OneDrive there's nothing there, and the button did nothing. The same name takes its place.
    /// </summary>
    public static (string Name, string Path, FontAwesomeIcon Icon, int Position) DownloadsShortcut => (ButtonName(), Downloads, FontAwesomeIcon.Download, -1);

    // In every language: with another name there would be two of them, and the first one still wouldn't work.
    private static string ButtonName()
    {
        try
        {
            if(typeof(FileDialog).GetNestedType("Locs", BindingFlags.NonPublic | BindingFlags.Public)
                ?.GetProperty("QuickAccessDownloads", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)?.GetValue(null) is string { Length: > 0 } name)
                return name;
        }
        catch(Exception ex)
        {
            Brio.Log?.Debug(ex, "[BillyBrio] Didn't find the name of the Downloads button.");
        }
        return "Downloads";
    }

    private static string FindDownloads()
    {
        nint found = 0;
        try
        {
            if(SHGetKnownFolderPath(in s_downloads, 0, 0, out found) == 0 && Marshal.PtrToStringUni(found) is { Length: > 0 } path && Directory.Exists(path))
                return path;
        }
        catch(Exception ex)
        {
            Brio.Log?.Debug(ex, "[BillyBrio] Windows didn't say where Downloads is.");
        }
        finally
        {
            Marshal.FreeCoTaskMem(found);
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }
}

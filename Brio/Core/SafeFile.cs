using System;
using System.IO;
using System.Linq;

namespace Brio.Core;

/// <summary>BillyBrio: writing files without ever leaving a half-written one behind.</summary>
public static class SafeFile
{
    /// <summary>
    /// Writes next to the file first and then swaps them, so a crash in the middle leaves the old one as it was.
    /// keepOld also keeps the one before as "name.bak".
    /// </summary>
    public static void Write(string path, byte[] bytes, bool keepOld = false)
    {
        var fresh = path + ".new";
        using(var file = new FileStream(fresh, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(bytes);
            file.Flush(true);
        }
        if(keepOld && File.Exists(path))
            File.Copy(path, path + ".bak", true);
        File.Move(fresh, path, true);
    }

    private static readonly char[] s_notAllowed = [.. "<>:\"/\\|?*".ToCharArray(), .. Path.GetInvalidFileNameChars()];

    /// <summary>A name you typed, made fit for a file: "us <3 / part 2?" becomes "us _3 _ part 2_".</summary>
    public static string Name(string? name, string fallback = "Unnamed")
    {
        var safe = new string([.. (name ?? "").Select(c => char.IsControl(c) || s_notAllowed.Contains(c) ? '_' : c)]).Trim().TrimEnd('.', ' ');
        if(safe.Length > 80)
            safe = safe[..(char.IsHighSurrogate(safe[79]) ? 79 : 80)].TrimEnd('.', ' '); // never half an emoji
        if(safe.Length == 0)
            return fallback;
        // Windows keeps a few names for itself.
        var first = safe.Split('.')[0].TrimEnd().ToUpperInvariant();
        bool taken = first is "CON" or "PRN" or "AUX" or "NUL" || (first.Length == 4 && (first.StartsWith("COM", StringComparison.Ordinal) || first.StartsWith("LPT", StringComparison.Ordinal)) && char.IsDigit(first[3]));
        return taken ? "_" + safe : safe;
    }
}

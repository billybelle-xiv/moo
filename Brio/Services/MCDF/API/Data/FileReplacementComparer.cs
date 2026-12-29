using System;
using System.Collections.Generic;

namespace Brio.MCDF.API.Data;

public class FileReplacementComparer : IEqualityComparer<FileReplacement>
{
    private static readonly FileReplacementComparer _instance = new();

    private FileReplacementComparer()
    { }

    public static FileReplacementComparer Instance => _instance;

    public bool Equals(FileReplacement? x, FileReplacement? y)
    {
        if(ReferenceEquals(x, y)) return true;
        return x != null && y != null && string.Equals(x.ResolvedPath, y.ResolvedPath, StringComparison.OrdinalIgnoreCase)
            && x.GamePaths.SetEquals(y.GamePaths);
    }

    public int GetHashCode(FileReplacement obj)
    {
        int paths = 0;
        foreach(var path in obj.GamePaths)
            paths ^= StringComparer.Ordinal.GetHashCode(path);
        return HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ResolvedPath), paths);
    }
}

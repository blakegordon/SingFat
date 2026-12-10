// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/PathUtils.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Diagnostics;

namespace SingFat.Directories;

/// <summary>
/// Port of Singularity's FAT path splitting and separator normalization utilities (<c>PathUtils.sg</c>).
/// </summary>
internal static class PathUtils
{
    internal const char Separator = '/';

    internal static char[] CleanSeparators(char[] path)
    {
        int src = 0;
        int dst = 0;
        while (src < path.Length)
        {
            bool skip = path[src] == Separator;
            path[dst++] = path[src++];
            if (skip)
            {
                while (src < path.Length && path[src] == Separator)
                {
                    src++;
                }
            }
        }

        if (dst > 1 && path[dst - 1] == Separator)
        {
            dst--;
        }

        return dst != src ? path[..dst] : path;
    }

    private static char[] DropTrailingSeparator(char[] path) =>
        path.Length > 1 && path[^1] == Separator ? path[..^1] : path;

    private static int GetLastSeparator(char[] path)
    {
        int i = path.Length - 1;
        while (i >= 0 && path[i] != Separator)
        {
            i--;
        }

        return i;
    }

    private static int GetNextSeparator(char[] path, int start)
    {
        while (start < path.Length)
        {
            if (path[start] == Separator)
            {
                return start;
            }

            start++;
        }

        return -1;
    }

    internal static void SplitPathTopDown(char[] path, out char[] top, out char[]? remainder)
    {
        Debug.Assert(path.Length >= 1);
        path = CleanSeparators(path);
        if (path[0] == Separator)
        {
            if (path.Length == 1)
            {
                top = path;
                remainder = null;
            }
            else
            {
                remainder = path[1..];
                top = path[..1];
                if (remainder.Length == 0)
                {
                    remainder = null;
                }
            }
        }
        else
        {
            int nextSep = GetNextSeparator(path, 0);
            if (nextSep < 0)
            {
                top = path;
                remainder = null;
            }
            else
            {
                Debug.Assert(path.Length >= 3 && nextSep < path.Length - 1);
                remainder = path[(nextSep + 1)..];
                top = DropTrailingSeparator(path[..(nextSep + 1)]);
            }
        }
    }

    internal static void SplitPathBottomUp(char[] path, out char[]? dirname, out char[]? basename)
    {
        path = CleanSeparators(path);

        int lastSep = GetLastSeparator(path);
        if (lastSep >= 0)
        {
            basename = path[(lastSep + 1)..];
            if (basename.Length == 0)
            {
                basename = null;
            }

            dirname = DropTrailingSeparator(path[..(lastSep + 1)]);
        }
        else
        {
            dirname = null;
            basename = path;
        }
    }

    internal static char[] Trim(char[] vector)
    {
        int lower = 0;
        int upper = vector.Length - 1;

        while (upper >= 0 && char.IsWhiteSpace(vector[upper]))
        {
            upper--;
        }

        while (lower <= upper && char.IsWhiteSpace(vector[lower]))
        {
            lower++;
        }

        int newLength = upper - lower + 1;
        return newLength <= 0
            ? []
            : newLength != vector.Length ? vector[lower..(upper + 1)] : vector;
    }
}

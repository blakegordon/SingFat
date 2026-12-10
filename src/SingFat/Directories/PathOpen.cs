// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/PathOpen.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Diagnostics;
using SingFat.Files;
using SingFat.Volume.Models;

namespace SingFat.Directories;

/// <summary>
/// Port of Singularity's recursive path traversal helper (<c>PathOpen.sg</c>).
/// </summary>
internal static class PathOpen
{
    internal static FatErrorCode GetTargetAndDirectory(
        FatDirectory root,
        char[] targetPath,
        out char[]? theTarget,
        out FatDirectory? theDirectory)
    {
        theTarget = null;
        theDirectory = null;

        targetPath = PathUtils.CleanSeparators(targetPath);
        PathUtils.SplitPathBottomUp(targetPath, out char[]? dirPath, out theTarget);

        if (theTarget is null)
        {
            return FatErrorCode.BadArguments;
        }

        if (dirPath is null)
        {
            theDirectory = root.OpenDirectory();
            return FatErrorCode.NoError;
        }

        FatErrorCode error = GetDirectory(root, dirPath, out theDirectory);
        if (error != FatErrorCode.NoError)
        {
            theTarget = null;
        }

        return error;
    }

    internal static FatErrorCode GetFsObject(FatDirectory root, char[] path, out FsObject? fsObject)
    {
        fsObject = null;

        path = PathUtils.CleanSeparators(path);
        path = PathUtils.Trim(path);
        if (path.Length == 0)
        {
            return FatErrorCode.BadArguments;
        }

        PathUtils.SplitPathBottomUp(path, out char[]? dirPath, out char[]? objName);
        Debug.Assert(dirPath is not null || objName is not null);

        if (objName is null)
        {
            Debug.Assert(dirPath is not null);
            FatErrorCode error = GetDirectory(root, dirPath, out FatDirectory? d);
            fsObject = d;
            return error;
        }

        if (dirPath is null)
        {
            return root.OpenFsObject(objName, out fsObject);
        }

        FatErrorCode dirError = GetDirectory(root, dirPath, out FatDirectory? parent);
        Debug.Assert(dirError == FatErrorCode.NoError || parent is null);
        if (dirError == FatErrorCode.NoError)
        {
            Debug.Assert(parent is not null);
            dirError = parent.OpenFsObject(objName, out fsObject);
            parent.Close();
        }

        return dirError;
    }

    internal static FatErrorCode GetDirectory(FatDirectory root, char[] dirPath, out FatDirectory? theDirectory)
    {
        theDirectory = null;

        char[]? remainder = PathUtils.CleanSeparators(dirPath);
        remainder = PathUtils.Trim(remainder);
        if (remainder.Length == 0)
        {
            return FatErrorCode.BadArguments;
        }

        FatErrorCode error = FatErrorCode.NoError;
        int pass = 0;

        theDirectory = root.OpenDirectory();

        while (remainder is not null)
        {
            PathUtils.SplitPathTopDown(remainder, out char[] top, out remainder);

            if (pass++ == 0 && top.Length == 1 && top[0] == PathUtils.Separator)
            {
                continue;
            }

            Debug.Assert(top.Length >= 1 && top[0] != PathUtils.Separator);
            Debug.Assert(theDirectory is not null);

            error = theDirectory.OpenDirectory(top, out FatDirectory? next);
            Debug.Assert((next is null) != (error == FatErrorCode.NoError));

            if (error != FatErrorCode.NoError)
            {
                remainder = null;
            }

            theDirectory.Close();
            theDirectory = next;
        }

        return error;
    }

    internal static FatErrorCode GetFile(FatDirectory root, char[] path, out FatFile? theFile)
    {
        theFile = null;
        FatErrorCode error = GetFsObject(root, path, out FsObject? tmp);
        if (error == FatErrorCode.NoError)
        {
            Debug.Assert(tmp is not null);
            theFile = tmp as FatFile;
            if (theFile is null)
            {
                ((FatDirectory)tmp).Close();
                return FatErrorCode.NotFile;
            }
        }
        else
        {
            Debug.Assert(tmp is null);
        }

        return error;
    }
}

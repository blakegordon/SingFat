// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/FsObject.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Diagnostics;
using SingFat.Diagnostics;
using SingFat.Directories;
using SingFat.Volume;
using SingFat.Directories.Models;
using SingFat.Files.Models;

namespace SingFat.Files;

/// <summary>
/// Port of Singularity's reference-counted FsObject base class for files and directories.
/// </summary>
public abstract class FsObject
{
    private readonly FatDirectory? parent;
    private int refcnt;
    private string? cachedName;
    private string? cachedFullPath;

    internal FsObject(FatDirectory parent, int shortEntryOffset)
    {
        Debug.Assert(shortEntryOffset >= 0);
        this.parent = parent;
        ShortEntryOffset = shortEntryOffset;
        refcnt = 1;
    }

    internal FsObject()
    {
        refcnt = 0;
        ShortEntryOffset = -1;
        parent = null;
    }

    internal bool HasParent => parent is not null;

    internal bool HasNoReferences => Volatile.Read(ref refcnt) == 0;

    internal bool HasOneReference => Volatile.Read(ref refcnt) == 1;

    internal int ShortEntryOffset { get; }

    internal abstract int FirstCluster { get; }

    public string Name => cachedName ??= parent is not null ? new string(parent.GetName(ShortEntryOffset)) : "/";

    public string FullPathName => cachedFullPath ??= parent is not null
        ? parent.FullPathName == "/" ? parent.FullPathName + Name : $"{parent.FullPathName}/{Name}"
        : Name;

    [ExcludeFromMethodTrace]
    internal string GetDisplayPath()
    {
        if (parent is null)
        {
            return "/";
        }

        string? full = cachedFullPath;
        if (full is not null)
        {
            return full;
        }

        string? name = cachedName;
        if (name is null)
        {
            if (!parent.TryGetNameForDiagnostics(ShortEntryOffset, out string? resolved))
            {
                return $"<entry #{ShortEntryOffset}>";
            }

            name = resolved;
            cachedName = name;
        }

        string parentPath = parent.GetDisplayPath();
        full = parentPath == "/" ? parentPath + name : $"{parentPath}/{name}";
        cachedFullPath = full;
        return full;
    }

    public FatFileAttributes GetAttributes() =>
        parent is null
            ? new FatFileAttributes(
                DateTime.MinValue,
                DateTime.MinValue,
                DateTime.MinValue,
                0,
                FatNodeType.Directory)
            : parent.GetAttributes(ShortEntryOffset);

    internal void UpdateLastAccessTime()
    {
        if (parent is not null && !FatVolume.IsReadOnly)
        {
            parent.UpdateLastAccessTime(ShortEntryOffset);
        }
    }

    internal void UpdateFileSize(uint fileBytes)
    {
        if (parent is not null && !FatVolume.IsReadOnly)
        {
            parent.UpdateFileSize(ShortEntryOffset, fileBytes);
        }
    }

    internal void UpdateFirstCluster(uint firstCluster)
    {
        if (parent is not null && !FatVolume.IsReadOnly)
        {
            parent.UpdateFirstCluster(ShortEntryOffset, firstCluster);
        }
    }

    internal void AddRef() => Interlocked.Increment(ref refcnt);

    internal void Release() => Interlocked.Decrement(ref refcnt);

    internal void CloseInstance() => parent?.CloseOpenFsObject(this);
}

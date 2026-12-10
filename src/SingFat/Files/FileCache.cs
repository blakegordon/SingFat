// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/FileCache.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Diagnostics;
using SingFat.Diagnostics;

namespace SingFat.Files;

internal sealed class FileCache(uint capacity)
{
    private readonly FsObjectCache cache = new(capacity);

    internal int Capacity => cache.Capacity;

    [ExcludeFromMethodTrace]
    internal int GetCount() => cache.GetCount();

    [ExcludeFromMethodTrace]
    internal List<FsObject> Snapshot() => cache.Snapshot();

    internal void Add(int firstCluster, FatFile file)
    {
        Debug.Assert(firstCluster != 0);
        cache.Add(firstCluster, file);
    }

    internal FatFile? Get(int firstCluster)
    {
        Debug.Assert(firstCluster != 0);
        return (FatFile?)cache.Get(firstCluster);
    }
}

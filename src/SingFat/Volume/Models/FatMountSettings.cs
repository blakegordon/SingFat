// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Contracts/FatMountSettings.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

namespace SingFat.Volume.Models;

public readonly record struct FatMountSettings(
    bool ReadOnly = false,
    int CacheMegabytes = FatMountSettings.DefaultCacheMegabytes,
    int DirectoryCacheSize = FatMountSettings.DefaultDirectoryCacheSize,
    int FileCacheSize = FatMountSettings.DefaultFileCacheSize,
    int WriteQueueSize = FatMountSettings.DefaultWriteQueueSize)
{
    public const int DefaultCacheMegabytes = 128;
    public const int DefaultDirectoryCacheSize = 128;
    public const int DefaultFileCacheSize = 128;
    public const int DefaultWriteQueueSize = 4096;

    public const int MaxCacheMegabytes = 2048;
    public const int MaxDirectoryCacheSize = 4096;
    public const int MaxFileCacheSize = 4096;
    public const int MaxWriteQueueSize = 32768;
}

// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/FsObject.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using SingFat.Directories.Models;

namespace SingFat.Files.Models;

public readonly record struct FatFileAttributes(
    DateTime CreationTime,
    DateTime LastAccessTime,
    DateTime LastWriteTime,
    long FileSize,
    FatNodeType Type);

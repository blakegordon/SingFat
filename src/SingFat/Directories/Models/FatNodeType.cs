// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Directory.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

namespace SingFat.Directories.Models;

[Flags]
public enum FatNodeType
{
    None = 0,
    Directory = 1,
    File = 2,
    IoMemory = 4,
    ServiceProvider = 8,
    SymLink = 16,
    BadNode = 32,
}

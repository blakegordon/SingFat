// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Contracts/FatFormatSettings.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

namespace SingFat.Volume.Models;

public readonly record struct FatFormatSettings(
    FatFormatType FormatType = FatFormatType.Automatic,
    long MaxSectors = FatFormatSettings.NoMaxSectors,
    int BytesPerSector = 512)
{
    public const long NoMaxSectors = 0;
}

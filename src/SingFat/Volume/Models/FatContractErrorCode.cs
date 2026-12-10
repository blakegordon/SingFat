// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Contracts/FatContractErrorCode.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

namespace SingFat.Volume.Models;

public enum FatContractErrorCode
{
    NoError = 0,
    DiskUnavailable = 1,
    PathUnavailable = 2,
    UnableToStartProcess = 3,
    Busy = 4,
    NotMounted = 5,
    InternalError = 6,
    NotFatPartition = 7,
    ReadFailed = 8,
    BadBpb = 9,
    ReadOnlyDisk = 10,
    InvalidStartSector = 11,
    InvalidSectorCount = 12,
    InvalidFormatSettings = 13,
    InvalidVolumeLabel = 14,
}

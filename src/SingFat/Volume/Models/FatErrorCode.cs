// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Directory.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

namespace SingFat.Volume.Models;

public enum FatErrorCode
{
    NoError = 0,
    AccessDenied = 1,
    AlreadyExists = 2,
    BadArguments = 3,
    ContractNotSupported = 4,
    DirectoryNotEmpty = 5,
    NotFound = 6,
    ChannelClosed = 7,
    Unsatisfiable = 8,
    NotImplemented = 9,
    NotSupported = 10,
    CapacityReached = 11,
    InsufficientResources = 12,
    DirectoryFull = 13,
    NotDirectory = 14,
    NotLink = 15,
    NotProvider = 16,
    NotFile = 17,
    IsOpen = 18,
    Unknown = 99,
}

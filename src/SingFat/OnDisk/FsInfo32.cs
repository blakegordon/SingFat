// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/FsInfo32.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Runtime.InteropServices;

namespace SingFat.OnDisk;

/// <summary>
/// Port of Singularity's FAT32 FsInfo sector structure.
/// </summary>
[StructLayout(LayoutKind.Explicit, Pack = 1, Size = Length)]
internal struct FsInfo32
{
    internal const int Length = 512;

    internal const uint ExpectedLeadingSignature = 0x41615252;
    internal const uint ExpectedStructureSignature = 0x61417272;
    internal const uint ExpectedTrailingSignature = 0xaa550000;

    internal void Initialize(uint theFreeCount, uint theNextFree)
    {
        LeadingSignature = ExpectedLeadingSignature;
        StructureSignature = ExpectedStructureSignature;
        TrailingSignature = ExpectedTrailingSignature;
        FreeCount = theFreeCount;
        NextFree = theNextFree;
    }

    [field: FieldOffset(0)]
    private uint LeadingSignature
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    [field: FieldOffset(484)]
    private uint StructureSignature
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    [field: FieldOffset(488)]
    internal uint FreeCount
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    [field: FieldOffset(492)]
    internal uint NextFree
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    [field: FieldOffset(508)]
    private uint TrailingSignature
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    internal readonly bool ValidSignatures() =>
        LeadingSignature == ExpectedLeadingSignature &&
        StructureSignature == ExpectedStructureSignature &&
        TrailingSignature == ExpectedTrailingSignature;
}

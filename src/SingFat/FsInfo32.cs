using System.Runtime.InteropServices;

namespace SingFat;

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

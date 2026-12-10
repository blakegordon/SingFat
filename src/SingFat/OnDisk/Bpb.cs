// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/BPB.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using SingFat.Diagnostics;

namespace SingFat.OnDisk;

/// <summary>
/// Port of Singularity's Boot Sector and BIOS Parameter Block (BPB) structures.
/// </summary>
[StructLayout(LayoutKind.Explicit, Pack = 1, Size = Length)]
internal struct Bpb
{
    internal const int Length = 36;
    internal const int OemNameLength = 8;

    internal const byte Byte510Value = 0x55;
    internal const byte Byte511Value = 0xaa;

    [FieldOffset(0)] internal byte JmpBoot0;
    [FieldOffset(1)] internal byte JmpBoot1;
    [FieldOffset(2)] internal byte JmpBoot2;

    [FieldOffset(3)] private byte oemName0;
    [FieldOffset(4)] private byte oemName1;
    [FieldOffset(5)] private byte oemName2;
    [FieldOffset(6)] private byte oemName3;
    [FieldOffset(7)] private byte oemName4;
    [FieldOffset(8)] private byte oemName5;
    [FieldOffset(9)] private byte oemName6;
    [FieldOffset(10)] private byte oemName7;

    [FieldOffset(13)] internal byte SectorsPerCluster;
    [FieldOffset(16)] internal byte NumberOfFats;
    [FieldOffset(21)] internal byte Media;

    [field: FieldOffset(11)]
    internal ushort BytesPerSector
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    [field: FieldOffset(14)]
    internal ushort ReservedSectorCount
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    [field: FieldOffset(17)]
    internal ushort RootEntryCount
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    [field: FieldOffset(19)]
    internal ushort TotalSectors16
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    [field: FieldOffset(22)]
    internal ushort FatSize16
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    [field: FieldOffset(24)]
    internal ushort SectorsPerTrack
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    [field: FieldOffset(26)]
    internal ushort NumberOfHeads
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    [field: FieldOffset(28)]
    internal uint HiddenSectors
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    [field: FieldOffset(32)]
    internal uint TotalSectors32
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    internal string OemName
    {
        readonly get
        {
            ReadOnlySpan<byte> oemBytes =
            [
                oemName0, oemName1, oemName2, oemName3,
                oemName4, oemName5, oemName6, oemName7,
            ];
            return Encoding.ASCII.GetString(oemBytes);
        }
        set
        {
            Span<byte> bytes = stackalloc byte[OemNameLength];
            int count = Math.Min(value.Length, OemNameLength);
            int done = Encoding.ASCII.GetBytes(value.AsSpan(0, count), bytes);
            bytes[done..].Fill((byte)' ');
            oemName0 = bytes[0];
            oemName1 = bytes[1];
            oemName2 = bytes[2];
            oemName3 = bytes[3];
            oemName4 = bytes[4];
            oemName5 = bytes[5];
            oemName6 = bytes[6];
            oemName7 = bytes[7];
        }
    }

    internal static bool ValidateOverlay()
    {
        if (Unsafe.SizeOf<Bpb>() != Length)
        {
            FatTrace.Log(FatTraceLevel.Error, $"Bad BPB length ({Unsafe.SizeOf<Bpb>()} != {Length}).");
            return false;
        }

        byte[] bytes = new byte[Length];
        ref Bpb bpb = ref MemoryMarshal.AsRef<Bpb>(bytes);

        bpb.RootEntryCount = 0xbeef;
        if (bytes[17] != 0xef || bytes[18] != 0xbe)
        {
            FatTrace.Log(FatTraceLevel.Error, $"Bad BPB test for RootEntryCount (0x{bytes[17]:x2}{bytes[18]:x2}).");
            return false;
        }

        bpb.TotalSectors32 = 0x32333435;
        if (bytes[32] != 0x35 || bytes[33] != 0x34 ||
            bytes[34] != 0x33 || bytes[35] != 0x32)
        {
            FatTrace.Log(
                FatTraceLevel.Error,
                $"Bad BPB test for TotalSectors32 (0x{bytes[32]:x2}{bytes[33]:x2}{bytes[34]:x2}{bytes[35]:x2}).");
            return false;
        }

        return true;
    }
}

[StructLayout(LayoutKind.Explicit, Pack = 1, Size = Length)]
internal struct Bpb1x
{
    internal const int Length = 26;
    internal const byte ExpectedBootSignature = 0x29;
    private const int VolumeLabelLength = 11;
    private const int FileSystemTypeLength = 8;

    [FieldOffset(0)] internal byte DriveNumber;
    [FieldOffset(2)] internal byte BootSignature;

    [FieldOffset(7)] private byte volumeLabel00;
    [FieldOffset(8)] private byte volumeLabel01;
    [FieldOffset(9)] private byte volumeLabel02;
    [FieldOffset(10)] private byte volumeLabel03;
    [FieldOffset(11)] private byte volumeLabel04;
    [FieldOffset(12)] private byte volumeLabel05;
    [FieldOffset(13)] private byte volumeLabel06;
    [FieldOffset(14)] private byte volumeLabel07;
    [FieldOffset(15)] private byte volumeLabel08;
    [FieldOffset(16)] private byte volumeLabel09;
    [FieldOffset(17)] private byte volumeLabel10;

    [FieldOffset(18)] private byte fileSystemType0;
    [FieldOffset(19)] private byte fileSystemType1;
    [FieldOffset(20)] private byte fileSystemType2;
    [FieldOffset(21)] private byte fileSystemType3;
    [FieldOffset(22)] private byte fileSystemType4;
    [FieldOffset(23)] private byte fileSystemType5;
    [FieldOffset(24)] private byte fileSystemType6;
    [FieldOffset(25)] private byte fileSystemType7;

    internal readonly bool ValidSignature => BootSignature == ExpectedBootSignature;

    [field: FieldOffset(3)]
    internal uint VolumeId
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    internal string VolumeLabel
    {
        readonly get
        {
            ReadOnlySpan<byte> bytes =
            [
                volumeLabel00, volumeLabel01, volumeLabel02,
                volumeLabel03, volumeLabel04, volumeLabel05,
                volumeLabel06, volumeLabel07, volumeLabel08,
                volumeLabel09, volumeLabel10,
            ];
            return Encoding.ASCII.GetString(bytes);
        }
        set
        {
            Span<byte> bytes = stackalloc byte[VolumeLabelLength];
            int count = Math.Min(value.Length, VolumeLabelLength);
            int done = Encoding.ASCII.GetBytes(value.AsSpan(0, count), bytes);
            bytes[done..].Fill((byte)' ');
            volumeLabel00 = bytes[0];
            volumeLabel01 = bytes[1];
            volumeLabel02 = bytes[2];
            volumeLabel03 = bytes[3];
            volumeLabel04 = bytes[4];
            volumeLabel05 = bytes[5];
            volumeLabel06 = bytes[6];
            volumeLabel07 = bytes[7];
            volumeLabel08 = bytes[8];
            volumeLabel09 = bytes[9];
            volumeLabel10 = bytes[10];
        }
    }

    internal string FileSystemType
    {
        readonly get
        {
            ReadOnlySpan<byte> oemBytes =
            [
                fileSystemType0, fileSystemType1, fileSystemType2,
                fileSystemType3, fileSystemType4, fileSystemType5,
                fileSystemType6, fileSystemType7,
            ];
            return Encoding.ASCII.GetString(oemBytes);
        }
        set
        {
            Span<byte> bytes = stackalloc byte[FileSystemTypeLength];
            int count = Math.Min(value.Length, FileSystemTypeLength);
            int done = Encoding.ASCII.GetBytes(value.AsSpan(0, count), bytes);
            bytes[done..].Fill((byte)' ');
            fileSystemType0 = bytes[0];
            fileSystemType1 = bytes[1];
            fileSystemType2 = bytes[2];
            fileSystemType3 = bytes[3];
            fileSystemType4 = bytes[4];
            fileSystemType5 = bytes[5];
            fileSystemType6 = bytes[6];
            fileSystemType7 = bytes[7];
        }
    }
}

[StructLayout(LayoutKind.Explicit, Pack = 1, Size = Length)]
internal struct Bpb32
{
    internal const int Length = 54;
    internal const byte ExpectedBootSignature = 0x29;
    private const int VolumeLabelLength = 11;
    private const int FileSystemTypeLength = 8;

    [FieldOffset(6)] private ushort fsVersion;

    [FieldOffset(28)] internal byte DriveNumber;
    [FieldOffset(30)] internal byte BootSignature;

    [FieldOffset(35)] private byte volumeLabel00;
    [FieldOffset(36)] private byte volumeLabel01;
    [FieldOffset(37)] private byte volumeLabel02;
    [FieldOffset(38)] private byte volumeLabel03;
    [FieldOffset(39)] private byte volumeLabel04;
    [FieldOffset(40)] private byte volumeLabel05;
    [FieldOffset(41)] private byte volumeLabel06;
    [FieldOffset(42)] private byte volumeLabel07;
    [FieldOffset(43)] private byte volumeLabel08;
    [FieldOffset(44)] private byte volumeLabel09;
    [FieldOffset(45)] private byte volumeLabel10;

    [FieldOffset(46)] private byte fileSystemType0;
    [FieldOffset(47)] private byte fileSystemType1;
    [FieldOffset(48)] private byte fileSystemType2;
    [FieldOffset(49)] private byte fileSystemType3;
    [FieldOffset(50)] private byte fileSystemType4;
    [FieldOffset(51)] private byte fileSystemType5;
    [FieldOffset(52)] private byte fileSystemType6;
    [FieldOffset(53)] private byte fileSystemType7;

    internal readonly bool ValidSignature =>
        BootSignature == ExpectedBootSignature && fsVersion == 0;

    [field: FieldOffset(0)]
    internal uint FatSize32
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    [field: FieldOffset(4)]
    internal ushort ExtFlags
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    internal ushort FsVersion
    {
        readonly get => ByteOrder.LittleEndianToHost(fsVersion);
        set => fsVersion = ByteOrder.HostToLittleEndian(value);
    }

    [field: FieldOffset(8)]
    internal uint RootCluster
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    [field: FieldOffset(12)]
    internal ushort FsInfoSector
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    [field: FieldOffset(14)]
    internal ushort BootRecordCopy
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    [field: FieldOffset(31)]
    internal uint VolumeId
    {
        readonly get => ByteOrder.LittleEndianToHost(field);
        set => field = ByteOrder.HostToLittleEndian(value);
    }

    internal string VolumeLabel
    {
        readonly get
        {
            ReadOnlySpan<byte> bytes =
            [
                volumeLabel00, volumeLabel01, volumeLabel02,
                volumeLabel03, volumeLabel04, volumeLabel05,
                volumeLabel06, volumeLabel07, volumeLabel08,
                volumeLabel09, volumeLabel10,
            ];
            return Encoding.ASCII.GetString(bytes);
        }
        set
        {
            Span<byte> bytes = stackalloc byte[VolumeLabelLength];
            int count = Math.Min(value.Length, VolumeLabelLength);
            int done = Encoding.ASCII.GetBytes(value.AsSpan(0, count), bytes);
            bytes[done..].Fill((byte)' ');
            volumeLabel00 = bytes[0];
            volumeLabel01 = bytes[1];
            volumeLabel02 = bytes[2];
            volumeLabel03 = bytes[3];
            volumeLabel04 = bytes[4];
            volumeLabel05 = bytes[5];
            volumeLabel06 = bytes[6];
            volumeLabel07 = bytes[7];
            volumeLabel08 = bytes[8];
            volumeLabel09 = bytes[9];
            volumeLabel10 = bytes[10];
        }
    }

    internal string FileSystemType
    {
        readonly get
        {
            ReadOnlySpan<byte> oemBytes =
            [
                fileSystemType0, fileSystemType1, fileSystemType2,
                fileSystemType3, fileSystemType4, fileSystemType5,
                fileSystemType6, fileSystemType7,
            ];
            return Encoding.ASCII.GetString(oemBytes);
        }
        set
        {
            Span<byte> bytes = stackalloc byte[FileSystemTypeLength];
            int count = Math.Min(value.Length, FileSystemTypeLength);
            int done = Encoding.ASCII.GetBytes(value.AsSpan(0, count), bytes);
            bytes[done..].Fill((byte)' ');
            fileSystemType0 = bytes[0];
            fileSystemType1 = bytes[1];
            fileSystemType2 = bytes[2];
            fileSystemType3 = bytes[3];
            fileSystemType4 = bytes[4];
            fileSystemType5 = bytes[5];
            fileSystemType6 = bytes[6];
            fileSystemType7 = bytes[7];
        }
    }
}

public sealed class BpbException : Exception
{
    public BpbException()
    {
    }

    public BpbException(string message)
        : base(message)
    {
    }

    public BpbException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

internal sealed class BpbSummary
{
    internal FatVersion Version { get; }

    internal uint BytesPerSector { get; }

    internal uint BytesPerCluster { get; }

    internal uint ClusterCount { get; }

    internal uint FirstFatSector { get; }

    internal ulong FirstClusterSector { get; }

    internal ulong FsInfoSector { get; }

    internal uint NumberOfFats { get; }

    internal uint ReservedSectors { get; }

    internal uint RootEntryCount { get; }

    internal uint RootDirectorySectors { get; }

    internal uint RootCluster { get; }

    internal uint SectorsPerFat { get; }

    internal uint SectorsPerCluster { get; }

    internal uint TotalSectors { get; }

    internal string VolumeLabel { get; }

    internal uint VolumeId { get; }

    private static bool IsNonZeroPowerOfTwo(uint value) =>
        value != 0 && (value & (value - 1)) == 0;

    internal BpbSummary(ReadOnlySpan<byte> sector0)
    {
        if (sector0.Length < 512)
        {
            throw new BpbException("Boot sector is shorter than 512 bytes.");
        }

        ref readonly Bpb bpb = ref MemoryMarshal.AsRef<Bpb>(sector0);
        ref readonly Bpb1x bpb1x = ref MemoryMarshal.AsRef<Bpb1x>(sector0[Bpb.Length..]);
        ref readonly Bpb32 bpb32 = ref MemoryMarshal.AsRef<Bpb32>(sector0[Bpb.Length..]);

        BytesPerSector = bpb.BytesPerSector;
        if (!IsNonZeroPowerOfTwo(BytesPerSector) || BytesPerSector < 512 || BytesPerSector > 4096)
        {
            throw new BpbException("Bad bytes per sector in BPB.");
        }

        if (sector0[510] != Bpb.Byte510Value || sector0[511] != Bpb.Byte511Value)
        {
            throw new BpbException("Bad trailing signature in boot block.");
        }

        NumberOfFats = bpb.NumberOfFats;
        if (NumberOfFats == 0)
        {
            throw new BpbException("No FATs described in BPB.");
        }

        SectorsPerCluster = bpb.SectorsPerCluster;
        if (!IsNonZeroPowerOfTwo(SectorsPerCluster))
        {
            throw new BpbException("Bad sectors per cluster value.");
        }

        ReservedSectors = bpb.ReservedSectorCount;
        if (ReservedSectors == 0)
        {
            throw new BpbException("Bad reserved sectors count.");
        }

        BytesPerCluster = BytesPerSector * SectorsPerCluster;
        if (BytesPerCluster > 32768)
        {
            throw new BpbException("Bad bytes per cluster value.");
        }

        if (bpb.FatSize16 != 0)
        {
            if (!bpb1x.ValidSignature)
            {
                throw new BpbException("Bad signature in Fat12/16 BPB.");
            }

            SectorsPerFat = bpb.FatSize16;

            TotalSectors = bpb.TotalSectors16 != 0
                ? bpb.TotalSectors16
                : bpb.TotalSectors32 != 0
                    ? bpb.TotalSectors32
                    : throw new BpbException("Bad total sectors value in BPB.");
            VolumeLabel = bpb1x.VolumeLabel.Trim();
            VolumeId = bpb1x.VolumeId;
        }
        else
        {
            if (!bpb32.ValidSignature)
            {
                throw new BpbException("Bad signature in Fat32 BPB.");
            }

            if (bpb.TotalSectors16 != 0)
            {
                throw new BpbException("Legacy fields set in BPB for Fat32.");
            }

            if (bpb32.FatSize32 == 0)
            {
                throw new BpbException("Bad FAT size in Fat32 BPB.");
            }

            SectorsPerFat = bpb32.FatSize32;
            if (bpb.TotalSectors32 == 0)
            {
                throw new BpbException("Bad total sectors value in BPB.");
            }

            TotalSectors = bpb.TotalSectors32;
            VolumeLabel = bpb32.VolumeLabel.Trim();
            VolumeId = bpb32.VolumeId;
        }

        RootEntryCount = bpb.RootEntryCount;
        RootDirectorySectors = ((RootEntryCount * 32) + BytesPerSector - 1) / BytesPerSector;

        FirstClusterSector = ReservedSectors + ((ulong)NumberOfFats * SectorsPerFat) + RootDirectorySectors;
        FirstFatSector = ReservedSectors;

        if (FirstClusterSector > TotalSectors)
        {
            throw new BpbException("First cluster sector exceeds total sectors.");
        }

        ClusterCount = (uint)((TotalSectors - FirstClusterSector) / SectorsPerCluster);

        // FAT type is determined by cluster count alone (FAT spec section 3.5).
        // Original bug (Bpb.sg): "ClusterCount < 65525 || FatSize16 != 0" mixed in layout and the FAT32 BPB with
        // fewer than 65525 clusters (e.g. small 'mkfs.fat -F 32' images) was mounted as FAT16 and corrupted on the
        // first write. The port refuses BPBs whose layout disagrees with the cluster-count-derived FAT type.
        if (ClusterCount < 4085)
        {
            Version = FatVersion.Fat12;
            FsInfoSector = 0;
            RootCluster = 0;
        }
        else if (ClusterCount < 65525 || (bpb.FatSize16 != 0 && ClusterCount <= 65527))
        {
            Version = FatVersion.Fat16;
            FsInfoSector = 0;
            RootCluster = 0;
        }
        else if (ClusterCount <= 0x0ffffff5)
        {
            Version = FatVersion.Fat32;
            FsInfoSector = bpb32.FsInfoSector < ReservedSectors ? bpb32.FsInfoSector : 0UL;
            RootCluster = bpb32.RootCluster;
            if (RootCluster < 2 || RootCluster > ClusterCount + 1)
            {
                throw new BpbException("FAT32 root cluster is out of range.");
            }
        }
        else
        {
            throw new BpbException("Invalid cluster count.");
        }

        bool isFat32Layout = bpb.FatSize16 == 0;
        if (isFat32Layout != (Version == FatVersion.Fat32))
        {
            throw new BpbException(
                $"BPB layout ({(isFat32Layout ? "FAT32" : "FAT12/16")}) disagrees with cluster count {ClusterCount} ({Version}).");
        }

        // Port addition: make sure the FAT is large enough to describe every cluster, otherwise FAT reads and
        // writes would run past the table into the next FAT copy or the data region.
        uint bitsPerEntry = Version switch { FatVersion.Fat12 => 12u, FatVersion.Fat16 => 16u, _ => 32u };
        ulong fatEntries = (ulong)SectorsPerFat * BytesPerSector * 8UL / bitsPerEntry;
        if (fatEntries < (ulong)ClusterCount + 2)
        {
            throw new BpbException($"FAT is too small ({fatEntries} entries) for {ClusterCount} clusters.");
        }
    }
}

// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Format.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SingFat.Device;
using SingFat.Diagnostics;
using SingFat.Directories;
using SingFat.OnDisk;
using SingFat.Device.Models;
using SingFat.Volume.Models;

namespace SingFat.Volume;

/// <summary>
/// Port of Singularity's FAT12 / FAT16 / FAT32 formatter (<c>Format.sg</c>).
/// </summary>
public static class FatFormatter
{
    public const int MinimumSectors = 2880;

    private const uint BpbBytesPerSector = 512;
    private const uint BpbRootEntryCount16 = 512;
    private const uint BpbNumberOfFats = 2;
    private const byte BpbFixedMedia = 0xf8;
    private const byte BpbRemovableMedia = 0xf0;
    private const byte BpbDefaultSectorsPerTrack = 0x3f;
    private const byte BpbDefaultNumberOfHeads = 0x80;
    private const byte BpbDefaultDriveNumber = 0x80;

    private const string Fat12TypeLabel = "FAT12";
    private const string Fat16TypeLabel = "FAT16";
    private const string Fat32TypeLabel = "FAT32";

    private const uint Fat16PointerSize = 2;

    private const byte Fat32RootDirectoryCluster = 2;
    private const uint Fat32FsInfoSector = 1;
    private const uint Fat32BackupSector = 6;

    private const uint Fat32CleanShutdown = 0x08000000;
    private const uint Fat32NotErrorShutdown = 0x04000000;
    private const uint Fat32Eoc = 0x0ffffff8;

    private readonly record struct DiskSizeToSectorsPerCluster(uint MaxDiskSectors, uint SectorsPerCluster);

    private static readonly DiskSizeToSectorsPerCluster[] DiskTable12 =
    [
        new(2879, 0),
        new(1 * 4084, 1),
        new(2 * 4084, 2),
        new(4 * 4084, 4),
        new(8 * 4084, 8),
        new(16 * 4084, 16),
        new(32 * 4084, 32),
        new(64 * 4084, 64),
    ];

    private static readonly DiskSizeToSectorsPerCluster[] DiskTable16 =
    [
        new(8400, 0),
        new(32680, 2),
        new(262144, 4),
        new(524288, 8),
        new(1048576, 16),
        new(2097152, 32),
        new(4194304, 64),
    ];

    private static readonly DiskSizeToSectorsPerCluster[] DiskTable32 =
    [
        new(66600, 0),
        new(532480, 1),
        new(1048576, 8),
        new(16777216, 8),
        new(33554432, 16),
        new(67108864, 32),
        new(0xffffffff, 64),
    ];

    public static bool TryGetPreferredFormatSettings(IBlockDevice device, out FatFormatSettings settings)
    {
        ArgumentNullException.ThrowIfNull(device);

        if ((device.Attributes & DiskAttributes.ReadOnly) != 0 ||
            device.StartSector > uint.MaxValue ||
            device.TotalSectors < MinimumSectors)
        {
            settings = default;
            return false;
        }

        GetFormatSettings((ulong)device.TotalSectors, out uint usableSectors, out FatFormatType formatType);
        settings = new FatFormatSettings(formatType, usableSectors, (int)BpbBytesPerSector);
        return true;
    }

    public static FatContractErrorCode Format(
        IBlockDevice device,
        string volumeLabel = "SINGFAT",
        FatFormatSettings settings = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(volumeLabel);

        if ((device.Attributes & DiskAttributes.ReadOnly) != 0)
        {
            return FatContractErrorCode.ReadOnlyDisk;
        }

        if (device.StartSector > uint.MaxValue)
        {
            return FatContractErrorCode.InvalidStartSector;
        }

        if (device.TotalSectors < MinimumSectors)
        {
            return FatContractErrorCode.InvalidSectorCount;
        }

        if (settings.BytesPerSector is not 0 and not (int)BpbBytesPerSector)
        {
            return FatContractErrorCode.InvalidFormatSettings;
        }

        string upperLabel = volumeLabel.ToUpperInvariant();
        if (!ValidVolumeLabel(upperLabel))
        {
            return FatContractErrorCode.InvalidVolumeLabel;
        }

        ulong maxSectors = settings.MaxSectors == FatFormatSettings.NoMaxSectors
            ? Math.Min((ulong)device.TotalSectors, uint.MaxValue)
            : (ulong)settings.MaxSectors;

        if (maxSectors > uint.MaxValue ||
            maxSectors > (ulong)device.TotalSectors ||
            maxSectors < MinimumSectors)
        {
            return FatContractErrorCode.InvalidFormatSettings;
        }

        uint sectors = (uint)maxSectors;
        FatVersion version = GetFatVersion(settings.FormatType, sectors);
        uint sectorsPerCluster = GetSectorsPerCluster(version, sectors);
        if (sectorsPerCluster == 0)
        {
            return FatContractErrorCode.InvalidFormatSettings;
        }

        var disk = new Disk(device);
        TraceFormatGeometry(version, sectors, disk.TotalSectors);

        if (version == FatVersion.Fat32)
        {
            Format32(disk, sectors, upperLabel);
        }
        else
        {
            Format1216(disk, sectors, version, upperLabel);
        }

        disk.Flush();
        if (FatTrace.IsEnabled(FatTraceLevel.Info))
        {
            FatTrace.Log(
                FatTraceLevel.Info,
                $"Format complete on '{disk.Name}': writes={disk.WriteOperations} ({disk.SectorsWritten} sectors).");
        }

        return FatContractErrorCode.NoError;
    }

    public static FatVersion GetFatVersion(FatFormatType formatType, long sectors) =>
        formatType switch
        {
            FatFormatType.Fat12 => FatVersion.Fat12,
            FatFormatType.Fat16 => FatVersion.Fat16,
            FatFormatType.Fat32 => FatVersion.Fat32,
            _ => GetPreferredFatVersion((uint)Math.Clamp(sectors, 0, uint.MaxValue)),
        };

    private static FatVersion GetPreferredFatVersion(uint diskSectors) =>
        diskSectors <= 8400
            ? FatVersion.Fat12
            : diskSectors <= 1048576 ? FatVersion.Fat16 : FatVersion.Fat32;

    private static uint GetSectorsPerCluster(DiskSizeToSectorsPerCluster[] diskTable, uint diskSectors)
    {
        foreach (DiskSizeToSectorsPerCluster entry in diskTable)
        {
            if (diskSectors <= entry.MaxDiskSectors)
            {
                return entry.SectorsPerCluster;
            }
        }

        return 0;
    }

    private static uint GetSectorsPerCluster(FatVersion fatVersion, uint diskSectors) =>
        fatVersion switch
        {
            FatVersion.Fat12 => GetSectorsPerCluster(DiskTable12, diskSectors),
            FatVersion.Fat16 => GetSectorsPerCluster(DiskTable16, diskSectors),
            _ => GetSectorsPerCluster(DiskTable32, diskSectors),
        };

    private static uint GetRootDirectoryEntries(FatVersion fatVersion) =>
        fatVersion == FatVersion.Fat32 ? 0 : BpbRootEntryCount16;

    private static uint GetRootDirectorySectors(FatVersion fatVersion)
    {
        uint rootBytes = GetRootDirectoryEntries(fatVersion) * DirectoryEntry.Length;
        return (rootBytes + (BpbBytesPerSector - 1)) / BpbBytesPerSector;
    }

    private static uint GetReservedSectorCount(FatVersion fatVersion) =>
        fatVersion == FatVersion.Fat32 ? 32u : 1u;

    private static uint GetSectorsPerFat(FatVersion fatVersion, uint diskSectors)
    {
        uint tmpVal1 = diskSectors - (GetReservedSectorCount(fatVersion) + GetRootDirectorySectors(fatVersion));
        uint tmpVal2;

        if (fatVersion == FatVersion.Fat12)
        {
            tmpVal2 = (2u * BpbBytesPerSector / 3u * GetSectorsPerCluster(fatVersion, diskSectors)) + BpbNumberOfFats;
        }
        else
        {
            tmpVal2 = (BpbBytesPerSector / Fat16PointerSize * GetSectorsPerCluster(fatVersion, diskSectors)) + BpbNumberOfFats;
            if (fatVersion == FatVersion.Fat32)
            {
                tmpVal2 /= 2;
            }
        }

        uint sectorsPerFat = (tmpVal1 + (tmpVal2 - 1)) / tmpVal2;
        Debug.Assert(fatVersion == FatVersion.Fat32 || sectorsPerFat <= 0xffff);
        return sectorsPerFat;
    }

    private static uint GetMaxClusters(FatVersion fatVersion, uint sectorsPerFat) =>
        fatVersion switch
        {
            FatVersion.Fat12 => (sectorsPerFat * BpbBytesPerSector * 2 / 3) - 2,
            FatVersion.Fat16 => (sectorsPerFat * BpbBytesPerSector / 2) - 2,
            _ => (sectorsPerFat * BpbBytesPerSector / 4) - 2,
        };

    private static uint GetCountOfClusters(FatVersion fatVersion, uint diskSectors)
    {
        uint sectorsPerCluster = GetSectorsPerCluster(fatVersion, diskSectors);
        uint usedSectors = GetSectorOfFirstCluster(fatVersion, diskSectors);
        return (diskSectors - usedSectors) / sectorsPerCluster;
    }

    private static uint GetSectorOfFirstCluster(FatVersion fatVersion, uint diskSectors) =>
        GetReservedSectorCount(fatVersion) +
        (BpbNumberOfFats * GetSectorsPerFat(fatVersion, diskSectors)) +
        GetRootDirectorySectors(fatVersion);

    private static uint GetSectorOfFat(FatVersion fatVersion, uint diskSectors, uint fatNumber, uint sectorNumber)
    {
        Debug.Assert(fatNumber < BpbNumberOfFats);
        return GetReservedSectorCount(fatVersion) +
               (fatNumber * GetSectorsPerFat(fatVersion, diskSectors)) +
               sectorNumber;
    }

    private static uint GetSectorOfRootDirectory(FatVersion fatVersion, uint diskSectors, uint sectorNumber) =>
        GetReservedSectorCount(fatVersion) +
        (BpbNumberOfFats * GetSectorsPerFat(fatVersion, diskSectors)) +
        sectorNumber;

    private static uint GetTotalSectors(FatVersion fatVersion, uint diskSectors, uint numberOfFats)
    {
        uint sectorsPerFat = GetSectorsPerFat(fatVersion, diskSectors);
        uint sectorsPerCluster = GetSectorsPerCluster(fatVersion, diskSectors);
        uint totalSectors =
            GetReservedSectorCount(fatVersion) +
            (numberOfFats * sectorsPerFat) +
            GetRootDirectorySectors(fatVersion) +
            (GetMaxClusters(fatVersion, sectorsPerFat) * sectorsPerCluster);
        return totalSectors < diskSectors ? totalSectors : diskSectors;
    }

    private static void SignBootSector(byte[] bootSector)
    {
        bootSector[510] = Bpb.Byte510Value;
        bootSector[511] = Bpb.Byte511Value;
    }

    private static void WriteToDisk(Disk disk, uint sector, byte[] data)
    {
        if (disk.Write(sector, data) is null)
        {
            throw new IOException($"Failed to write sector {sector}.");
        }
    }

    private static void ClearSectors(Disk disk, uint startSector, uint sectorCount)
    {
        const uint RoundSectors = 64;
        byte[] buffer = new byte[RoundSectors * BpbBytesPerSector];

        while (sectorCount != 0)
        {
            uint todo = Math.Min(RoundSectors, sectorCount);
            if (disk.Write(startSector, buffer, 0, todo * BpbBytesPerSector) is null)
            {
                throw new IOException($"Failed to zero sectors starting at {startSector}.");
            }

            sectorCount -= todo;
            startSector += todo;
        }
    }

    private static void ClearReservedArea(Disk disk, FatVersion fatVersion) =>
        ClearSectors(disk, 1, GetReservedSectorCount(fatVersion) - 1);

    private static void ClearFat(Disk disk, uint diskSectors, FatVersion fatVersion)
    {
        uint fatStart = GetSectorOfFat(fatVersion, diskSectors, 0, 0);
        uint fatSectors = GetSectorsPerFat(fatVersion, diskSectors);
        ClearSectors(disk, fatStart, fatSectors * BpbNumberOfFats);
    }

    private static byte JumpSize(FatVersion version) =>
        version == FatVersion.Fat32
            ? (byte)(Bpb32.Length + Bpb.Length - 2)
            : (byte)(Bpb1x.Length + Bpb.Length - 2);

    private static void InitializeBpb(Disk disk, uint diskSectors, FatVersion version, ref Bpb bpb)
    {
        bpb.JmpBoot0 = 0xeb;
        bpb.JmpBoot1 = JumpSize(version);
        bpb.JmpBoot2 = 0x90;
        bpb.OemName = "MSWIN4.1";
        bpb.BytesPerSector = (ushort)BpbBytesPerSector;
        bpb.SectorsPerCluster = (byte)GetSectorsPerCluster(version, diskSectors);
        bpb.ReservedSectorCount = (ushort)GetReservedSectorCount(version);
        bpb.NumberOfFats = (byte)BpbNumberOfFats;
        bpb.RootEntryCount = (ushort)GetRootDirectoryEntries(version);
        bpb.Media = (disk.DiskAttributes & DiskAttributes.Removable) != 0
            ? BpbRemovableMedia
            : BpbFixedMedia;

        uint totalSectors = GetTotalSectors(version, diskSectors, bpb.NumberOfFats);
        if (version == FatVersion.Fat32 || totalSectors > 0xffff)
        {
            bpb.TotalSectors16 = 0;
            bpb.TotalSectors32 = totalSectors;
        }
        else
        {
            bpb.TotalSectors16 = (ushort)totalSectors;
            bpb.TotalSectors32 = 0;
        }

        bpb.FatSize16 = version == FatVersion.Fat32
            ? (ushort)0
            : (ushort)GetSectorsPerFat(version, diskSectors);

        bpb.SectorsPerTrack = BpbDefaultSectorsPerTrack;
        bpb.NumberOfHeads = BpbDefaultNumberOfHeads;

        Debug.Assert(disk.StartSector <= uint.MaxValue);
        bpb.HiddenSectors = (uint)disk.StartSector;
    }

    private static void WriteFatSector0(Disk disk, uint diskSectors, FatVersion fatVersion, byte[] sector)
    {
        for (uint i = 1; i < BpbNumberOfFats; i++)
        {
            byte[] copy = new byte[sector.Length];
            Buffer.BlockCopy(sector, 0, copy, 0, sector.Length);
            WriteToDisk(disk, GetSectorOfFat(fatVersion, diskSectors, i, 0), copy);
        }

        WriteToDisk(disk, GetSectorOfFat(fatVersion, diskSectors, 0, 0), sector);
    }

    // Original bug (Format.sg, GetSanitizedVolumeLabel): tested buffer[start] (the output) instead of label[start]
    // (the input) when trimming leading characters.
    private static char[] GetSanitizedVolumeLabel(string label)
    {
        char[] buffer = new char[DirectoryEntry.ShortNameEntryLength];
        Array.Fill(buffer, ' ');

        int start = 0;
        int length = label.Length;
        while (length != 0 && (label[start] == ' ' || label[start] == '.'))
        {
            start++;
            length--;
        }

        if (length > DirectoryEntry.ShortNameEntryLength)
        {
            length = DirectoryEntry.ShortNameEntryLength;
        }

        for (int i = 0; i < length; i++)
        {
            char c = char.ToUpperInvariant(label[start + i]);
            buffer[i] = DirectoryEntry.ValidShortNameCharacter(c) ? c : '_';
        }

        return buffer;
    }

    private static void InitializeBpb1x(string volumeLabel, FatVersion version, ref Bpb1x bpb1x)
    {
        bpb1x.DriveNumber = BpbDefaultDriveNumber;
        bpb1x.BootSignature = Bpb1x.ExpectedBootSignature;
        bpb1x.VolumeId = (uint)DateTime.Now.Ticks;
        bpb1x.VolumeLabel = volumeLabel;
        bpb1x.FileSystemType = version == FatVersion.Fat12 ? Fat12TypeLabel : Fat16TypeLabel;
    }

    private static void InitializeBootSector1216(Disk disk, uint diskSectors, FatVersion fatVersion, string volumeLabel)
    {
        byte[] sector0 = new byte[BpbBytesPerSector];
        ref Bpb bpb = ref MemoryMarshal.AsRef<Bpb>(sector0);
        InitializeBpb(disk, diskSectors, fatVersion, ref bpb);

        ref Bpb1x bpb1x = ref MemoryMarshal.AsRef<Bpb1x>(sector0.AsSpan(Bpb.Length));
        InitializeBpb1x(volumeLabel, fatVersion, ref bpb1x);

        SignBootSector(sector0);
        WriteToDisk(disk, 0, sector0);
    }

    private static void InitializeFat12(Disk disk, byte[] sector)
    {
        sector[0] = (disk.DiskAttributes & DiskAttributes.Removable) != 0
            ? BpbRemovableMedia
            : BpbFixedMedia;
        sector[1] = 0xff;
        sector[2] = 0xff;
    }

    private static void InitializeFat16(Disk disk, byte[] sector)
    {
        const ushort fat0hi = 0xff00;
        ushort media = (disk.DiskAttributes & DiskAttributes.Removable) != 0
            ? BpbRemovableMedia
            : BpbFixedMedia;
        BinaryPrimitives.WriteUInt16LittleEndian(sector.AsSpan(0), (ushort)(fat0hi | media));
        BinaryPrimitives.WriteUInt16LittleEndian(sector.AsSpan(2), 0xffff);
    }

    private static void InitializeFat1216(Disk disk, uint diskSectors, FatVersion fatVersion)
    {
        ClearFat(disk, diskSectors, fatVersion);

        byte[] sector = new byte[BpbBytesPerSector];
        if (fatVersion == FatVersion.Fat16)
        {
            InitializeFat16(disk, sector);
        }
        else
        {
            InitializeFat12(disk, sector);
        }

        WriteFatSector0(disk, diskSectors, fatVersion, sector);
    }

    private static void ClearRootDirectory1216(Disk disk, uint diskSectors, FatVersion fatVersion) =>
        ClearSectors(
            disk,
            GetSectorOfRootDirectory(fatVersion, diskSectors, 0),
            GetRootDirectorySectors(fatVersion));

    private static void InitializeRootDirectory1216(Disk disk, uint diskSectors, FatVersion fatVersion, string volumeLabel)
    {
        ClearRootDirectory1216(disk, diskSectors, fatVersion);

        byte[] sector = new byte[BpbBytesPerSector];
        char[] v = GetSanitizedVolumeLabel(volumeLabel);
        ref DirectoryEntry de = ref MemoryMarshal.AsRef<DirectoryEntry>(sector);
        de.InitializeAsVolumeId(v);

        WriteToDisk(disk, GetSectorOfRootDirectory(fatVersion, diskSectors, 0), sector);
    }

    private static void Format1216(Disk disk, uint diskSectors, FatVersion fatVersion, string volumeLabel)
    {
        ClearReservedArea(disk, fatVersion);
        InitializeBootSector1216(disk, diskSectors, fatVersion, volumeLabel);
        InitializeFat1216(disk, diskSectors, fatVersion);
        InitializeRootDirectory1216(disk, diskSectors, fatVersion, volumeLabel);
    }

    private static void InitializeBpb32(uint diskSectors, string volumeLabel, ref Bpb32 bpb32)
    {
        bpb32.FatSize32 = GetSectorsPerFat(FatVersion.Fat32, diskSectors);
        bpb32.ExtFlags = 0;
        bpb32.FsVersion = 0;
        bpb32.RootCluster = Fat32RootDirectoryCluster;
        bpb32.FsInfoSector = (ushort)Fat32FsInfoSector;
        bpb32.BootRecordCopy = (ushort)Fat32BackupSector;
        bpb32.DriveNumber = BpbDefaultDriveNumber;
        bpb32.BootSignature = Bpb32.ExpectedBootSignature;
        bpb32.VolumeId = (uint)DateTime.Now.Ticks;
        bpb32.VolumeLabel = volumeLabel;
        bpb32.FileSystemType = Fat32TypeLabel;
    }

    private static void InitializeBootSector32(Disk disk, uint diskSectors, string volumeLabel, byte[] bootSector)
    {
        ref Bpb bpb = ref MemoryMarshal.AsRef<Bpb>(bootSector);
        InitializeBpb(disk, diskSectors, FatVersion.Fat32, ref bpb);

        ref Bpb32 bpb32 = ref MemoryMarshal.AsRef<Bpb32>(bootSector.AsSpan(Bpb.Length));
        InitializeBpb32(diskSectors, volumeLabel, ref bpb32);

        SignBootSector(bootSector);
    }

    private static void InitializeFsInfo32(Disk disk, uint diskSectors)
    {
        byte[] sector = new byte[BpbBytesPerSector];
        ref FsInfo32 fsInfo32 = ref MemoryMarshal.AsRef<FsInfo32>(sector);
        fsInfo32.Initialize(
            GetCountOfClusters(FatVersion.Fat32, diskSectors) - 1,
            Fat32RootDirectoryCluster + 1);
        WriteToDisk(disk, Fat32FsInfoSector, sector);
    }

    private static void InitializeBackupBootSector(Disk disk, byte[] bootSector)
    {
        byte[] backup = new byte[BpbBytesPerSector];
        Buffer.BlockCopy(bootSector, 0, backup, 0, backup.Length);
        WriteToDisk(disk, Fat32BackupSector, backup);
    }

    private static void InitializeFat32(Disk disk, uint diskSectors)
    {
        ClearFat(disk, diskSectors, FatVersion.Fat32);

        const uint fat0hi = 0x0fffff00;
        byte[] sector = new byte[BpbBytesPerSector];

        uint media = (disk.DiskAttributes & DiskAttributes.Removable) != 0
            ? BpbRemovableMedia
            : BpbFixedMedia;
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(0), fat0hi | media);
        BinaryPrimitives.WriteUInt32LittleEndian(
            sector.AsSpan(4),
            Fat32CleanShutdown | Fat32NotErrorShutdown | 0x03ffffffu);
        BinaryPrimitives.WriteUInt32LittleEndian(
            sector.AsSpan(Fat32RootDirectoryCluster * 4),
            Fat32Eoc);

        WriteFatSector0(disk, diskSectors, FatVersion.Fat32, sector);
    }

    private static void InitializeRootDirectory32(Disk disk, uint diskSectors, string volumeLabel)
    {
        uint clusterLength = BpbBytesPerSector * GetSectorsPerCluster(FatVersion.Fat32, diskSectors);
        byte[] cluster = new byte[clusterLength];
        char[] v = GetSanitizedVolumeLabel(volumeLabel);

        ref DirectoryEntry de = ref MemoryMarshal.AsRef<DirectoryEntry>(cluster);
        de.InitializeAsVolumeId(v);

        WriteToDisk(disk, GetSectorOfFirstCluster(FatVersion.Fat32, diskSectors), cluster);
    }

    private static void Format32(Disk disk, uint diskSectors, string volumeLabel)
    {
        ClearReservedArea(disk, FatVersion.Fat32);

        byte[] sector0 = new byte[BpbBytesPerSector];
        InitializeBootSector32(disk, diskSectors, volumeLabel, sector0);
        InitializeBackupBootSector(disk, sector0);
        InitializeFsInfo32(disk, diskSectors);

        WriteToDisk(disk, 0, sector0);

        InitializeFat32(disk, diskSectors);
        InitializeRootDirectory32(disk, diskSectors, volumeLabel);
    }

    private static void TraceFormatGeometry(FatVersion version, uint diskSectorsUsed, ulong diskSectorsAvailable)
    {
        if (!FatTrace.IsEnabled(FatTraceLevel.Info))
        {
            return;
        }

        uint rootSectors = GetRootDirectorySectors(version);
        uint reservedSectors = GetReservedSectorCount(version);
        uint sectorsPerFat = GetSectorsPerFat(version, diskSectorsUsed);
        uint totalClusters = GetCountOfClusters(version, diskSectorsUsed);
        uint sectorsPerCluster = GetSectorsPerCluster(version, diskSectorsUsed);
        uint usedSectors = reservedSectors + rootSectors + (sectorsPerFat * BpbNumberOfFats) + (totalClusters * sectorsPerCluster);

        FatTrace.Log(
            FatTraceLevel.Info,
            $"Formatting disk with {version}: sectors={diskSectorsUsed}/{diskSectorsAvailable}, reserved={reservedSectors}, rootSectors={rootSectors}, sectorsPerFat={sectorsPerFat}, clusters={totalClusters}, sectorsPerCluster={sectorsPerCluster}, usedSectors={usedSectors}.");
    }

    private static bool ValidVolumeLabel(string volumeLabel)
    {
        if (volumeLabel.Length > DirectoryEntry.ShortNameEntryLength)
        {
            return false;
        }

        foreach (char c in volumeLabel)
        {
            if (!DirectoryEntry.ValidShortNameCharacter(c))
            {
                return false;
            }
        }

        return true;
    }

    private static void GetFormatSettings(ulong diskSectors, out uint usableSectors, out FatFormatType formatType)
    {
        usableSectors = (uint)Math.Min(diskSectors, uint.MaxValue);
        FatVersion v = GetPreferredFatVersion(usableSectors);
        formatType = v switch
        {
            FatVersion.Fat12 => FatFormatType.Fat12,
            FatVersion.Fat16 => FatFormatType.Fat16,
            _ => FatFormatType.Fat32,
        };
    }
}

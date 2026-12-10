using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SingFat.Device;
using SingFat.Directories;
using SingFat.Files;
using SingFat.OnDisk;
using SingFat.Volume;
using SingFat.Device.Models;
using SingFat.Directories.Models;
using SingFat.Files.Models;
using SingFat.Volume.Models;

namespace SingFat.Tests;

public sealed class FatRoundTripTests : IDisposable
{
    public void Dispose()
    {
        if (FatVolume.IsMounted)
        {
            FatVolume.Unmount();
        }
    }

    [Theory]
    [InlineData(FatFormatType.Fat12, 2880, FatVersion.Fat12, 0)]
    [InlineData(FatFormatType.Fat12, 2880, FatVersion.Fat12, 64)]
    [InlineData(FatFormatType.Fat16, 16384, FatVersion.Fat16, 0)]
    [InlineData(FatFormatType.Fat16, 16384, FatVersion.Fat16, 64)]
    [InlineData(FatFormatType.Fat32, 70000, FatVersion.Fat32, 0)]
    [InlineData(FatFormatType.Fat32, 70000, FatVersion.Fat32, 64)]
    public void FormatMountWriteUnmountAndRemountPersistsData(
        FatFormatType formatType,
        long totalSectors,
        FatVersion expectedVersion,
        int writeQueueSize)
    {
        using var device = new MemoryBlockDevice(totalSectors, $"mem-{expectedVersion}");
        var formatSettings = new FatFormatSettings(formatType, totalSectors, 512);
        Assert.Equal(FatContractErrorCode.NoError, FatFormatter.Format(device, "SINGTEST", formatSettings));

        var mountSettings = new FatMountSettings(
            ReadOnly: false,
            CacheMegabytes: 2,
            DirectoryCacheSize: 32,
            FileCacheSize: 32,
            WriteQueueSize: writeQueueSize);

        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, mountSettings));
        Assert.True(FatVolume.IsMounted);
        Assert.Equal(expectedVersion, FatVolume.FatVersion);
        Assert.Equal(expectedVersion, FatVolume.Info.Version);

        Assert.Equal(FatErrorCode.NoError, FatVolume.CreateDirectory("/docs"));
        Assert.Equal(FatErrorCode.NoError, FatVolume.CreateDirectory("/docs/Nested Long Folder Name"));
        Assert.Equal(FatErrorCode.AlreadyExists, FatVolume.CreateDirectory("/docs"));

        string longFilePath = "/docs/Nested Long Folder Name/A Very Long Filename Spanning Multiple LFN Entries 1234567890.txt";
        byte[] payload = BuildDeterministicPayload(25_000);

        FatResult<FatFile> created = FatVolume.CreateAndOpenFile(longFilePath);
        Assert.True(created.IsSuccess);
        FatFile file = created.Value!;
        FatIoResult write = file.Write(payload, 0, 0, payload.Length);
        Assert.True(write.IsSuccess);
        Assert.Equal(payload.Length, write.BytesTransferred);
        Assert.Equal(payload.Length, file.Length);

        // Deleting an open file must fail with IsOpen.
        Assert.Equal(FatErrorCode.IsOpen, FatVolume.DeleteFile(longFilePath));
        file.Close();

        // Create and delete a temporary file to exercise cluster reclamation.
        FatResult<FatFile> tempCreated = FatVolume.CreateAndOpenFile("/temp.bin");
        Assert.True(tempCreated.IsSuccess);
        byte[] tempBytes = Encoding.UTF8.GetBytes("temporary content");
        Assert.True(tempCreated.Value!.Write(tempBytes, 0, 0, tempBytes.Length).IsSuccess);
        tempCreated.Value!.Close();
        Assert.Equal(FatErrorCode.NoError, FatVolume.DeleteFile("/temp.bin"));
        Assert.Equal(FatErrorCode.NotFound, FatVolume.DeleteFile("/temp.bin"));

        // Non-empty directory cannot be deleted.
        Assert.Equal(FatErrorCode.DirectoryNotEmpty, FatVolume.DeleteDirectory("/docs"));

        // Unmount flushes all dirty blocks and validates cache cleanliness.
        FatVolume.Unmount();
        Assert.False(FatVolume.IsMounted);

        // Remount read-only and verify full persistence.
        var roSettings = new FatMountSettings(ReadOnly: true, CacheMegabytes: 2);
        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, roSettings));
        Assert.True(FatVolume.IsReadOnly);
        Assert.Equal(FatErrorCode.AccessDenied, FatVolume.CreateFile("/nope.txt"));

        FatResult<FatFile> reopened = FatVolume.OpenFile(longFilePath);
        Assert.True(reopened.IsSuccess);
        try
        {
            Assert.Equal(payload.Length, reopened.Value!.Length);
            Assert.Equal("A Very Long Filename Spanning Multiple LFN Entries 1234567890.txt", reopened.Value!.Name);
            Assert.Equal(longFilePath, reopened.Value!.FullPathName);

            byte[] readBack = new byte[payload.Length];
            FatIoResult read = reopened.Value!.Read(readBack, 0, 0, readBack.Length);
            Assert.True(read.IsSuccess);
            Assert.Equal(payload.Length, read.BytesTransferred);
            Assert.Equal(payload, readBack);
        }
        finally
        {
            reopened.Value!.Close();
        }

        // Case-insensitive lookup works on remount.
        FatResult<FatFileAttributes> attrs = FatVolume.GetAttributes(longFilePath.ToUpperInvariant());
        Assert.True(attrs.IsSuccess);
        Assert.Equal(FatNodeType.File, attrs.Value.Type);
        Assert.Equal(payload.Length, attrs.Value.FileSize);

        FatResult<FatDirectory> root = FatVolume.OpenDirectory("/");
        Assert.True(root.IsSuccess);
        try
        {
            IReadOnlyList<FatEnumerationRecord> entries = root.Value!.Enumerate();
            FatEnumerationRecord onlyEntry = Assert.Single(entries);
            Assert.Equal("docs", onlyEntry.Path);
            Assert.Equal(FatNodeType.Directory, onlyEntry.Type);
        }
        finally
        {
            root.Value!.Close();
        }

        FatVolume.Unmount();
    }

    [Fact]
    public void FileBlockDevicePersistsFat16ImageOnHostDisk()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"singfat-{Guid.NewGuid():N}.img");
        try
        {
            using (FileBlockDevice created = FileBlockDevice.Create(tempPath, 10_000, overwrite: true))
            {
                Assert.True(FatFormatter.TryGetPreferredFormatSettings(created, out FatFormatSettings preferred));
                Assert.Equal(FatFormatType.Fat16, preferred.FormatType);
                Assert.Equal(FatContractErrorCode.NoError, FatFormatter.Format(created, "HOSTIMG", preferred));

                Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(created));
                FatResult<FatFile> file = FatVolume.CreateAndOpenFile("/hello.txt");
                Assert.True(file.IsSuccess);
                byte[] message = Encoding.UTF8.GetBytes("Hello from Singularity FAT on .NET 11!");
                Assert.True(file.Value!.Write(message, 0, 0, message.Length).IsSuccess);
                file.Value!.Close();
                FatVolume.Unmount();
            }

            using (FileBlockDevice reopened = FileBlockDevice.Open(tempPath, readOnly: true))
            {
                Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(reopened, new FatMountSettings(ReadOnly: true)));
                FatResult<FatFile> file = FatVolume.OpenFile("/hello.txt");
                Assert.True(file.IsSuccess);
                byte[] buffer = new byte[file.Value!.Length];
                FatIoResult read = file.Value!.Read(buffer, 0, 0, buffer.Length);
                file.Value!.Close();
                FatVolume.Unmount();

                Assert.True(read.IsSuccess);
                Assert.Equal("Hello from Singularity FAT on .NET 11!", Encoding.UTF8.GetString(buffer));
            }
        }
        finally
        {
            if (FatVolume.IsMounted)
            {
                FatVolume.Unmount();
            }

            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Fact]
    public void FormatValidationRejectsInvalidInputs()
    {
        using var tiny = new MemoryBlockDevice(100, "tiny");
        Assert.Equal(FatContractErrorCode.InvalidSectorCount, FatFormatter.Format(tiny, "TINY"));

        using var ro = new MemoryBlockDevice(4000, "ro", attributes: DiskAttributes.ReadOnly);
        Assert.Equal(FatContractErrorCode.ReadOnlyDisk, FatFormatter.Format(ro, "RO"));

        using var smallForFat32 = new MemoryBlockDevice(4000, "small32");
        Assert.Equal(
            FatContractErrorCode.InvalidFormatSettings,
            FatFormatter.Format(smallForFat32, "BAD32", new FatFormatSettings(FatFormatType.Fat32, 4000, 512)));

        using var badLabel = new MemoryBlockDevice(4000, "badlabel");
        Assert.Equal(FatContractErrorCode.InvalidVolumeLabel, FatFormatter.Format(badLabel, "TOOLONGVOLUMELABEL"));
        Assert.Equal(FatContractErrorCode.InvalidVolumeLabel, FatFormatter.Format(badLabel, "BAD/NAME"));
    }

    private static byte[] BuildDeterministicPayload(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(((i * 31) + (i / 251)) & 0xff);
        }

        return data;
    }

    [Fact]
    public void MultiFileDirectoryGrowthAndShortNameLookupWorkAcrossClusters()
    {
        using var device = new MemoryBlockDevice(16384, "fat16-dirgrow");
        Assert.Equal(FatContractErrorCode.NoError, FatFormatter.Format(device, "DIRGROW"));
        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(WriteQueueSize: 0)));

        Assert.Equal(FatErrorCode.NoError, FatVolume.CreateDirectory("/many"));
        FatResult<FatDirectory> opened = FatVolume.OpenDirectory("/many");
        Assert.True(opened.IsSuccess);
        FatDirectory dir = opened.Value!;
        try
        {
            for (int i = 1; i <= 80; i++)
            {
                string name = string.Create(CultureInfo.InvariantCulture, $"Long File Entry Number {i:D4}.txt");
                Assert.Equal(FatErrorCode.NoError, dir.CreateFile(name));
            }

            // First collision short name should resolve to the first file.
            Assert.True(dir.Exists("LONGFI~1.TXT"));
            Assert.True(dir.Exists("Long File Entry Number 0080.txt"));
            Assert.Equal(80, dir.Enumerate().Count);
        }
        finally
        {
            dir.Close();
        }

        FatVolume.Unmount();
    }

    [Fact]
    public void GrowingDirectoryOnPreDirtiedDiskLeavesZeroedTrailingEntries()
    {
        // Pre-fill the entire backing disk with non-zero bytes (0xA5) to simulate a pre-used physical USB stick.
        byte[] rawDisk = new byte[70000 * 512];
        Array.Fill(rawDisk, (byte)0xA5);

        using var device = new MemoryBlockDevice(rawDisk, "dirty-usb-fat32");
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "DIRTYUSB", new FatFormatSettings(FatFormatType.Fat32, 70000)));
        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 4)));

        // Grow root directory across multiple clusters (512 B/cluster = 16 entries/cluster),
        // including a very long filename that itself spans > 1 cluster (20 entries).
        string extraLongName = $"{new string('x', 220)}.txt";
        Assert.Equal(FatErrorCode.NoError, FatVolume.CreateFile($"/{extraLongName}"));

        for (int i = 1; i <= 25; i++)
        {
            string name = string.Create(CultureInfo.InvariantCulture, $"/A Long Filename Entry For Cluster Growth Test {i:D2}.dat");
            Assert.Equal(FatErrorCode.NoError, FatVolume.CreateFile(name));
        }

        // Delete the final file to also exercise LockedUpdateEndOfDirectoryMarker.
        Assert.Equal(
            FatErrorCode.NoError,
            FatVolume.DeleteFile("/A Long Filename Entry For Cluster Growth Test 25.dat"));

        FatVolumeInfo info = FatVolume.Info;
        FatVolume.Unmount();

        // Walk root directory's cluster chain directly on raw disk bytes and verify zero non-zero trailing bytes past 0x00.
        ReadOnlySpan<byte> diskSpan = device.AsSpan();
        int bps = info.BytesPerSector;
        int spc = info.SectorsPerCluster;
        int bpc = info.BytesPerCluster;
        int fatStartByte = (int)info.FirstFatSector * bps;
        int dataStartSector = (int)info.FirstClusterSector;

        List<uint> rootClusters = [];
        uint cluster = (uint)info.RootCluster;
        while (cluster is >= 2 and < 0x0ffffff8)
        {
            rootClusters.Add(cluster);
            cluster = BinaryPrimitives.ReadUInt32LittleEndian(diskSpan.Slice(fatStartByte + ((int)cluster * 4), 4)) & 0x0fffffffu;
        }

        Assert.True(rootClusters.Count >= 4, $"Expected root directory to span multiple clusters, got {rootClusters.Count}.");

        bool seenEndOfDirectory = false;
        foreach (uint cl in rootClusters)
        {
            int clusterByteOffset = (dataStartSector + (((int)cl - 2) * spc)) * bps;
            ReadOnlySpan<byte> clusterBytes = diskSpan.Slice(clusterByteOffset, bpc);

            for (int entry = 0; entry < bpc; entry += 32)
            {
                ReadOnlySpan<byte> slot = clusterBytes.Slice(entry, 32);
                if (!seenEndOfDirectory)
                {
                    if (slot[0] == 0)
                    {
                        seenEndOfDirectory = true;
                        Assert.All(slot.ToArray(), b => Assert.Equal((byte)0, b));
                    }
                }
                else
                {
                    Assert.All(slot.ToArray(), b => Assert.Equal((byte)0, b));
                }
            }
        }

        Assert.True(seenEndOfDirectory);
    }
}

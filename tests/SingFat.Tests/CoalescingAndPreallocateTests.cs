using System.Collections.Concurrent;
using SingFat.Device;
using SingFat.Diagnostics;
using SingFat.Files;
using SingFat.Volume;
using SingFat.Files.Models;
using SingFat.Volume.Models;

namespace SingFat.Tests;

public sealed class CoalescingAndPreallocateTests : IDisposable
{
    public void Dispose()
    {
        if (FatVolume.IsMounted)
        {
            FatVolume.Unmount();
        }

        FatTrace.Sink = null;
        FatTrace.MinimumLevel = FatTraceLevel.Debug;
    }

    [Fact]
    public void BlockWriterCoalescesContiguousWritesIntoLargeBulkTransfers()
    {
        var debugTraces = new ConcurrentQueue<string>();
        FatTrace.MinimumLevel = FatTraceLevel.Debug;
        FatTrace.Sink = (level, msg) =>
        {
            if (level == FatTraceLevel.Debug)
            {
                debugTraces.Enqueue(msg);
            }
        };

        using var device = new MemoryBlockDevice(70000, "coalesce-fat32");
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "COALESCE", new FatFormatSettings(FatFormatType.Fat32, 70000)));

        Assert.Equal(
            FatContractErrorCode.NoError,
            FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 16, WriteQueueSize: 2048)));

        // 2 MiB = 4,096 clusters (512 B each on a 70,000-sector FAT32 volume).
        byte[] payload = BuildPattern(2 * 1024 * 1024);

        FatResult<FatFile> created = FatVolume.CreateAndOpenFile("/bulk.bin");
        Assert.True(created.IsSuccess);
        FatFile file = created.Value!;
        Assert.Equal(FatFileError.NoError, file.Preallocate(payload.Length));

        // Write in two 1 MiB chunks.
        Assert.True(file.Write(payload, 0, 0, 1024 * 1024).IsSuccess);
        Assert.True(file.Write(payload, 1024 * 1024, 1024 * 1024, 1024 * 1024).IsSuccess);
        file.Close();

        FatVolume.Unmount();

        // Coalescing should turn 4,096 cluster writes + FAT updates into far fewer bulk disk writes.
        string[] messages = [.. debugTraces];
        Assert.Contains(messages, m => m.Contains("writing coalesced", StringComparison.Ordinal));

        // Verify byte-for-byte persistence on read-only remount.
        FatTrace.Sink = null;
        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(ReadOnly: true, CacheMegabytes: 4)));
        FatResult<FatFile> reopened = FatVolume.OpenFile("/bulk.bin");
        Assert.True(reopened.IsSuccess);
        try
        {
            byte[] readBack = new byte[payload.Length];
            Assert.True(reopened.Value!.Read(readBack, 0, 0, readBack.Length).IsSuccess);
            Assert.Equal(payload, readBack);
        }
        finally
        {
            reopened.Value!.Close();
        }

        FatVolume.Unmount();
    }

    [Fact]
    public void CoalescingSignificantlyReducesWriteOperationsComparedToSyncMode()
    {
        byte[] payload = BuildPattern(512 * 1024); // 512 KiB = 1,024 clusters

        long syncWrites = MeasureWriteOps(payload, writeQueueSize: 0);
        long coalescedWrites = MeasureWriteOps(payload, writeQueueSize: 2048);

        Assert.True(
            coalescedWrites < syncWrites / 10,
            $"Expected coalesced writes ({coalescedWrites}) to be at least 10x fewer than sync writes ({syncWrites}).");
    }

    [Fact]
    public void OutOfOrderWritesAndSmallQueueOverflowPersistAccurately()
    {
        using var device = new MemoryBlockDevice(70000, "overflow-fat32");
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "OVRFLOW", new FatFormatSettings(FatFormatType.Fat32, 70000)));

        // Small queue (64) forces repeated overflow batch drains while writing 512 KiB out of order.
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 4, WriteQueueSize: 64)));

        byte[] payload = BuildPattern(512 * 1024 + 137); // includes trailing partial cluster
        FatResult<FatFile> created = FatVolume.CreateAndOpenFile("/reverse.bin");
        Assert.True(created.IsSuccess);
        FatFile file = created.Value!;
        Assert.Equal(FatFileError.NoError, file.Preallocate(payload.Length));

        // Write 32 KiB chunks in reverse order to exercise LBA sorting before coalescing.
        const int chunkSize = 32 * 1024;
        for (int offset = (payload.Length / chunkSize) * chunkSize; offset >= 0; offset -= chunkSize)
        {
            int count = Math.Min(chunkSize, payload.Length - offset);
            if (count > 0)
            {
                FatIoResult wr = file.Write(payload, offset, offset, count);
                Assert.True(wr.IsSuccess);
                Assert.Equal(count, wr.BytesTransferred);
            }
        }

        file.Close();
        FatVolume.Unmount();

        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(ReadOnly: true, CacheMegabytes: 4)));
        FatResult<FatFile> reopened = FatVolume.OpenFile("/reverse.bin");
        Assert.True(reopened.IsSuccess);
        try
        {
            Assert.Equal(payload.Length, reopened.Value!.Length);
            byte[] readBack = new byte[payload.Length];
            Assert.True(reopened.Value!.Read(readBack, 0, 0, readBack.Length).IsSuccess);
            Assert.Equal(payload, readBack);
        }
        finally
        {
            reopened.Value!.Close();
        }

        FatVolume.Unmount();
    }

    [Fact]
    public void PreallocateValidatesBoundsNoSpaceAndReadOnly()
    {
        using var device = new MemoryBlockDevice(2880, "prealloc-fat12");
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "PREALC", new FatFormatSettings(FatFormatType.Fat12, 2880)));

        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 2)));

        FatResult<FatFile> created = FatVolume.CreateAndOpenFile("/test.bin");
        Assert.True(created.IsSuccess);
        FatFile file = created.Value!;

        Assert.Equal(FatFileError.BadFileOffset, file.Preallocate(-1));
        Assert.Equal(FatFileError.BadFileOffset, file.Preallocate((long)uint.MaxValue + 1));
        Assert.Equal(FatFileError.NoSpace, file.Preallocate(10 * 1024 * 1024)); // > 1.44 MB floppy
        Assert.Equal(0, file.Length);

        Assert.Equal(FatFileError.NoError, file.Preallocate(1500));
        Assert.Equal(1500, file.Length);
        Assert.Equal(FatFileError.NoError, file.Preallocate(1000)); // <= current length is a no-op
        Assert.Equal(1500, file.Length);

        file.Close();
        FatVolume.Unmount();

        // Read-only mount rejects Preallocate.
        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(ReadOnly: true, CacheMegabytes: 2)));
        FatResult<FatFile> roFile = FatVolume.OpenFile("/test.bin");
        Assert.True(roFile.IsSuccess);
        try
        {
            Assert.Equal(FatFileError.ReadOnly, roFile.Value!.Preallocate(4096));
        }
        finally
        {
            roFile.Value!.Close();
        }

        FatVolume.Unmount();
    }

    [Fact]
    public void SetLengthAndVolumeSpaceHelpersWorkAcrossGrowAndTruncate()
    {
        using var device = new MemoryBlockDevice(16384, "setlength-fat16");
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "WINFSPT", new FatFormatSettings(FatFormatType.Fat16, 16384)));

        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 4)));
        Assert.Equal("WINFSPT", FatVolume.VolumeLabel);
        Assert.True(FatVolume.TotalSpaceBytes > 0);
        long initialFree = FatVolume.FreeSpaceBytes;
        Assert.Equal(FatVolume.TotalSpaceBytes, initialFree);

        FatResult<FatFile> created = FatVolume.CreateAndOpenFile("/resize.bin");
        Assert.True(created.IsSuccess);
        FatFile file = created.Value!;

        byte[] header = [1, 2, 3, 4, 5, 6, 7, 8];
        Assert.True(file.Write(header, 0, 0, header.Length).IsSuccess);
        Assert.Equal(FatFileError.NoError, file.SetLength(10000));
        Assert.Equal(10000, file.Length);
        Assert.True(FatVolume.FreeSpaceBytes < initialFree);

        // Extended bytes must be zero-filled.
        byte[] verify = new byte[10000];
        Assert.True(file.Read(verify, 0, 0, verify.Length).IsSuccess);
        Assert.Equal(header, verify[..8]);
        Assert.All(verify[8..], b => Assert.Equal((byte)0, b));

        // Truncate back down to 4 bytes, then to 0 bytes (reclaiming all clusters).
        Assert.Equal(FatFileError.NoError, file.SetLength(4));
        Assert.Equal(4, file.Length);
        Assert.Equal(FatFileError.NoError, file.SetLength(0));
        Assert.Equal(0, file.Length);

        FatVolume.Flush();
        file.Close();
        Assert.Equal(initialFree, FatVolume.FreeSpaceBytes);
        FatVolume.Unmount();
    }

    [Fact]
    public void CacheDefaultsAreAtLeast128MbAndRedirectUnusedSectorBudgetToClusters()
    {
        Assert.True(FatMountSettings.DefaultCacheMegabytes >= 128);
        Assert.True(FatMountSettings.DefaultWriteQueueSize >= 4096);

        // A 40 MiB FAT32 volume has < 1 MiB of non-cluster sectors (BPB + FAT1 + FAT2);
        // requesting 32 MiB cache should give the unused portion of the 1/16th sector share to ClusterCache.
        using var device = new MemoryBlockDevice(81920, "cache-split.img");
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "CSPLIT", new FatFormatSettings(FatFormatType.Fat32, 81920)));

        List<string> infoLogs = [];
        FatTrace.MinimumLevel = FatTraceLevel.Info;
        FatTrace.Sink = (_, msg) => infoLogs.Add(msg);
        try
        {
            Assert.Equal(
                FatContractErrorCode.NoError,
                FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 32)));
            FatVolume.Unmount();
        }
        finally
        {
            FatTrace.Sink = null;
        }

        string clusterLog = Assert.Single(infoLogs, static l => l.Contains("BlockCache (Cluster):", StringComparison.Ordinal));
        const string marker = "suggested = ";
        int start = clusterLog.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        int end = clusterLog.IndexOf(" K", start, StringComparison.Ordinal);
        int suggestedClusterKb = int.Parse(clusterLog[start..end], System.Globalization.CultureInfo.InvariantCulture);

        // Old 15/16 split gave 30720 K; redirecting unused sector budget gives > 31500 K.
        Assert.True(
            suggestedClusterKb > 31500,
            $"Expected ClusterCache suggested budget > 31500 K when non-cluster region is small, got {suggestedClusterKb} K ({clusterLog}).");
    }

    [Fact]
    public void CacheSummaryReportsOccupancyFileAttributionDirtyStateAndRuns()
    {
        using var device = new MemoryBlockDevice(70000, "summary.img");
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "SUMTEST", new FatFormatSettings(FatFormatType.Fat32, 70000)));

        Assert.Equal(
            FatContractErrorCode.NoError,
            FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 16, WriteQueueSize: 4096)));

        FatFile? openFile = null;
        try
        {
            // Write and close one file (lands in FileCache) and keep another file open.
            FatResult<FatFile> closedCreated = FatVolume.CreateAndOpenFile("/notes.txt");
            Assert.True(closedCreated.IsSuccess);
            FatFile closedFile = closedCreated.Value!;
            byte[] smallData = BuildPattern(12 * 1024);
            Assert.True(closedFile.Write(smallData, 0, 0, smallData.Length).IsSuccess);
            closedFile.Close();

            FatResult<FatFile> openCreated = FatVolume.CreateAndOpenFile("/movie.bin");
            Assert.True(openCreated.IsSuccess);
            openFile = openCreated.Value!;
            byte[] bigData = BuildPattern(256 * 1024);
            Assert.Equal(FatFileError.NoError, openFile.Preallocate(bigData.Length));
            Assert.True(openFile.Write(bigData, 0, 0, bigData.Length).IsSuccess);

            // Quick summary should not emit method traces when excluded.
            int traceCalls = 0;
            FatMethodTrace.Sink = (_, _) => Interlocked.Increment(ref traceCalls);
            FatCacheSummary quickBeforeFlush;
            try
            {
                quickBeforeFlush = FatVolume.GetCacheSummary(includeDetails: false);
            }
            finally
            {
                FatMethodTrace.Sink = null;
            }

            Assert.Equal(0, traceCalls);
            Assert.True(quickBeforeFlush.ClusterCache.OccupiedSlots >= 67);
            Assert.True(quickBeforeFlush.ClusterCache.TotalDirtySlots > 0);
            Assert.Equal(1, quickBeforeFlush.OpenObjectCount);
            Assert.Equal(1, quickBeforeFlush.FileCacheCount);
            Assert.Empty(quickBeforeFlush.CachedFiles);

            FatCacheSummary detailedBeforeFlush = FatVolume.GetCacheSummary(includeDetails: true);
            Assert.Contains(detailedBeforeFlush.SectorRegions, static r => string.Equals(r.Name, "FAT #1", StringComparison.Ordinal));
            CachedFileSummary movieEntry = Assert.Single(
                detailedBeforeFlush.CachedFiles,
                static f => string.Equals(f.Path, "/movie.bin", StringComparison.OrdinalIgnoreCase));
            Assert.True(movieEntry.IsOpen);
            Assert.False(movieEntry.IsDirectory);
            Assert.Equal(bigData.Length, movieEntry.FileSizeBytes);
            Assert.Equal(movieEntry.TotalClusters, movieEntry.CachedClusters);
            Assert.True(movieEntry.DirtyClusters > 0);

            CachedFileSummary notesEntry = Assert.Single(
                detailedBeforeFlush.CachedFiles,
                static f => string.Equals(f.Path, "/notes.txt", StringComparison.OrdinalIgnoreCase));
            Assert.False(notesEntry.IsOpen);
            Assert.Equal(smallData.Length, notesEntry.FileSizeBytes);
            Assert.Equal(notesEntry.TotalClusters, notesEntry.CachedClusters);
            Assert.True(detailedBeforeFlush.TotalClusterRuns >= 1);
            Assert.NotEmpty(detailedBeforeFlush.TopClusterRuns);

            // After flush, dirty counts and write queue drop to zero while clusters remain warm in cache.
            FatVolume.Flush();
            FatCacheSummary detailedAfterFlush = FatVolume.GetCacheSummary(includeDetails: true);
            Assert.Equal(0, detailedAfterFlush.SectorCache.TotalDirtySlots);
            Assert.Equal(0, detailedAfterFlush.ClusterCache.TotalDirtySlots);
            Assert.Equal(0, detailedAfterFlush.WriteQueueCount);
            Assert.Equal(detailedBeforeFlush.ClusterCache.OccupiedSlots, detailedAfterFlush.ClusterCache.OccupiedSlots);
        }
        finally
        {
            openFile?.Close();
            FatVolume.Unmount();
        }
    }

    private static long MeasureWriteOps(byte[] payload, int writeQueueSize)
    {
        using var device = new MemoryBlockDevice(70000, $"bench-q{writeQueueSize}");
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "BENCH", new FatFormatSettings(FatFormatType.Fat32, 70000)));

        Assert.Equal(
            FatContractErrorCode.NoError,
            FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 16, WriteQueueSize: writeQueueSize)));

        FatResult<FatFile> created = FatVolume.CreateAndOpenFile("/data.bin");
        Assert.True(created.IsSuccess);
        FatFile file = created.Value!;
        Assert.Equal(FatFileError.NoError, file.Preallocate(payload.Length));
        Assert.True(file.Write(payload, 0, 0, payload.Length).IsSuccess);
        file.Close();

        // Force flush before reading unmount stats by capturing unmount info trace or reading stats after writing.
        // Calling Unmount flushes remaining dirty blocks; capture stats right before via FatTrace or separate device counter.
        // We can count writes directly via a counting wrapper or verify during a flush!
        long writes = 0;
        FatTrace.MinimumLevel = FatTraceLevel.Info;
        FatTrace.Sink = (_, msg) =>
        {
            const string marker = "writes=";
            int idx = msg.IndexOf(marker, StringComparison.Ordinal);
            if (idx >= 0 && msg.Contains("Unmount stats", StringComparison.Ordinal))
            {
                int start = idx + marker.Length;
                int end = msg.IndexOf(' ', start);
                writes = long.Parse(msg[start..end], System.Globalization.CultureInfo.InvariantCulture);
            }
        };

        FatVolume.Unmount();
        FatTrace.Sink = null;
        return writes;
    }

    private static byte[] BuildPattern(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(((i * 73) ^ (i >> 8)) & 0xFF);
        }

        return data;
    }
}

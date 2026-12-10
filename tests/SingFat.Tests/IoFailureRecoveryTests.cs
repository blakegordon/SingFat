
using SingFat.Device;
using SingFat.Files;
using SingFat.Volume;
using SingFat.Device.Models;
using SingFat.Files.Models;
using SingFat.Volume.Models;

namespace SingFat.Tests;

public sealed class IoFailureRecoveryTests : IDisposable
{
    public void Dispose()
    {
        if (FatVolume.IsMounted)
        {
            FatVolume.Unmount();
        }
    }

    [Fact]
    public void FailedReadRollsBackReadPendingSlotAndAllowsRetryAndCleanUnmount()
    {
        using var inner = new MemoryBlockDevice(70000, "read-fail-fat32");
        using var device = new FaultInjectingBlockDevice(inner);
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "READERR", new FatFormatSettings(FatFormatType.Fat32, 70000)));

        byte[] payload = BuildPattern(64 * 1024);

        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 4)));
        try
        {
            FatResult<FatFile> created = FatVolume.CreateAndOpenFile("/clip.bin");
            Assert.True(created.IsSuccess);
            try
            {
                FatIoResult written = created.Value!.Write(payload, 0, 0, payload.Length);
                Assert.True(written.IsSuccess);
                Assert.Equal(payload.Length, written.BytesTransferred);
            }
            finally
            {
                created.Value!.Close();
            }
        }
        finally
        {
            FatVolume.Unmount();
        }

        // Remount read-only so cluster cache is cold.
        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(ReadOnly: true, CacheMegabytes: 4)));
        try
        {
            FatResult<FatFile> opened = FatVolume.OpenFile("/clip.bin");
            Assert.True(opened.IsSuccess);
            FatFile file = opened.Value!;
            try
            {
                byte[] buffer = new byte[payload.Length];

                // Inject disk read failure (simulating post-hibernate USB disconnect).
                device.FailReads = true;
                _ = Assert.Throws<IOException>(() => file.Read(buffer, 0, 0, 4096));

                // Slot must have rolled back from ReadPending -> Unused, not stayed wedged.
                FatCacheSummary afterFail = FatVolume.GetCacheSummary();
                Assert.Equal(0, afterFail.ClusterCache.ReadPendingSlots);
                Assert.Equal(0, afterFail.SectorCache.ReadPendingSlots);

                // Once device recovers, the exact same read succeeds cleanly.
                device.FailReads = false;
                FatIoResult read = file.Read(buffer, 0, 0, buffer.Length);
                Assert.True(read.IsSuccess);
                Assert.Equal(payload.Length, read.BytesTransferred);
                Assert.Equal(payload, buffer);
            }
            finally
            {
                device.FailReads = false;
                file.Close();
            }
        }
        finally
        {
            device.FailReads = false;
            FatVolume.Unmount();
        }
    }

    [Fact]
    public async Task FailedReadWakesConcurrentWaiterWithoutDeadlock()
    {
        using var inner = new MemoryBlockDevice(70000, "read-waiter-fat32");
        using var device = new FaultInjectingBlockDevice(inner);
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "WAITER", new FatFormatSettings(FatFormatType.Fat32, 70000)));

        byte[] payload = BuildPattern(16 * 1024);

        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 4)));
        try
        {
            FatResult<FatFile> created = FatVolume.CreateAndOpenFile("/shared.bin");
            Assert.True(created.IsSuccess);
            try
            {
                Assert.True(created.Value!.Write(payload, 0, 0, payload.Length).IsSuccess);
            }
            finally
            {
                created.Value!.Close();
            }
        }
        finally
        {
            FatVolume.Unmount();
        }

        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(ReadOnly: true, CacheMegabytes: 4)));
        try
        {
            FatResult<FatFile> opened1 = FatVolume.OpenFile("/shared.bin");
            FatResult<FatFile> opened2 = FatVolume.OpenFile("/shared.bin");
            Assert.True(opened1.IsSuccess);
            Assert.True(opened2.IsSuccess);

            using var firstReadInProgress = new ManualResetEventSlim(false);
            using var releaseFirstRead = new ManualResetEventSlim(false);
            int readAttempts = 0;

            device.OnBeforeRead = () =>
            {
                if (Interlocked.Increment(ref readAttempts) == 1)
                {
                    firstReadInProgress.Set();
                    _ = releaseFirstRead.Wait(TimeSpan.FromSeconds(5));
                    return false; // Fail first read while Thread 2 is waiting on ReadPending.
                }

                return true; // Subsequent reads succeed.
            };

            try
            {
                byte[] buf1 = new byte[4096];
                byte[] buf2 = new byte[4096];

                Task<Exception?> reader1 = Task.Run(() =>
                {
                    try
                    {
                        _ = opened1.Value!.Read(buf1, 0, 0, buf1.Length);
                        return null;
                    }
                    catch (IOException ex)
                    {
                        return (Exception)ex;
                    }
                });

                Assert.True(firstReadInProgress.Wait(TimeSpan.FromSeconds(5)));

                // Second reader requests the same cluster while Thread 1 holds it in ReadPending.
                Task<FatIoResult> reader2 = Task.Run(() => opened2.Value!.Read(buf2, 0, 0, buf2.Length));

                // Give reader2 a moment to hit NodeBlocked / Monitor.Wait on the cache line.
                await Task.Delay(50);

                // Release reader1 so its disk read fails and rolls back + pulses the cache line.
                releaseFirstRead.Set();

                await Task.WhenAll(reader1, reader2).WaitAsync(TimeSpan.FromSeconds(5));
                Exception? reader1Error = await reader1;
                FatIoResult reader2Result = await reader2;

                _ = Assert.IsType<IOException>(reader1Error);
                Assert.True(reader2Result.IsSuccess);
                Assert.Equal(4096, reader2Result.BytesTransferred);
                Assert.Equal(payload[..4096], buf2);

                FatCacheSummary summary = FatVolume.GetCacheSummary();
                Assert.Equal(0, summary.ClusterCache.ReadPendingSlots);
            }
            finally
            {
                device.OnBeforeRead = null;
                releaseFirstRead.Set();
                opened1.Value!.Close();
                opened2.Value!.Close();
            }
        }
        finally
        {
            device.OnBeforeRead = null;
            FatVolume.Unmount();
        }
    }

    [Fact]
    public void FailedCoalescedWriteRollsBackWritePendingAndRecoversOnRetryFlush()
    {
        using var inner = new MemoryBlockDevice(70000, "write-fail-fat32");
        using var device = new FaultInjectingBlockDevice(inner);
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "WRITERR", new FatFormatSettings(FatFormatType.Fat32, 70000)));

        byte[] payload = BuildPattern(64 * 1024);

        Assert.Equal(
            FatContractErrorCode.NoError,
            FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 4, WriteQueueSize: 512)));
        try
        {
            // Keep writes failing so both background flush and explicit Flush() exercise rollback.
            device.FailWrites = true;

            FatResult<FatFile> created = FatVolume.CreateAndOpenFile("/movie.bin");
            Assert.True(created.IsSuccess);
            try
            {
                Assert.Equal(FatFileError.NoError, created.Value!.Preallocate(payload.Length));
                FatIoResult written = created.Value!.Write(payload, 0, 0, payload.Length);
                Assert.True(written.IsSuccess);
                Assert.Equal(payload.Length, written.BytesTransferred);
            }
            finally
            {
                created.Value!.Close();
            }

            _ = Assert.Throws<IOException>(FatVolume.Flush);

            // Failed batch must roll back WritePending -> Dirty with no stuck slots and no lost dirty data.
            FatCacheSummary afterFail = FatVolume.GetCacheSummary();
            Assert.Equal(0, afterFail.ClusterCache.WritePendingSlots);
            Assert.Equal(0, afterFail.SectorCache.WritePendingSlots);
            Assert.True(afterFail.ClusterCache.DirtySlots > 0);
            Assert.True(afterFail.WriteQueueCount > 0);

            // Restore disk writes and verify retry Flush persists every dirty block cleanly.
            device.FailWrites = false;
            FatVolume.Flush();

            FatCacheSummary afterRecover = FatVolume.GetCacheSummary();
            Assert.Equal(0, afterRecover.ClusterCache.TotalDirtySlots);
            Assert.Equal(0, afterRecover.SectorCache.TotalDirtySlots);
            Assert.Equal(0, afterRecover.WriteQueueCount);
        }
        finally
        {
            device.FailWrites = false;
            FatVolume.Unmount();
        }

        // Remount read-only and verify full byte-for-byte persistence.
        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(ReadOnly: true, CacheMegabytes: 4)));
        try
        {
            FatResult<FatFile> reopened = FatVolume.OpenFile("/movie.bin");
            Assert.True(reopened.IsSuccess);
            try
            {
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
        }
        finally
        {
            FatVolume.Unmount();
        }
    }

    [Fact]
    public void FailedSynchronousWritePreservesDirtySlotAndRecoversOnFlush()
    {
        using var inner = new MemoryBlockDevice(70000, "sync-fail-fat32");
        using var device = new FaultInjectingBlockDevice(inner);
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "SYNCERR", new FatFormatSettings(FatFormatType.Fat32, 70000)));

        byte[] payload = BuildPattern(8 * 1024);

        Assert.Equal(
            FatContractErrorCode.NoError,
            FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 4, WriteQueueSize: 0)));
        try
        {
            FatResult<FatFile> created = FatVolume.CreateAndOpenFile("/sync.bin");
            Assert.True(created.IsSuccess);
            FatFile file = created.Value!;
            try
            {
                Assert.Equal(FatFileError.NoError, file.Preallocate(payload.Length));

                // Inject failure during synchronous block write.
                device.FailWrites = true;
                _ = Assert.Throws<IOException>(() => file.Write(payload, 0, 0, payload.Length));

                // WritePending must be rolled back to Dirty, preserving data until Flush recovers.
                FatCacheSummary afterFail = FatVolume.GetCacheSummary();
                Assert.Equal(0, afterFail.ClusterCache.WritePendingSlots);
                Assert.Equal(0, afterFail.SectorCache.WritePendingSlots);
                Assert.True(afterFail.ClusterCache.DirtySlots > 0);

                // Recover disk writes: Flush re-enqueues unqueued dirty blocks and persists them.
                device.FailWrites = false;
                FatVolume.Flush();

                FatCacheSummary afterFlush = FatVolume.GetCacheSummary();
                Assert.Equal(0, afterFlush.ClusterCache.TotalDirtySlots);
                Assert.Equal(0, afterFlush.SectorCache.TotalDirtySlots);

                // Rewrite full payload cleanly and verify persistence.
                FatIoResult retryWrite = file.Write(payload, 0, 0, payload.Length);
                Assert.True(retryWrite.IsSuccess);
                Assert.Equal(payload.Length, retryWrite.BytesTransferred);
            }
            finally
            {
                device.FailWrites = false;
                file.Close();
            }
        }
        finally
        {
            device.FailWrites = false;
            FatVolume.Unmount();
        }

        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(ReadOnly: true, CacheMegabytes: 4)));
        try
        {
            FatResult<FatFile> reopened = FatVolume.OpenFile("/sync.bin");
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
        }
        finally
        {
            FatVolume.Unmount();
        }
    }

    private static byte[] BuildPattern(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(((i * 31) + (i >> 8) + 17) & 0xFF);
        }

        return data;
    }

    private sealed class FaultInjectingBlockDevice(IBlockDevice inner) : IBlockDevice
    {
        public volatile bool FailReads;
        public volatile bool FailWrites;
        public Func<bool>? OnBeforeRead;

        public string Name => inner.Name;

        public long StartSector => inner.StartSector;

        public long TotalSectors => inner.TotalSectors;

        public int BytesPerSector => inner.BytesPerSector;

        public DiskAttributes Attributes => inner.Attributes;

        public bool ReadSectors(long sectorId, Span<byte> destination)
        {
            Func<bool>? hook = OnBeforeRead;
            return hook is not null
                ? hook() && inner.ReadSectors(sectorId, destination)
                : !FailReads && inner.ReadSectors(sectorId, destination);
        }

        public bool WriteSectors(long sectorId, ReadOnlySpan<byte> source) =>
            !FailWrites && inner.WriteSectors(sectorId, source);

        public void Flush() => inner.Flush();

        public void Dispose()
        {
            // Inner device lifetime is owned by the test.
        }
    }
}

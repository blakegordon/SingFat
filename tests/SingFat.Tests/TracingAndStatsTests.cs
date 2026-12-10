using System.Collections.Concurrent;
using System.Text;
using SingFat.Device;
using SingFat.Diagnostics;
using SingFat.Files;
using SingFat.Volume;
using SingFat.Volume.Models;

namespace SingFat.Tests;

public sealed class TracingAndStatsTests : IDisposable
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
    public void TracingIsSilentWhenSinkIsNull()
    {
        FatTrace.Sink = null;
        FatTrace.MinimumLevel = FatTraceLevel.Debug;

        using var device = new MemoryBlockDevice(16384, "silent-disk");
        Assert.Equal(FatContractErrorCode.NoError, FatFormatter.Format(device, "SILENT", new FatFormatSettings(FatFormatType.Fat16, 16384)));
        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 2)));
        Assert.Equal(FatErrorCode.NoError, FatVolume.CreateDirectory("/quiet"));
        FatVolume.Unmount();
    }

    [Fact]
    public void FormatMountWriteAndUnmountEmitExpectedInfoAndDebugTraces()
    {
        var events = new ConcurrentQueue<(FatTraceLevel Level, string Message)>();
        FatTrace.MinimumLevel = FatTraceLevel.Debug;
        FatTrace.Sink = (level, message) => events.Enqueue((level, message));

        using var device = new MemoryBlockDevice(70000, "trace-fat32");
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "TRACE32", new FatFormatSettings(FatFormatType.Fat32, 70000)));

        Assert.Equal(
            FatContractErrorCode.NoError,
            FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 2, WriteQueueSize: 16)));

        FatResult<FatFile> created = FatVolume.CreateAndOpenFile("/trace.txt");
        Assert.True(created.IsSuccess);
        byte[] data = Encoding.UTF8.GetBytes("Singularity FAT32 tracing verification payload.");
        Assert.True(created.Value!.Write(data, 0, 0, data.Length).IsSuccess);
        created.Value!.Close();

        Assert.Equal(FatErrorCode.NoError, FatVolume.DeleteFile("/trace.txt"));
        FatVolume.Unmount();

        (FatTraceLevel Level, string Message)[] captured = [.. events];

        Assert.Contains(captured, e => e.Level == FatTraceLevel.Info && e.Message.Contains("Formatting", StringComparison.Ordinal));
        Assert.Contains(captured, e => e.Level == FatTraceLevel.Info && e.Message.Contains("Format complete", StringComparison.Ordinal));
        Assert.Contains(captured, e => e.Level == FatTraceLevel.Info && e.Message.Contains("Mounting Fat32 volume", StringComparison.Ordinal));
        Assert.Contains(captured, e => e.Level == FatTraceLevel.Info && e.Message.Contains("Unmount stats", StringComparison.Ordinal));
        Assert.Contains(captured, e => e.Level == FatTraceLevel.Info && e.Message.Contains("Unmount of 'trace-fat32' complete", StringComparison.Ordinal));

        Assert.Contains(captured, e => e.Level == FatTraceLevel.Info && e.Message.Contains("BlockCache (Sector):", StringComparison.Ordinal));
        Assert.Contains(captured, e => e.Level == FatTraceLevel.Info && e.Message.Contains("BlockCache (Cluster):", StringComparison.Ordinal));
        Assert.Contains(captured, e => e.Level == FatTraceLevel.Debug && e.Message.Contains("BlockCache (Sector): allocated", StringComparison.Ordinal));
        Assert.Contains(captured, e => e.Level == FatTraceLevel.Debug && e.Message.Contains("BlockCache (Cluster): allocated", StringComparison.Ordinal));
        Assert.Contains(captured, e => e.Level == FatTraceLevel.Debug && e.Message.Contains("Fat32:", StringComparison.Ordinal));
        Assert.Contains(captured, e => e.Level == FatTraceLevel.Debug && e.Message.Contains("BlockWriter:", StringComparison.Ordinal));
    }

    [Fact]
    public void TraceLevelFilteringRespectsMinimumLevel()
    {
        var events = new ConcurrentQueue<(FatTraceLevel Level, string Message)>();
        FatTrace.Sink = (level, message) => events.Enqueue((level, message));

        using var device = new MemoryBlockDevice(2880, "filter-fat12");

        FatTrace.MinimumLevel = FatTraceLevel.None;
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "FILTER", new FatFormatSettings(FatFormatType.Fat12, 2880)));
        Assert.Empty(events);

        FatTrace.MinimumLevel = FatTraceLevel.Info;
        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 2, WriteQueueSize: 0)));
        Assert.Equal(FatErrorCode.NoError, FatVolume.CreateDirectory("/info-only"));
        FatVolume.Unmount();

        (FatTraceLevel Level, string Message)[] infoEvents = [.. events];
        Assert.NotEmpty(infoEvents);
        Assert.DoesNotContain(infoEvents, e => e.Level == FatTraceLevel.Debug);
        Assert.Contains(infoEvents, e => e.Level == FatTraceLevel.Info);

        events.Clear();
        FatTrace.MinimumLevel = FatTraceLevel.Error;
        using var invalidDevice = new MemoryBlockDevice(2880, "unformatted");
        Assert.Equal(FatContractErrorCode.BadBpb, FatVolume.Mount(invalidDevice, new FatMountSettings(CacheMegabytes: 2)));

        (FatTraceLevel Level, string Message)[] errorEvents = [.. events];
        Assert.NotEmpty(errorEvents);
        Assert.All(errorEvents, e => Assert.Equal(FatTraceLevel.Error, e.Level));
    }

    [Theory]
    [InlineData(FatFormatType.Fat12, 2880)]
    [InlineData(FatFormatType.Fat16, 16384)]
    [InlineData(FatFormatType.Fat32, 70000)]
    public void VolumeStatisticsTrackBlockCacheAndDiskIo(FatFormatType formatType, long totalSectors)
    {
        using var device = new MemoryBlockDevice(totalSectors, $"stats-{formatType}");
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "STATS", new FatFormatSettings(formatType, totalSectors)));

        Assert.Equal(
            FatContractErrorCode.NoError,
            FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 2, WriteQueueSize: 0)));

        byte[] payload = new byte[4096];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i & 0xFF);
        }

        FatResult<FatFile> created = FatVolume.CreateAndOpenFile("/metrics.bin");
        Assert.True(created.IsSuccess);
        Assert.True(created.Value!.Write(payload, 0, 0, payload.Length).IsSuccess);

        // Read back twice to ensure cache hits accumulate.
        byte[] readBack = new byte[payload.Length];
        Assert.True(created.Value!.Read(readBack, 0, 0, readBack.Length).IsSuccess);
        Assert.True(created.Value!.Read(readBack, 0, 0, readBack.Length).IsSuccess);
        created.Value!.Close();

        FatVolumeStatistics stats = FatVolume.GetStatistics();
        Assert.True(stats.ReadOperations > 0);
        Assert.True(stats.SectorsRead > 0);
        Assert.True(stats.WriteOperations > 0);
        Assert.True(stats.SectorsWritten > 0);
        Assert.True(stats.SectorCache.Hits + stats.SectorCache.Misses > 0);
        Assert.True(stats.ClusterCache.Hits > 0);

        FatVolume.Unmount();
        Assert.Throws<InvalidOperationException>(() => FatVolume.GetStatistics());
    }
}

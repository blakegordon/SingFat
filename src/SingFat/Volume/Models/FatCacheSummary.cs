
using SingFat.Cache;
using SingFat.OnDisk;

namespace SingFat.Volume.Models;

public readonly record struct BlockCacheSnapshot(
    string CacheName,
    int Stride,
    int Associativity,
    int BytesPerBlock,
    int UnusedSlots,
    int CleanSlots,
    int CleanBorrowedSlots,
    int DirtySlots,
    int DirtyBorrowedSlots,
    int ReadPendingSlots,
    int WritePendingSlots,
    BlockCacheStatistics Statistics)
{
    public int TotalSlots => Stride * Associativity;

    public int OccupiedSlots => TotalSlots - UnusedSlots;

    public int TotalDirtySlots => DirtySlots + DirtyBorrowedSlots + WritePendingSlots;

    public long CapacityBytes => (long)TotalSlots * BytesPerBlock;

    public long OccupiedBytes => (long)OccupiedSlots * BytesPerBlock;

    public long DirtyBytes => (long)TotalDirtySlots * BytesPerBlock;
}

public readonly record struct CachedRegionSummary(
    string Name,
    int CachedBlocks,
    int DirtyBlocks,
    long CachedBytes,
    long DirtyBytes);

public readonly record struct CachedFileSummary(
    string Path,
    bool IsDirectory,
    bool IsOpen,
    int CachedClusters,
    int DirtyClusters,
    int TotalClusters,
    long FileSizeBytes,
    long CachedBytes,
    long DirtyBytes);

public readonly record struct CachedBlockRun(
    uint StartBlockId,
    ulong StartSectorId,
    int BlockCount,
    int DirtyBlockCount,
    long TotalBytes);

public sealed record FatCacheSummary(
    string VolumeName,
    FatVersion Version,
    bool IsReadOnly,
    long TotalSpaceBytes,
    long FreeSpaceBytes,
    BlockCacheSnapshot SectorCache,
    BlockCacheSnapshot ClusterCache,
    FatVolumeStatistics Statistics,
    int WriteQueueCount,
    int WriteQueueCapacity,
    int DirectoryCacheCount,
    int DirectoryCacheCapacity,
    int FileCacheCount,
    int FileCacheCapacity,
    int OpenObjectCount,
    IReadOnlyList<CachedRegionSummary> SectorRegions,
    IReadOnlyList<CachedFileSummary> CachedFiles,
    IReadOnlyList<CachedBlockRun> TopClusterRuns,
    int TotalClusterRuns,
    int UnmappedClusters);

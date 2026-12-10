// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/FatVolume.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using SingFat.Allocation;
using SingFat.Cache;
using SingFat.Device;
using SingFat.Diagnostics;
using SingFat.Directories;
using SingFat.Files;
using SingFat.OnDisk;
using SingFat.Device.Models;
using SingFat.Files.Models;
using SingFat.Volume.Models;

namespace SingFat.Volume;

/// <summary>
/// Port of Singularity's static <c>FatVolume</c> lifecycle manager (<c>FatVolume.sg</c>).
/// </summary>
public static class FatVolume
{
    private static string? diskName;
    private static Disk? theDisk;
    private static BlockWriter? theBlockWriter;
    private static BpbSummary? theBpbSummary;

    public static bool IsMounted => theBpbSummary is not null;

    public static bool IsReadOnly { get; private set; }

    public static FatVersion FatVersion => BpbSummary.Version;

    public static FatVolumeInfo Info
    {
        get
        {
            BpbSummary bpb = BpbSummary;
            return new FatVolumeInfo(
                diskName ?? string.Empty,
                bpb.Version,
                IsReadOnly,
                (int)bpb.BytesPerSector,
                (int)bpb.SectorsPerCluster,
                (int)bpb.BytesPerCluster,
                bpb.ClusterCount,
                bpb.TotalSectors,
                (int)bpb.NumberOfFats,
                bpb.SectorsPerFat,
                bpb.FirstFatSector,
                (long)bpb.FirstClusterSector,
                bpb.RootCluster,
                (int)bpb.RootEntryCount,
                bpb.RootDirectorySectors);
        }
    }

    internal static Fat Fat
    {
        get => field ?? throw new InvalidOperationException("No FAT volume is mounted.");
        private set;
    }

    internal static BlockCache NonClusterCache
    {
        get => field ?? throw new InvalidOperationException("No FAT volume is mounted.");
        private set;
    }

    internal static BlockCache ClusterCache
    {
        get => field ?? throw new InvalidOperationException("No FAT volume is mounted.");
        private set;
    }

    internal static BpbSummary BpbSummary =>
        theBpbSummary ?? throw new InvalidOperationException("No FAT volume is mounted.");

    internal static DirectoryCache DirectoryCache
    {
        get => field ?? throw new InvalidOperationException("No FAT volume is mounted.");
        private set;
    }

    internal static FileCache FileCache
    {
        get => field ?? throw new InvalidOperationException("No FAT volume is mounted.");
        private set;
    }

    public static string VolumeLabel => BpbSummary.VolumeLabel;

    /// <summary>Volume serial number (BS_VolID) from the boot sector.</summary>
    public static uint VolumeSerialNumber => BpbSummary.VolumeId;

    public static long TotalSpaceBytes => (long)BpbSummary.ClusterCount * BpbSummary.BytesPerCluster;

    public static long FreeSpaceBytes
    {
        get
        {
            EnsureMounted();
            return Math.Max(0, Fat.FreeClusters) * BpbSummary.BytesPerCluster;
        }
    }

    public static void Flush()
    {
        EnsureMounted();
        if (!IsReadOnly)
        {
            NonClusterCache.RequeueUnqueuedDirtyBlocks();
            ClusterCache.RequeueUnqueuedDirtyBlocks();
            _ = theBlockWriter!.FlushQueue();
            theDisk!.Flush();
        }
    }

    public static FatVolumeStatistics GetStatistics()
    {
        EnsureMounted();
        return new FatVolumeStatistics(
            NonClusterCache.GetStatistics(),
            ClusterCache.GetStatistics(),
            theDisk!.ReadOperations,
            theDisk.WriteOperations,
            theDisk.SectorsRead,
            theDisk.SectorsWritten);
    }

    [ExcludeFromMethodTrace]
    public static FatCacheSummary GetCacheSummary(bool includeDetails = false)
    {
        if (!IsMounted)
        {
            throw new InvalidOperationException("No FAT volume is mounted.");
        }

        BpbSummary bpb = BpbSummary;
        Disk disk = theDisk!;
        BlockWriter writer = theBlockWriter!;

        List<BlockCache.OccupiedBlockInfo>? sectorBlocks = includeDetails ? [] : null;
        List<BlockCache.OccupiedBlockInfo>? clusterBlocks = includeDetails ? [] : null;

        BlockCacheSnapshot sectorSnapshot = NonClusterCache.GetSnapshot(sectorBlocks);
        BlockCacheSnapshot clusterSnapshot = ClusterCache.GetSnapshot(clusterBlocks);

        var stats = new FatVolumeStatistics(
            sectorSnapshot.Statistics,
            clusterSnapshot.Statistics,
            disk.ReadOperations,
            disk.WriteOperations,
            disk.SectorsRead,
            disk.SectorsWritten);

        int dirCacheCount = DirectoryCache.GetCount();
        int fileCacheCount = FileCache.GetCount();
        int writeQueueCount = writer.QueuedCount;
        long totalSpace = (long)bpb.ClusterCount * bpb.BytesPerCluster;
        long freeSpace = Math.Max(0, Fat.FreeClusters) * bpb.BytesPerCluster;

        if (!includeDetails)
        {
            return new FatCacheSummary(
                diskName ?? string.Empty,
                bpb.Version,
                IsReadOnly,
                totalSpace,
                freeSpace,
                sectorSnapshot,
                clusterSnapshot,
                stats,
                writeQueueCount,
                writer.QueueCapacity,
                dirCacheCount,
                DirectoryCache.Capacity,
                fileCacheCount,
                FileCache.Capacity,
                FatDirectory.CountOpenObjects(),
                [],
                [],
                [],
                0,
                0);
        }

        List<CachedRegionSummary> sectorRegions = BuildSectorRegions(sectorBlocks!, bpb);
        List<CachedBlockRun> topRuns = BuildTopClusterRuns(clusterBlocks!, bpb.BytesPerCluster, 15, out int totalRuns);
        List<CachedFileSummary> cachedFiles = BuildCachedFiles(
            clusterBlocks!,
            bpb.BytesPerCluster,
            out int openObjectCount,
            out int unmappedClusters);

        return new FatCacheSummary(
            diskName ?? string.Empty,
            bpb.Version,
            IsReadOnly,
            totalSpace,
            freeSpace,
            sectorSnapshot,
            clusterSnapshot,
            stats,
            writeQueueCount,
            writer.QueueCapacity,
            dirCacheCount,
            DirectoryCache.Capacity,
            fileCacheCount,
            FileCache.Capacity,
            openObjectCount,
            sectorRegions,
            cachedFiles,
            topRuns,
            totalRuns,
            unmappedClusters);
    }

    [ExcludeFromMethodTrace]
    private static List<CachedRegionSummary> BuildSectorRegions(
        List<BlockCache.OccupiedBlockInfo> sectorBlocks,
        BpbSummary bpb)
    {
        Dictionary<string, (int Count, int Dirty)> counts = [with(StringComparer.Ordinal)];
        ulong fatStart = bpb.FirstFatSector;
        ulong fatTotalSectors = bpb.NumberOfFats * (ulong)bpb.SectorsPerFat;
        ulong fatEnd = fatStart + fatTotalSectors;

        foreach (BlockCache.OccupiedBlockInfo block in sectorBlocks)
        {
            string regionName;
            if (block.SectorId < fatStart)
            {
                regionName = "Boot / Reserved";
            }
            else if (block.SectorId < fatEnd && bpb.SectorsPerFat > 0)
            {
                int fatIndex = (int)((block.SectorId - fatStart) / bpb.SectorsPerFat);
                regionName = $"FAT #{fatIndex + 1}";
            }
            else
            {
                regionName = "Root Directory";
            }

            (int count, int dirty) = counts.TryGetValue(regionName, out (int Count, int Dirty) existing)
                ? existing
                : (0, 0);
            counts[regionName] = (count + 1, dirty + (block.IsDirty ? 1 : 0));
        }

        List<CachedRegionSummary> result = [];
        foreach ((string name, (int count, int dirty)) in counts)
        {
            result.Add(new CachedRegionSummary(
                name,
                count,
                dirty,
                count * bpb.BytesPerSector,
                dirty * bpb.BytesPerSector));
        }

        result.Sort(static (a, b) =>
        {
            int cmp = b.CachedBlocks.CompareTo(a.CachedBlocks);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Name, b.Name);
        });

        return result;
    }

    [ExcludeFromMethodTrace]
    private static List<CachedBlockRun> BuildTopClusterRuns(
        List<BlockCache.OccupiedBlockInfo> clusterBlocks,
        uint bytesPerCluster,
        int maxRuns,
        out int totalRuns)
    {
        if (clusterBlocks.Count == 0)
        {
            totalRuns = 0;
            return [];
        }

        clusterBlocks.Sort(static (a, b) => a.BlockId.CompareTo(b.BlockId));

        List<CachedBlockRun> runs = [];
        uint startBlock = clusterBlocks[0].BlockId;
        ulong startSector = clusterBlocks[0].SectorId;
        uint prevBlock = startBlock;
        int count = 1;
        int dirty = clusterBlocks[0].IsDirty ? 1 : 0;

        for (int i = 1; i < clusterBlocks.Count; i++)
        {
            BlockCache.OccupiedBlockInfo current = clusterBlocks[i];
            if (current.BlockId == prevBlock + 1)
            {
                prevBlock = current.BlockId;
                count++;
                if (current.IsDirty)
                {
                    dirty++;
                }
            }
            else
            {
                runs.Add(new CachedBlockRun(startBlock, startSector, count, dirty, count * bytesPerCluster));
                startBlock = current.BlockId;
                startSector = current.SectorId;
                prevBlock = startBlock;
                count = 1;
                dirty = current.IsDirty ? 1 : 0;
            }
        }

        runs.Add(new CachedBlockRun(startBlock, startSector, count, dirty, count * bytesPerCluster));
        totalRuns = runs.Count;

        runs.Sort(static (a, b) =>
        {
            int cmp = b.BlockCount.CompareTo(a.BlockCount);
            return cmp != 0 ? cmp : a.StartBlockId.CompareTo(b.StartBlockId);
        });

        return runs.Count <= maxRuns ? runs : runs.GetRange(0, maxRuns);
    }

    [ExcludeFromMethodTrace]
    private static List<CachedFileSummary> BuildCachedFiles(
        List<BlockCache.OccupiedBlockInfo> clusterBlocks,
        uint bytesPerCluster,
        out int openObjectCount,
        out int unmappedClusters)
    {
        Dictionary<uint, bool> clusterMap = [];
        foreach (BlockCache.OccupiedBlockInfo block in clusterBlocks)
        {
            clusterMap[block.BlockId] = block.IsDirty;
        }

        HashSet<FsObject> openSet = [with(ReferenceEqualityComparer.Instance)];
        List<FsObject> allKnown = [];
        FatDirectory.CollectKnownObjects(openSet, allKnown);
        openObjectCount = openSet.Count;

        HashSet<uint> attributed = [];
        List<CachedFileSummary> summaries = [];
        List<int> clusterIds = [];

        foreach (FsObject obj in allKnown)
        {
            clusterIds.Clear();
            bool isDir;
            long fileSize;

            if (obj is FatFile file)
            {
                isDir = false;
                file.CopyClusterIds(clusterIds);
                fileSize = file.Length;
            }
            else if (obj is FatDirectory dir)
            {
                isDir = true;
                dir.CopyClusterIds(clusterIds);
                fileSize = clusterIds.Count * bytesPerCluster;
            }
            else
            {
                continue;
            }

            int cachedCount = 0;
            int dirtyCount = 0;
            foreach (int clusterId in clusterIds)
            {
                if (clusterId >= 0 && clusterMap.TryGetValue((uint)clusterId, out bool isDirty))
                {
                    cachedCount++;
                    if (isDirty)
                    {
                        dirtyCount++;
                    }

                    _ = attributed.Add((uint)clusterId);
                }
            }

            if (cachedCount > 0)
            {
                summaries.Add(new CachedFileSummary(
                    obj.GetDisplayPath(),
                    isDir,
                    openSet.Contains(obj),
                    cachedCount,
                    dirtyCount,
                    clusterIds.Count,
                    fileSize,
                    cachedCount * bytesPerCluster,
                    dirtyCount * bytesPerCluster));
            }
        }

        unmappedClusters = Math.Max(0, clusterMap.Count - attributed.Count);

        summaries.Sort(static (a, b) =>
        {
            int cmp = b.CachedBytes.CompareTo(a.CachedBytes);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
        });

        return summaries;
    }

    private static BpbSummary? CreateBpbSummary(string name, ReadOnlySpan<byte> sector0)
    {
        try
        {
            return new BpbSummary(sector0);
        }
        catch (BpbException be)
        {
            FatTrace.Log(FatTraceLevel.Error, $"Found invalid BPB data on '{name}' - {be.Message}");
            return null;
        }
    }

    public static FatContractErrorCode Mount(IBlockDevice device, FatMountSettings settings = default)
    {
        ArgumentNullException.ThrowIfNull(device);

        if (IsMounted)
        {
            return FatContractErrorCode.Busy;
        }

        int cacheMb = settings.CacheMegabytes > 0 ? settings.CacheMegabytes : FatMountSettings.DefaultCacheMegabytes;
        int dirCacheSize = settings.DirectoryCacheSize > 0 ? settings.DirectoryCacheSize : FatMountSettings.DefaultDirectoryCacheSize;
        int fileCacheSize = settings.FileCacheSize > 0 ? settings.FileCacheSize : FatMountSettings.DefaultFileCacheSize;
        int writeQueueSize = Math.Clamp(settings.WriteQueueSize, 0, FatMountSettings.MaxWriteQueueSize);

        var disk = new Disk(device);
        byte[]? sector0 = disk.Read(0, 512);
        if (sector0 is null)
        {
            FatTrace.Log(FatTraceLevel.Error, $"Failed to read sector 0 of '{disk.Name}'.");
            return FatContractErrorCode.ReadFailed;
        }

        BpbSummary? summary = CreateBpbSummary(disk.Name, sector0);
        if (summary is null)
        {
            return FatContractErrorCode.BadBpb;
        }

        if (summary.TotalSectors > disk.TotalSectors)
        {
            FatTrace.Log(
                FatTraceLevel.Error,
                $"FAT claims more sectors than present on disk '{disk.Name}' ({summary.TotalSectors} > {disk.TotalSectors}).");
            return FatContractErrorCode.BadBpb;
        }

        // Port limitation: Disk/BlockWriter address the device in 512-byte units, and the BPB's sector size must
        // match the device's (otherwise every cache sector ID is multiplied by the wrong size and I/O lands at the
        // wrong offsets). Refuse rather than silently misaddress the volume.
        if (summary.BytesPerSector != Disk.BytesPerSector || device.BytesPerSector != Disk.BytesPerSector)
        {
            FatTrace.Log(
                FatTraceLevel.Error,
                $"Unsupported sector size on '{disk.Name}' (BPB {summary.BytesPerSector} B, device {device.BytesPerSector} B; only {Disk.BytesPerSector} B is supported).");
            return FatContractErrorCode.BadBpb;
        }

        theBpbSummary = summary;
        theDisk = disk;
        diskName = disk.Name;
        IsReadOnly = settings.ReadOnly || (disk.DiskAttributes & DiskAttributes.ReadOnly) == DiskAttributes.ReadOnly;

        var newWriter = new BlockWriter(disk, (uint)writeQueueSize, !IsReadOnly);
        theBlockWriter = newWriter;
        try
        {
            BuildCachesAndFat(summary, disk, newWriter, cacheMb, dirCacheSize, fileCacheSize, writeQueueSize);
        }
        catch
        {
            // Port addition: a failed mount (e.g. I/O error while scanning the FAT) used to leave IsMounted == true
            // with a half-built volume and a live writer thread. Tear everything down before rethrowing.
            ResetMountedState();
            newWriter.Shutdown();
            newWriter.Dispose();
            throw;
        }

        return FatContractErrorCode.NoError;
    }

    private static void ResetMountedState()
    {
        theBlockWriter = null;
        theDisk = null;
        NonClusterCache = null!;
        ClusterCache = null!;
        Fat = null!;
        theBpbSummary = null;
        FileCache = null!;
        DirectoryCache = null!;
        diskName = null;
        IsReadOnly = false;
    }

    private static void BuildCachesAndFat(
        BpbSummary summary,
        Disk disk,
        BlockWriter writer,
        int cacheMb,
        int dirCacheSize,
        int fileCacheSize,
        int writeQueueSize)
    {
        uint clampedCacheMb = (uint)Math.Min(cacheMb, FatMountSettings.MaxCacheMegabytes);
        uint totalCacheKb = clampedCacheMb * 1024;
        ulong nonClusterKb64 = ((summary.FirstClusterSector * summary.BytesPerSector) + 1023UL) / 1024UL;
        uint sectorCacheKb = Math.Max(1u, (uint)Math.Min(totalCacheKb / 16, nonClusterKb64));

        NonClusterCache = new BlockCache(
            "Sector",
            new BlockCacheConfiguration(
                0,
                summary.BytesPerSector,
                1,
                (uint)summary.FirstClusterSector,
                sectorCacheKb),
            disk,
            writer);

        uint clusterCacheKb = totalCacheKb - sectorCacheKb;
        uint clusterZeroOffset = 2 * summary.SectorsPerCluster;

        ClusterCache = new BlockCache(
            "Cluster",
            new BlockCacheConfiguration(
                unchecked(summary.FirstClusterSector - clusterZeroOffset),
                summary.BytesPerSector,
                summary.SectorsPerCluster,
                summary.ClusterCount + 2,
                clusterCacheKb),
            disk,
            writer);

        if (FatTrace.IsEnabled(FatTraceLevel.Info))
        {
            FatTrace.Log(
                FatTraceLevel.Info,
                $"Mounting {summary.Version} volume '{disk.Name}' (readOnly={IsReadOnly}, sectorBytes={summary.BytesPerSector}, sectorsPerCluster={summary.SectorsPerCluster}, clusters={summary.ClusterCount}, writeQueue={writeQueueSize}).");
        }

        Fat = summary.Version switch
        {
            FatVersion.Fat12 => new Fat12(NonClusterCache, summary),
            FatVersion.Fat16 => new Fat16(NonClusterCache, summary),
            FatVersion.Fat32 => new Fat32(NonClusterCache, summary),
            _ => throw new InvalidOperationException($"Unsupported FAT version: {summary.Version}."),
        };

        uint clampedDirCache = (uint)Math.Min(dirCacheSize, FatMountSettings.MaxDirectoryCacheSize);
        DirectoryCache = new DirectoryCache(clampedDirCache);

        uint clampedFileCache = (uint)Math.Min(fileCacheSize, FatMountSettings.MaxFileCacheSize);
        FileCache = new FileCache(clampedFileCache);

        if (FatTrace.IsEnabled(FatTraceLevel.Debug))
        {
            FatTrace.Log(FatTraceLevel.Debug, $"Directory cache size = {clampedDirCache} directories, file cache size = {clampedFileCache} files.");
        }
    }

    public static void Unmount()
    {
        if (!IsMounted)
        {
            return;
        }

        string mountedName = diskName ?? string.Empty;
        FatTrace.Log(FatTraceLevel.Info, $"Unmount of '{mountedName}' beginning.");

        BlockWriter writer = theBlockWriter!;
        try
        {
            if (!IsReadOnly)
            {
                NonClusterCache.RequeueUnqueuedDirtyBlocks();
                ClusterCache.RequeueUnqueuedDirtyBlocks();
            }

            writer.Shutdown();
            NonClusterCache.ValidateAllClean();
            ClusterCache.ValidateAllClean();

            if (FatTrace.IsEnabled(FatTraceLevel.Info))
            {
                FatVolumeStatistics stats = GetStatistics();
                FatTrace.Log(
                    FatTraceLevel.Info,
                    $"Unmount stats for '{mountedName}': reads={stats.ReadOperations} ({stats.SectorsRead} sectors), writes={stats.WriteOperations} ({stats.SectorsWritten} sectors), sectorCache(hits={stats.SectorCache.Hits}, misses={stats.SectorCache.Misses}, evictions={stats.SectorCache.Evictions}), clusterCache(hits={stats.ClusterCache.Hits}, misses={stats.ClusterCache.Misses}, evictions={stats.ClusterCache.Evictions}).");
            }
        }
        finally
        {
            FatDirectory.ResetRootDirectory();
            writer.Dispose();
            ResetMountedState();
        }

        FatTrace.Log(FatTraceLevel.Info, $"Unmount of '{mountedName}' complete.");
    }

    public static FatDirectory OpenRootDirectory()
    {
        EnsureMounted();
        return FatDirectory.OpenRootDirectory();
    }

    public static FatResult<FatDirectory> OpenDirectory(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        EnsureMounted();
        FatErrorCode error = PathOpen.GetDirectory(FatDirectory.OpenRootDirectory(), NormalizePath(path), out FatDirectory? dir);
        return new FatResult<FatDirectory>(error, dir);
    }

    public static FatResult<FatFile> OpenFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        EnsureMounted();
        FatErrorCode error = PathOpen.GetFile(FatDirectory.OpenRootDirectory(), NormalizePath(path), out FatFile? file);
        return new FatResult<FatFile>(error, file);
    }

    public static FatResult<FsObject> OpenObject(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        EnsureMounted();
        FatErrorCode error = PathOpen.GetFsObject(FatDirectory.OpenRootDirectory(), NormalizePath(path), out FsObject? obj);
        return new FatResult<FsObject>(error, obj);
    }

    public static FatErrorCode CreateDirectory(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        EnsureMounted();
        FatErrorCode error = PathOpen.GetTargetAndDirectory(
            FatDirectory.OpenRootDirectory(),
            NormalizePath(path),
            out char[]? target,
            out FatDirectory? parent);
        if (error != FatErrorCode.NoError)
        {
            return error;
        }

        try
        {
            return parent!.CreateDirectory(target!);
        }
        finally
        {
            parent!.Close();
        }
    }

    public static FatErrorCode CreateFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        EnsureMounted();
        FatErrorCode error = PathOpen.GetTargetAndDirectory(
            FatDirectory.OpenRootDirectory(),
            NormalizePath(path),
            out char[]? target,
            out FatDirectory? parent);
        if (error != FatErrorCode.NoError)
        {
            return error;
        }

        try
        {
            return parent!.CreateFile(target!);
        }
        finally
        {
            parent!.Close();
        }
    }

    public static FatResult<FatFile> CreateAndOpenFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        EnsureMounted();
        FatErrorCode error = PathOpen.GetTargetAndDirectory(
            FatDirectory.OpenRootDirectory(),
            NormalizePath(path),
            out char[]? target,
            out FatDirectory? parent);
        if (error != FatErrorCode.NoError)
        {
            return new FatResult<FatFile>(error, null);
        }

        try
        {
            FatErrorCode createError = parent!.CreateAndOpenFile(target!, out FatFile? file);
            return new FatResult<FatFile>(createError, file);
        }
        finally
        {
            parent!.Close();
        }
    }

    public static FatErrorCode DeleteFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        EnsureMounted();
        FatErrorCode error = PathOpen.GetTargetAndDirectory(
            FatDirectory.OpenRootDirectory(),
            NormalizePath(path),
            out char[]? target,
            out FatDirectory? parent);
        if (error != FatErrorCode.NoError)
        {
            return error;
        }

        try
        {
            return parent!.DeleteFile(target!);
        }
        finally
        {
            parent!.Close();
        }
    }

    public static FatErrorCode DeleteDirectory(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        EnsureMounted();
        FatErrorCode error = PathOpen.GetTargetAndDirectory(
            FatDirectory.OpenRootDirectory(),
            NormalizePath(path),
            out char[]? target,
            out FatDirectory? parent);
        if (error != FatErrorCode.NoError)
        {
            return error;
        }

        try
        {
            return parent!.DeleteDirectory(target!);
        }
        finally
        {
            parent!.Close();
        }
    }

    public static FatResult<FatFileAttributes> GetAttributes(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        EnsureMounted();
        FatResult<FsObject> opened = OpenObject(path);
        if (!opened.IsSuccess)
        {
            return new FatResult<FatFileAttributes>(opened.Error, default);
        }

        try
        {
            return new FatResult<FatFileAttributes>(FatErrorCode.NoError, opened.Value!.GetAttributes());
        }
        finally
        {
            opened.Value!.CloseInstance();
        }
    }

    private static void EnsureMounted()
    {
        if (!IsMounted)
        {
            throw new InvalidOperationException("No FAT volume is mounted.");
        }
    }

    private static char[] NormalizePath(string path) =>
        path.Replace('\\', PathUtils.Separator).ToCharArray();
}

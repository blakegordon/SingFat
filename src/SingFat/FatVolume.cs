namespace SingFat;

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

        theBpbSummary = summary;
        theDisk = disk;
        diskName = disk.Name;
        IsReadOnly = settings.ReadOnly || (disk.DiskAttributes & DiskAttributes.ReadOnly) == DiskAttributes.ReadOnly;

        theBlockWriter = new BlockWriter(disk, (uint)writeQueueSize, !IsReadOnly);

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
            theBlockWriter);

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
            theBlockWriter);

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

        return FatContractErrorCode.NoError;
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

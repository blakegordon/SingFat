namespace SingFat;

public readonly record struct FatVolumeStatistics(
    BlockCacheStatistics SectorCache,
    BlockCacheStatistics ClusterCache,
    long ReadOperations,
    long WriteOperations,
    long SectorsRead,
    long SectorsWritten);

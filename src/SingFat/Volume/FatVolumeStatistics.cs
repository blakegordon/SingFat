
using SingFat.Cache;

namespace SingFat.Volume;

public readonly record struct FatVolumeStatistics(
    BlockCacheStatistics SectorCache,
    BlockCacheStatistics ClusterCache,
    long ReadOperations,
    long WriteOperations,
    long SectorsRead,
    long SectorsWritten);

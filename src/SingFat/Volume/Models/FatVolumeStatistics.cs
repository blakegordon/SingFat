
using SingFat.Cache;

namespace SingFat.Volume.Models;

public readonly record struct FatVolumeStatistics(
    BlockCacheStatistics SectorCache,
    BlockCacheStatistics ClusterCache,
    long ReadOperations,
    long WriteOperations,
    long SectorsRead,
    long SectorsWritten);

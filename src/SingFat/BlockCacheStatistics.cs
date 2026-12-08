namespace SingFat;

public readonly record struct BlockCacheStatistics(
    long Hits,
    long NodeBlocked,
    long Misses,
    long Evictions,
    long CacheLineBlocked);

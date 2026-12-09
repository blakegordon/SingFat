namespace SingFat;

public readonly record struct FatMountSettings(
    bool ReadOnly = false,
    int CacheMegabytes = FatMountSettings.DefaultCacheMegabytes,
    int DirectoryCacheSize = FatMountSettings.DefaultDirectoryCacheSize,
    int FileCacheSize = FatMountSettings.DefaultFileCacheSize,
    int WriteQueueSize = FatMountSettings.DefaultWriteQueueSize)
{
    public const int DefaultCacheMegabytes = 128;
    public const int DefaultDirectoryCacheSize = 128;
    public const int DefaultFileCacheSize = 128;
    public const int DefaultWriteQueueSize = 4096;

    public const int MaxCacheMegabytes = 2048;
    public const int MaxDirectoryCacheSize = 4096;
    public const int MaxFileCacheSize = 4096;
    public const int MaxWriteQueueSize = 32768;
}

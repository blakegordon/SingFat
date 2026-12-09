namespace SingFat;

internal sealed class DirectoryCache(uint capacity)
{
    private readonly FsObjectCache cache = new(capacity);

    internal int Capacity => cache.Capacity;

    [ExcludeFromMethodTrace]
    internal int GetCount() => cache.GetCount();

    [ExcludeFromMethodTrace]
    internal List<FsObject> Snapshot() => cache.Snapshot();

    internal void Add(int firstCluster, FatDirectory directory) =>
        cache.Add(firstCluster, directory);

    internal FatDirectory? Get(int firstCluster) =>
        (FatDirectory?)cache.Get(firstCluster);
}

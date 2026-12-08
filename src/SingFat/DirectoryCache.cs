namespace SingFat;

internal sealed class DirectoryCache(uint capacity)
{
    private readonly FsObjectCache cache = new(capacity);

    internal void Add(int firstCluster, FatDirectory directory) =>
        cache.Add(firstCluster, directory);

    internal FatDirectory? Get(int firstCluster) =>
        (FatDirectory?)cache.Get(firstCluster);
}

using System.Diagnostics;

namespace SingFat;

internal sealed class FileCache(uint capacity)
{
    private readonly FsObjectCache cache = new(capacity);

    internal void Add(int firstCluster, FatFile file)
    {
        Debug.Assert(firstCluster != 0);
        cache.Add(firstCluster, file);
    }

    internal FatFile? Get(int firstCluster)
    {
        Debug.Assert(firstCluster != 0);
        return (FatFile?)cache.Get(firstCluster);
    }
}

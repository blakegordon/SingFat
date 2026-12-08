using System.Diagnostics;

namespace SingFat;

/// <summary>
/// Port of Singularity's reference-counted FsObject base class for files and directories.
/// </summary>
public abstract class FsObject
{
    private readonly FatDirectory? parent;
    private int refcnt;

    internal FsObject(FatDirectory parent, int shortEntryOffset)
    {
        Debug.Assert(shortEntryOffset >= 0);
        this.parent = parent;
        ShortEntryOffset = shortEntryOffset;
        refcnt = 1;
    }

    internal FsObject()
    {
        refcnt = 0;
        ShortEntryOffset = -1;
        parent = null;
    }

    internal bool HasParent => parent is not null;

    internal bool HasNoReferences => refcnt == 0;

    internal bool HasOneReference => refcnt == 1;

    internal int ShortEntryOffset { get; }

    internal abstract int FirstCluster { get; }

    public string Name => field ??= parent is not null ? new string(parent.GetName(ShortEntryOffset)) : "/";

    public string FullPathName => field ??= parent is not null
        ? parent.FullPathName == "/" ? parent.FullPathName + Name : $"{parent.FullPathName}/{Name}"
        : Name;

    public FatFileAttributes GetAttributes() =>
        parent is null
            ? new FatFileAttributes(
                DateTime.MinValue,
                DateTime.MinValue,
                DateTime.MinValue,
                0,
                FatNodeType.Directory)
            : parent.GetAttributes(ShortEntryOffset);

    internal void UpdateLastAccessTime()
    {
        if (parent is not null && !FatVolume.IsReadOnly)
        {
            parent.UpdateLastAccessTime(ShortEntryOffset);
        }
    }

    internal void UpdateFileSize(uint fileBytes)
    {
        if (parent is not null && !FatVolume.IsReadOnly)
        {
            parent.UpdateFileSize(ShortEntryOffset, fileBytes);
        }
    }

    internal void UpdateFirstCluster(uint firstCluster)
    {
        if (parent is not null && !FatVolume.IsReadOnly)
        {
            parent.UpdateFirstCluster(ShortEntryOffset, firstCluster);
        }
    }

    internal void AddRef() => refcnt++;

    internal void Release() => refcnt--;

    internal void CloseInstance() => parent?.CloseOpenFsObject(this);
}

namespace SingFat;

public readonly record struct FatFileAttributes(
    DateTime CreationTime,
    DateTime LastAccessTime,
    DateTime LastWriteTime,
    long FileSize,
    FatNodeType Type);


using SingFat.OnDisk;

namespace SingFat.Volume.Models;

public readonly record struct FatVolumeInfo(
    string DiskName,
    FatVersion Version,
    bool IsReadOnly,
    int BytesPerSector,
    int SectorsPerCluster,
    int BytesPerCluster,
    long ClusterCount,
    long TotalSectors,
    int NumberOfFats,
    long SectorsPerFat,
    long FirstFatSector,
    long FirstClusterSector,
    long RootCluster,
    int RootEntryCount,
    long RootDirectorySectors);

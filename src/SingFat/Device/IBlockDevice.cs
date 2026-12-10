using SingFat.Device.Models;

namespace SingFat.Device;

/// <summary>
/// Port extension: replaces Singularity's <c>DiskDeviceContract</c> channel (the IPC seam used by <c>Disk.sg</c>
/// to talk to a disk driver process) with a plain synchronous interface. Implemented by
/// <see cref="MemoryBlockDevice"/> (tests), <see cref="FileBlockDevice"/> (.img files), and
/// <see cref="WindowsVolumeBlockDevice"/> (raw USB/removable volumes).
/// </summary>
public interface IBlockDevice : IDisposable
{
    string Name { get; }

    long StartSector { get; }

    long TotalSectors { get; }

    int BytesPerSector { get; }

    DiskAttributes Attributes { get; }

    bool ReadSectors(long sectorId, Span<byte> destination);

    bool WriteSectors(long sectorId, ReadOnlySpan<byte> source);

    void Flush();
}

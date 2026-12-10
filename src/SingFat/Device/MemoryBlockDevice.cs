using SingFat.Device.Models;

namespace SingFat.Device;

public sealed class MemoryBlockDevice : IBlockDevice
{
    public const int DefaultBytesPerSector = 512;

    private readonly byte[] data;
    private bool disposed;

    public MemoryBlockDevice(
        long totalSectors,
        string name = "memory",
        int bytesPerSector = DefaultBytesPerSector,
        DiskAttributes attributes = DiskAttributes.None,
        long startSector = 0)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(totalSectors);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytesPerSector);
        ArgumentOutOfRangeException.ThrowIfNegative(startSector);

        long totalBytes = checked(totalSectors * bytesPerSector);
        if (totalBytes > Array.MaxLength)
        {
            throw new ArgumentOutOfRangeException(nameof(totalSectors), "Image exceeds maximum managed array size.");
        }

        Name = name;
        StartSector = startSector;
        TotalSectors = totalSectors;
        BytesPerSector = bytesPerSector;
        Attributes = attributes;
        data = new byte[totalBytes];
    }

    public MemoryBlockDevice(
        byte[] imageData,
        string name = "memory",
        int bytesPerSector = DefaultBytesPerSector,
        DiskAttributes attributes = DiskAttributes.None,
        long startSector = 0)
    {
        ArgumentNullException.ThrowIfNull(imageData);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytesPerSector);
        ArgumentOutOfRangeException.ThrowIfNegative(startSector);
        if (imageData.Length == 0 || imageData.Length % bytesPerSector != 0)
        {
            throw new ArgumentException("Image length must be a positive multiple of the sector size.", nameof(imageData));
        }

        Name = name;
        StartSector = startSector;
        TotalSectors = imageData.Length / bytesPerSector;
        BytesPerSector = bytesPerSector;
        Attributes = attributes;
        data = imageData;
    }

    public string Name { get; }

    public long StartSector { get; }

    public long TotalSectors { get; }

    public int BytesPerSector { get; }

    public DiskAttributes Attributes { get; }

    public ReadOnlySpan<byte> AsSpan()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return data;
    }

    public bool ReadSectors(long sectorId, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (sectorId < 0 || destination.Length == 0 || destination.Length % BytesPerSector != 0)
        {
            return false;
        }

        long sectorCount = destination.Length / BytesPerSector;
        if (sectorId + sectorCount > TotalSectors)
        {
            return false;
        }

        long byteOffset = sectorId * BytesPerSector;
        data.AsSpan((int)byteOffset, destination.Length).CopyTo(destination);
        return true;
    }

    public bool WriteSectors(long sectorId, ReadOnlySpan<byte> source)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if ((Attributes & DiskAttributes.ReadOnly) != 0)
        {
            return false;
        }

        if (sectorId < 0 || source.Length == 0 || source.Length % BytesPerSector != 0)
        {
            return false;
        }

        long sectorCount = source.Length / BytesPerSector;
        if (sectorId + sectorCount > TotalSectors)
        {
            return false;
        }

        long byteOffset = sectorId * BytesPerSector;
        source.CopyTo(data.AsSpan((int)byteOffset, source.Length));
        return true;
    }

    public void Flush() => ObjectDisposedException.ThrowIf(disposed, this);

    public void Dispose() => disposed = true;
}

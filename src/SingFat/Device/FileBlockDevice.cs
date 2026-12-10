using SingFat.Device.Models;

namespace SingFat.Device;

public sealed class FileBlockDevice : IBlockDevice
{
    public const int DefaultBytesPerSector = 512;

    private readonly FileStream stream;
    private bool disposed;

    private FileBlockDevice(
        FileStream stream,
        string name,
        int bytesPerSector,
        DiskAttributes attributes,
        long startSector)
    {
        this.stream = stream;
        Name = name;
        BytesPerSector = bytesPerSector;
        Attributes = attributes;
        StartSector = startSector;
        TotalSectors = stream.Length / bytesPerSector;
    }

    public string Name { get; }

    public long StartSector { get; }

    public long TotalSectors { get; }

    public int BytesPerSector { get; }

    public DiskAttributes Attributes { get; }

    public static FileBlockDevice Open(
        string path,
        bool readOnly = false,
        int bytesPerSector = DefaultBytesPerSector,
        long startSector = 0)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytesPerSector);
        ArgumentOutOfRangeException.ThrowIfNegative(startSector);

        var access = readOnly ? FileAccess.Read : FileAccess.ReadWrite;
        var share = readOnly ? FileShare.Read : FileShare.None;
        var stream = new FileStream(path, FileMode.Open, access, share, bufferSize: 4096, FileOptions.RandomAccess);
        try
        {
            if (stream.Length == 0 || stream.Length % bytesPerSector != 0)
            {
                throw new InvalidDataException("Image file length must be a positive multiple of the sector size.");
            }

            var attributes = readOnly ? DiskAttributes.ReadOnly : DiskAttributes.None;
            return new FileBlockDevice(stream, path, bytesPerSector, attributes, startSector);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public static FileBlockDevice Create(
        string path,
        long totalSectors,
        int bytesPerSector = DefaultBytesPerSector,
        bool overwrite = false,
        DiskAttributes attributes = DiskAttributes.None,
        long startSector = 0)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(totalSectors);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytesPerSector);
        ArgumentOutOfRangeException.ThrowIfNegative(startSector);

        var mode = overwrite ? FileMode.Create : FileMode.CreateNew;
        var stream = new FileStream(path, mode, FileAccess.ReadWrite, FileShare.None, bufferSize: 4096, FileOptions.RandomAccess);
        try
        {
            stream.SetLength(checked(totalSectors * bytesPerSector));
            return new FileBlockDevice(stream, path, bytesPerSector, attributes, startSector);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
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

        stream.Seek(sectorId * BytesPerSector, SeekOrigin.Begin);
        int totalRead = 0;
        while (totalRead < destination.Length)
        {
            int read = stream.Read(destination[totalRead..]);
            if (read == 0)
            {
                return false;
            }

            totalRead += read;
        }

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

        stream.Seek(sectorId * BytesPerSector, SeekOrigin.Begin);
        stream.Write(source);
        return true;
    }

    public void Flush()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        stream.Flush(flushToDisk: true);
    }

    public void Dispose()
    {
        if (!disposed)
        {
            disposed = true;
            stream.Dispose();
        }
    }
}

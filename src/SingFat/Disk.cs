using System.Diagnostics;

namespace SingFat;

/// <summary>
/// Port of Singularity's Disk wrapper, backed by an <see cref="IBlockDevice"/>.
/// </summary>
internal sealed class Disk(IBlockDevice device)
{
    internal const int BytesPerSector = 512;

    private readonly Lock ioLock = new();

    internal string Name => device.Name;

    internal ulong StartSector => (ulong)device.StartSector;

    internal ulong TotalSectors => (ulong)device.TotalSectors;

    internal DiskAttributes DiskAttributes => device.Attributes;

    internal byte[]? Read(ulong sectorId, ulong length)
    {
        Debug.Assert(sectorId < TotalSectors);
        byte[] data = new byte[length];
        return Read(sectorId, data);
    }

    internal byte[]? Read(ulong sectorId, byte[] data)
    {
        Debug.Assert(sectorId < TotalSectors);
        Debug.Assert(data.Length % BytesPerSector == 0);

        lock (ioLock)
        {
            return device.ReadSectors((long)sectorId, data) ? data : null;
        }
    }

    internal byte[]? Write(ulong sectorId, byte[] data) =>
        Write(sectorId, data, 0, (uint)data.Length);

    internal byte[]? Write(ulong sectorId, byte[] data, uint dataStart, uint dataBytesToWrite)
    {
        Debug.Assert(sectorId < TotalSectors);
        Debug.Assert(data.Length % BytesPerSector == 0);
        Debug.Assert(dataStart <= data.Length);
        Debug.Assert(dataStart + dataBytesToWrite <= data.Length);

        lock (ioLock)
        {
            return device.WriteSectors((long)sectorId, data.AsSpan((int)dataStart, (int)dataBytesToWrite))
                ? data
                : null;
        }
    }

    internal void Flush()
    {
        lock (ioLock)
        {
            device.Flush();
        }
    }
}

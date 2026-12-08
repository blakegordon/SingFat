namespace SingFat;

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

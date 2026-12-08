namespace SingFat;

public readonly record struct FatFormatSettings(
    FatFormatType FormatType = FatFormatType.Automatic,
    long MaxSectors = FatFormatSettings.NoMaxSectors,
    int BytesPerSector = 512)
{
    public const long NoMaxSectors = 0;
}

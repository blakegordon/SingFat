namespace SingFat.Device.Models;

public enum WindowsPartitionStyle
{
    Unknown = 0,
    Mbr = 1,
    Gpt = 2,
    Raw = 3,
}

public readonly record struct WindowsVolumeDetails(
    char DriveLetter,
    string DevicePath,
    string RootPath,
    string DriveType,
    string BusType,
    string DeviceModel,
    string CurrentVolumeLabel,
    string CurrentFileSystem,
    WindowsPartitionStyle PartitionStyle,
    byte MbrPartitionType,
    long StartSector,
    int BytesPerSector,
    long TotalSectors,
    bool IsRemovableMedia,
    bool IsUsbOrCardBus)
{
    public long TotalBytes => TotalSectors * BytesPerSector;
}

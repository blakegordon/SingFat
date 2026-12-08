namespace SingFat;

public enum FatContractErrorCode
{
    NoError = 0,
    DiskUnavailable = 1,
    PathUnavailable = 2,
    UnableToStartProcess = 3,
    Busy = 4,
    NotMounted = 5,
    InternalError = 6,
    NotFatPartition = 7,
    ReadFailed = 8,
    BadBpb = 9,
    ReadOnlyDisk = 10,
    InvalidStartSector = 11,
    InvalidSectorCount = 12,
    InvalidFormatSettings = 13,
    InvalidVolumeLabel = 14,
}

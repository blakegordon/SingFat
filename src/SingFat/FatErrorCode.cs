namespace SingFat;

public enum FatErrorCode
{
    NoError = 0,
    AccessDenied = 1,
    AlreadyExists = 2,
    BadArguments = 3,
    ContractNotSupported = 4,
    DirectoryNotEmpty = 5,
    NotFound = 6,
    ChannelClosed = 7,
    Unsatisfiable = 8,
    NotImplemented = 9,
    NotSupported = 10,
    CapacityReached = 11,
    InsufficientResources = 12,
    DirectoryFull = 13,
    NotDirectory = 14,
    NotLink = 15,
    NotProvider = 16,
    NotFile = 17,
    IsOpen = 18,
    Unknown = 99,
}

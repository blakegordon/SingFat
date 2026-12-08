namespace SingFat;

public enum FatFileError
{
    NoError = 0,
    ReadOnly = 1,
    BadBufferOffset = 2,
    BadFileOffset = 3,
    NoSpace = 4,
}

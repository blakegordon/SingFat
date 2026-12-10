namespace SingFat;

public readonly record struct FatIoResult(FatFileError Error, int BytesTransferred)
{
    public bool IsSuccess => Error == FatFileError.NoError;
}

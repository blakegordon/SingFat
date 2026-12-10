namespace SingFat.Volume.Models;

public readonly record struct FatResult<T>(FatErrorCode Error, T? Value)
{
    public bool IsSuccess => Error == FatErrorCode.NoError;
}

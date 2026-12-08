namespace SingFat;

[Flags]
public enum FatNodeType
{
    None = 0,
    Directory = 1,
    File = 2,
    IoMemory = 4,
    ServiceProvider = 8,
    SymLink = 16,
    BadNode = 32,
}

using System.Runtime.CompilerServices;
using SingFat.Directories;
using SingFat.OnDisk;

namespace SingFat.Tests;

public sealed class StructLayoutAndShortNameTests
{
    [Fact]
    public void OnDiskStructSizesMatchFatSpecification()
    {
        Assert.Equal(Bpb.Length, Unsafe.SizeOf<Bpb>());
        Assert.Equal(Bpb1x.Length, Unsafe.SizeOf<Bpb1x>());
        Assert.Equal(Bpb32.Length, Unsafe.SizeOf<Bpb32>());
        Assert.Equal(FsInfo32.Length, Unsafe.SizeOf<FsInfo32>());
        Assert.Equal((int)DirectoryEntry.Length, Unsafe.SizeOf<DirectoryEntry>());
        Assert.Equal((int)LongDirectoryEntry.Length, Unsafe.SizeOf<LongDirectoryEntry>());
        Assert.True(Bpb.ValidateOverlay());
    }

    [Theory]
    [InlineData("The cat sat on the mat", 1, "THECAT~1")]
    [InlineData("abcdefghi.xyz", 1, "ABCDEF~1.XYZ")]
    [InlineData("test1.txt", 1, "TEST1~1.TXT")]
    [InlineData("....test1.txt...", 1, "TEST1~1.TXT")]
    [InlineData(" . . ..test1.txt.. . ", 1, "TEST1~1.TXT")]
    [InlineData("    test1.txt", 1, "TEST1~1.TXT")]
    [InlineData("The cat sat on the mat.txt", 1, "THECAT~1.TXT")]
    [InlineData("a.b", 1, "A~1.B")]
    [InlineData("a.b", 99, "A~99.B")]
    [InlineData("abcdefghi.1234", 700, "ABCD~700.123")]
    public void WriteShortNameEntryMatchesSingularityComponentTest(string longName, int attempt, string expectedShortName)
    {
        ArgumentNullException.ThrowIfNull(longName);
        char[] sn = new char[DirectoryEntry.ShortNameEntryLength];
        LongDirectoryEntry.WriteShortNameEntry(longName.ToCharArray(), attempt, sn);

        Assert.Equal(expectedShortName, DirEntryToHuman(sn));
    }

    [Fact]
    public void MutableAttributesPreservesDirectoryAndArchiveBits()
    {
        DirectoryEntry dir = default;
        dir.InitializeAsDirectory("SUBDIR     ".ToCharArray(), 42);
        dir.MutableAttributes = DirectoryEntry.AttributeHidden | DirectoryEntry.AttributeReadOnly;

        Assert.True(dir.IsDirectory);
        Assert.Equal(DirectoryEntry.AttributeHidden | DirectoryEntry.AttributeReadOnly, dir.MutableAttributes);

        DirectoryEntry file = default;
        file.InitializeAsFile("README  TXT".ToCharArray(), 7);
        file.MutableAttributes = DirectoryEntry.AttributeSystem;

        Assert.True(file.IsFile);
        Assert.Equal(DirectoryEntry.AttributeSystem, file.MutableAttributes);
    }

    private static string DirEntryToHuman(char[] dn)
    {
        int ls = 7;
        while (dn[ls] == ' ' && ls > 0)
        {
            ls--;
        }

        string s = new(dn, 0, ls + 1);

        ls = 10;
        while (dn[ls] == ' ' && ls >= 8)
        {
            ls--;
        }

        if (ls >= 8)
        {
            s += "." + new string(dn, 8, ls - 8 + 1);
        }

        return s;
    }
}

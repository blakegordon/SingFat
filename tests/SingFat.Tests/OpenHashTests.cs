
using SingFat.Directories;

namespace SingFat.Tests;

public sealed class OpenHashTests
{
    [Fact]
    public void InsertSearchGrowAndRemoveRoundTrip()
    {
        var table = new DHashtable();
        const int EntryCount = 1000;

        for (int i = 0; i < EntryCount; i++)
        {
            int key = i % 17;
            Assert.True(table.Insert(key, (ushort)i, (ushort)((i % 5) + 1)));
        }

        Assert.Equal(EntryCount, table.Count);
        Assert.True(table.Capacity > OpenHash.DefaultSize);

        HashSet<(ushort Offset, ushort Length)> found = [];
        table.ResetSearch();
        while (table.Search(5, out ushort offset, out ushort length))
        {
            found.Add((offset, length));
        }

        int expectedForKey5 = Enumerable.Range(0, EntryCount).Count(i => i % 17 == 5);
        Assert.Equal(expectedForKey5, found.Count);

        for (int i = 0; i < EntryCount; i += 2)
        {
            Assert.True(table.Remove(i % 17, (ushort)i, (ushort)((i % 5) + 1)));
        }

        Assert.Equal(EntryCount / 2, table.Count);
        Assert.False(table.Remove(0, 0, 1));
    }
}

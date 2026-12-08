using System.Diagnostics;

namespace SingFat;

/// <summary>
/// Port of Singularity's DHashtable mapping directory filename hashes to (offset, length) pairs.
/// </summary>
internal sealed class DHashtable
{
    internal const int MaxKeyValue = OpenHash.MaxKeyValue;
    internal const int MaxKeyBits = OpenHash.MaxKeyBits;

    private readonly OpenHash table = new();

    internal int Count => table.Count;

    internal int Capacity => table.Capacity;

    private static int ComposeValue(ushort x, ushort y) => (x << 16) | y;

    private static void DecomposeValue(int v, out ushort x, out ushort y)
    {
        x = (ushort)(v >> 16);
        y = (ushort)v;
    }

    internal bool Insert(int nameKey, ushort entryOffset, ushort entryLength)
    {
        Debug.Assert(nameKey <= MaxKeyValue);
        return table.Insert(nameKey, ComposeValue(entryOffset, entryLength));
    }

    internal bool Remove(int nameKey, ushort entryOffset, ushort entryLength)
    {
        Debug.Assert(nameKey <= MaxKeyValue);
        return table.Remove(nameKey, ComposeValue(entryOffset, entryLength));
    }

    internal void ResetSearch() => table.BeginSearch();

    internal bool Search(int nameKey, out ushort entryOffset, out ushort entryLength)
    {
        Debug.Assert(nameKey <= MaxKeyValue);
        bool success = table.Search(nameKey, out int value);
        DecomposeValue(value, out entryOffset, out entryLength);
        return success;
    }
}

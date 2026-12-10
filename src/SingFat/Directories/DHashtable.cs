// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/DHashTable.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Diagnostics;

namespace SingFat.Directories;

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

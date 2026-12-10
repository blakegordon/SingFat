// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/BlockIndex.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using SingFat.Allocation;

namespace SingFat.Tests;

public sealed class BlockIndexTests
{
    [Fact]
    public void AppendLookupReplaceAndTruncateAcrossIndirectLevels()
    {
        const int ItemCount = 20_000;
        var bi = new BlockIndex();

        for (int i = 0; i < ItemCount; i++)
        {
            Assert.True(bi.Append(i * 3));
            Assert.True(bi.Lookup(i, out int value));
            Assert.Equal(i * 3, value);
            Assert.False(bi.Lookup(i + 1, out _));
        }

        Assert.Equal(ItemCount, bi.Count);

        Assert.True(bi.Replace(0, 999_000));
        Assert.True(bi.Lookup(0, out int replacedFirst));
        Assert.Equal(999_000, replacedFirst);

        Assert.True(bi.Replace(15_000 * 3, 999_001));
        Assert.True(bi.Lookup(15_000, out int replacedIndirect));
        Assert.Equal(999_001, replacedIndirect);
        Assert.False(bi.Replace(-12345, 0));

        Assert.True(bi.TruncateAtBlockId(999_001));
        Assert.Equal(15_000, bi.Count);
        Assert.False(bi.Lookup(15_000, out _));

        Assert.True(bi.TruncateToLength(10));
        Assert.Equal(10, bi.Count);
        Assert.True(bi.Append(500, 5));
        Assert.Equal(15, bi.Count);
        Assert.True(bi.Lookup(14, out int tail));
        Assert.Equal(504, tail);
    }
}

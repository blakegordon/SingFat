// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Bitmap.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using SingFat.Allocation;

namespace SingFat.Tests;

public sealed class BitmapTests
{
    [Fact]
    public void SearchFindsSetAndClearBits()
    {
        const int BitCount = 1024;
        var rng = new Random(0);

        for (int i = 0; i < 200; i++)
        {
            var b = new Bitmap(BitCount);
            int start;
            int length;

            if (i == 0)
            {
                start = 3;
                length = 2;
            }
            else if (i == 1)
            {
                start = 13;
                length = Bitmap.MaxAllocationLength;
            }
            else
            {
                start = rng.Next(BitCount);
                length = 1 + rng.Next(Math.Max(1, Math.Min(BitCount - start - 1, Bitmap.MaxAllocationLength - 1)));
            }

            Assert.True(b.Allocate(start, length, out int theStart, out int theLength));
            Assert.Equal(start, theStart);
            Assert.Equal(length, theLength);
            Assert.Equal(theStart, b.GetFirstSetBitFrom(0));

            for (int j = 0; j < length; j++)
            {
                Assert.Equal(theStart + j, b.GetFirstSetBitFrom(theStart + j));
            }

            for (int j = theStart + theLength; j < b.Length; j++)
            {
                Assert.Equal(j, b.GetFirstClearBitFrom(j));
            }

            Assert.Equal(theStart + theLength - 1, b.GetFirstBitSetBefore(b.Length));
        }
    }

    [Theory]
    [InlineData(28, 2)]
    [InlineData(256, 8)]
    [InlineData(333, 3)]
    [InlineData(13 * 17, 13)]
    [InlineData(1700, 17)]
    [InlineData(8 * 1024, 32)]
    [InlineData(8 * 1024, 64)]
    public void FillThenEmptyAllocatesAndFreesEveryBit(int bitmapSize, int allocationSize)
    {
        var b = new Bitmap(bitmapSize);
        Assert.Equal(bitmapSize, b.FreeCount);

        for (int i = 0; i < bitmapSize; i += allocationSize)
        {
            Assert.True(b.Allocate(allocationSize, out int start, out int length));
            Assert.Equal(i, start);
            Assert.Equal(allocationSize, length);
            Assert.Equal(b.Length - i - allocationSize, b.FreeCount);
        }

        Assert.Equal(0, b.FreeCount);
        Assert.False(b.Allocate(1, out _, out _));

        for (int i = 0; i < bitmapSize; i += allocationSize)
        {
            b.Free(i, allocationSize);
            Assert.Equal(i + allocationSize, b.FreeCount);
        }

        Assert.Equal(b.Length, b.FreeCount);

        for (int i = 0; i < bitmapSize; i += allocationSize)
        {
            Assert.True(b.Allocate(i, allocationSize, out int start, out int length));
            Assert.Equal(i, start);
            Assert.Equal(allocationSize, length);
        }

        Assert.Equal(0, b.FreeCount);
        Assert.False(b.Allocate(1, out _, out _));
    }

    [Theory]
    [InlineData(172, 0.5)]
    [InlineData(4247, 0.85)]
    public void HammerMaintainsFreeCountInvariants(int bitmapSize, double allocProbability)
    {
        var b = new Bitmap(bitmapSize);
        List<(int Start, int Length)> allocations = [];
        var rng = new Random(0);

        for (int i = 0; i < bitmapSize; i++)
        {
            if (rng.NextDouble() > 1.0 - allocProbability)
            {
                int request = Math.Min(Bitmap.MaxAllocationLength, b.FreeCount);
                if (request == 0)
                {
                    continue;
                }

                int oldFree = b.FreeCount;
                int hint = rng.Next(bitmapSize);
                if (b.Allocate(hint, request, out int start, out int length))
                {
                    allocations.Add((start, length));
                    Assert.Equal(request, length);
                    Assert.Equal(oldFree - length, b.FreeCount);
                }
            }
            else if (allocations.Count > 0)
            {
                int index = rng.Next(allocations.Count);
                (int start, int length) = allocations[index];
                allocations.RemoveAt(index);
                int oldFree = b.FreeCount;
                b.Free(start, length);
                Assert.Equal(oldFree + length, b.FreeCount);
            }
        }

        foreach ((int start, int length) in allocations)
        {
            b.Free(start, length);
        }

        Assert.Equal(bitmapSize, b.FreeCount);
        Assert.Equal(0, b.UsedCount);
    }
}

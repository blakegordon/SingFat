// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Bitmap.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Diagnostics;
using SingFat.Diagnostics;

namespace SingFat.Allocation;

/// <summary>
/// Port of Singularity's Bitmap allocator with logarithmic summary tree.
/// </summary>
internal sealed class Bitmap
{
    private static readonly byte[] LRContiguousTable =
    [
        /* 0x00 */ 0x88, 0x70, 0x61, 0x60, 0x52, 0x50, 0x51, 0x50,
        /* 0x08 */ 0x43, 0x40, 0x41, 0x40, 0x42, 0x40, 0x41, 0x40,
        /* 0x10 */ 0x34, 0x30, 0x31, 0x30, 0x32, 0x30, 0x31, 0x30,
        /* 0x18 */ 0x33, 0x30, 0x31, 0x30, 0x32, 0x30, 0x31, 0x30,
        /* 0x20 */ 0x25, 0x20, 0x21, 0x20, 0x22, 0x20, 0x21, 0x20,
        /* 0x28 */ 0x23, 0x20, 0x21, 0x20, 0x22, 0x20, 0x21, 0x20,
        /* 0x30 */ 0x24, 0x20, 0x21, 0x20, 0x22, 0x20, 0x21, 0x20,
        /* 0x38 */ 0x23, 0x20, 0x21, 0x20, 0x22, 0x20, 0x21, 0x20,
        /* 0x40 */ 0x16, 0x10, 0x11, 0x10, 0x12, 0x10, 0x11, 0x10,
        /* 0x48 */ 0x13, 0x10, 0x11, 0x10, 0x12, 0x10, 0x11, 0x10,
        /* 0x50 */ 0x14, 0x10, 0x11, 0x10, 0x12, 0x10, 0x11, 0x10,
        /* 0x58 */ 0x13, 0x10, 0x11, 0x10, 0x12, 0x10, 0x11, 0x10,
        /* 0x60 */ 0x15, 0x10, 0x11, 0x10, 0x12, 0x10, 0x11, 0x10,
        /* 0x68 */ 0x13, 0x10, 0x11, 0x10, 0x12, 0x10, 0x11, 0x10,
        /* 0x70 */ 0x14, 0x10, 0x11, 0x10, 0x12, 0x10, 0x11, 0x10,
        /* 0x78 */ 0x13, 0x10, 0x11, 0x10, 0x12, 0x10, 0x11, 0x10,
        /* 0x80 */ 0x07, 0x00, 0x01, 0x00, 0x02, 0x00, 0x01, 0x00,
        /* 0x88 */ 0x03, 0x00, 0x01, 0x00, 0x02, 0x00, 0x01, 0x00,
        /* 0x90 */ 0x04, 0x00, 0x01, 0x00, 0x02, 0x00, 0x01, 0x00,
        /* 0x98 */ 0x03, 0x00, 0x01, 0x00, 0x02, 0x00, 0x01, 0x00,
        /* 0xa0 */ 0x05, 0x00, 0x01, 0x00, 0x02, 0x00, 0x01, 0x00,
        /* 0xa8 */ 0x03, 0x00, 0x01, 0x00, 0x02, 0x00, 0x01, 0x00,
        /* 0xb0 */ 0x04, 0x00, 0x01, 0x00, 0x02, 0x00, 0x01, 0x00,
        /* 0xb8 */ 0x03, 0x00, 0x01, 0x00, 0x02, 0x00, 0x01, 0x00,
        /* 0xc0 */ 0x06, 0x00, 0x01, 0x00, 0x02, 0x00, 0x01, 0x00,
        /* 0xc8 */ 0x03, 0x00, 0x01, 0x00, 0x02, 0x00, 0x01, 0x00,
        /* 0xd0 */ 0x04, 0x00, 0x01, 0x00, 0x02, 0x00, 0x01, 0x00,
        /* 0xd8 */ 0x03, 0x00, 0x01, 0x00, 0x02, 0x00, 0x01, 0x00,
        /* 0xe0 */ 0x05, 0x00, 0x01, 0x00, 0x02, 0x00, 0x01, 0x00,
        /* 0xe8 */ 0x03, 0x00, 0x01, 0x00, 0x02, 0x00, 0x01, 0x00,
        /* 0xf0 */ 0x04, 0x00, 0x01, 0x00, 0x02, 0x00, 0x01, 0x00,
        /* 0xf8 */ 0x03, 0x00, 0x01, 0x00, 0x02, 0x00, 0x01, 0x00,
    ];

    private static readonly byte[] MaxFreeTable =
    [
        /* 0x00 */ 0x08, 0x07, 0x06, 0x06, 0x05, 0x05, 0x05, 0x05,
        /* 0x08 */ 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04,
        /* 0x10 */ 0x44, 0x43, 0x03, 0x03, 0x03, 0x03, 0x03, 0x03,
        /* 0x18 */ 0x53, 0x03, 0x03, 0x03, 0x03, 0x03, 0x03, 0x03,
        /* 0x20 */ 0x35, 0x34, 0x33, 0x33, 0x62, 0x32, 0x32, 0x32,
        /* 0x28 */ 0x53, 0x52, 0x02, 0x02, 0x62, 0x02, 0x02, 0x02,
        /* 0x30 */ 0x44, 0x43, 0x42, 0x42, 0x62, 0x02, 0x02, 0x02,
        /* 0x38 */ 0x53, 0x52, 0x02, 0x02, 0x62, 0x02, 0x02, 0x02,
        /* 0x40 */ 0x26, 0x25, 0x24, 0x24, 0x23, 0x23, 0x23, 0x23,
        /* 0x48 */ 0x53, 0x52, 0x22, 0x22, 0x62, 0x22, 0x22, 0x22,
        /* 0x50 */ 0x44, 0x43, 0x42, 0x42, 0x62, 0x61, 0x71, 0x41,
        /* 0x58 */ 0x53, 0x52, 0x71, 0x51, 0x62, 0x61, 0x71, 0x21,
        /* 0x60 */ 0x35, 0x34, 0x33, 0x33, 0x62, 0x32, 0x32, 0x32,
        /* 0x68 */ 0x53, 0x52, 0x71, 0x51, 0x62, 0x61, 0x71, 0x31,
        /* 0x70 */ 0x44, 0x43, 0x42, 0x42, 0x62, 0x61, 0x71, 0x41,
        /* 0x78 */ 0x53, 0x52, 0x71, 0x51, 0x62, 0x61, 0x71, 0x01,
        /* 0x80 */ 0x17, 0x16, 0x15, 0x15, 0x14, 0x14, 0x14, 0x14,
        /* 0x88 */ 0x53, 0x13, 0x13, 0x13, 0x13, 0x13, 0x13, 0x13,
        /* 0x90 */ 0x44, 0x43, 0x42, 0x42, 0x62, 0x12, 0x12, 0x12,
        /* 0x98 */ 0x53, 0x52, 0x12, 0x12, 0x62, 0x12, 0x12, 0x12,
        /* 0xa0 */ 0x35, 0x34, 0x33, 0x33, 0x62, 0x32, 0x32, 0x32,
        /* 0xa8 */ 0x53, 0x52, 0x71, 0x51, 0x62, 0x61, 0x71, 0x31,
        /* 0xb0 */ 0x44, 0x43, 0x42, 0x42, 0x62, 0x61, 0x71, 0x41,
        /* 0xb8 */ 0x53, 0x52, 0x71, 0x51, 0x62, 0x61, 0x71, 0x11,
        /* 0xc0 */ 0x26, 0x25, 0x24, 0x24, 0x23, 0x23, 0x23, 0x23,
        /* 0xc8 */ 0x53, 0x52, 0x22, 0x22, 0x62, 0x22, 0x22, 0x22,
        /* 0xd0 */ 0x44, 0x43, 0x42, 0x42, 0x62, 0x61, 0x71, 0x41,
        /* 0xd8 */ 0x53, 0x52, 0x71, 0x51, 0x62, 0x61, 0x71, 0x21,
        /* 0xe0 */ 0x35, 0x34, 0x33, 0x33, 0x62, 0x32, 0x32, 0x32,
        /* 0xe8 */ 0x53, 0x52, 0x71, 0x51, 0x62, 0x61, 0x71, 0x31,
        /* 0xf0 */ 0x44, 0x43, 0x42, 0x42, 0x62, 0x61, 0x71, 0x41,
        /* 0xf8 */ 0x53, 0x52, 0x71, 0x51, 0x62, 0x61, 0x71, 0x80,
    ];

    private static readonly byte[] LeftEdgeContiguousTable =
    [
        /* 0x00 */ 0x08, 0x07, 0x06, 0x06, 0x05, 0x05, 0x05, 0x05,
        /* 0x08 */ 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04,
        /* 0x10 */ 0x03, 0x03, 0x03, 0x03, 0x03, 0x03, 0x03, 0x03,
        /* 0x18 */ 0x03, 0x03, 0x03, 0x03, 0x03, 0x03, 0x03, 0x03,
        /* 0x20 */ 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02,
        /* 0x28 */ 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02,
        /* 0x30 */ 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02,
        /* 0x38 */ 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02,
        /* 0x40 */ 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        /* 0x48 */ 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        /* 0x50 */ 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        /* 0x58 */ 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        /* 0x60 */ 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        /* 0x68 */ 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        /* 0x70 */ 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        /* 0x78 */ 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        /* 0x80 */ 0x07, 0x06, 0x05, 0x05, 0x04, 0x04, 0x04, 0x04,
        /* 0x88 */ 0x03, 0x03, 0x03, 0x03, 0x03, 0x03, 0x03, 0x03,
        /* 0x90 */ 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02,
        /* 0x98 */ 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02,
        /* 0xa0 */ 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        /* 0xa8 */ 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        /* 0xb0 */ 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        /* 0xb8 */ 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        /* 0xc0 */ 0x06, 0x05, 0x04, 0x04, 0x03, 0x03, 0x03, 0x03,
        /* 0xc8 */ 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02, 0x02,
        /* 0xd0 */ 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        /* 0xd8 */ 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        /* 0xe0 */ 0x05, 0x04, 0x03, 0x03, 0x02, 0x02, 0x02, 0x02,
        /* 0xe8 */ 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        /* 0xf0 */ 0x04, 0x03, 0x02, 0x02, 0x01, 0x01, 0x01, 0x01,
        /* 0xf8 */ 0x03, 0x02, 0x01, 0x01, 0x02, 0x01, 0x01, 0x00,
    ];

    private const int SummaryFanOut = 256;
    private const int Log2SummaryFanOut = 9;

    internal const int MaxAllocationLength = 64;
    private const int SmallAllocationLength = 8;
    private const int PadBytes = MaxAllocationLength / 8;

    private readonly byte[] map;
    private readonly int[][] summary;

    internal Bitmap(int numberOfBits)
    {
        Length = numberOfBits;
        FreeCount = 0;

        int mapLength = ((numberOfBits + 7) / 8) + PadBytes;
        map = new byte[mapLength];

        int logSummaryLevels = Log2Up(mapLength) / Log2SummaryFanOut;
        if (logSummaryLevels == 0)
        {
            logSummaryLevels = 1;
        }

        summary = new int[logSummaryLevels][];
        int n = mapLength;
        for (int i = logSummaryLevels - 1; i >= 0; i--)
        {
            n = (n + SummaryFanOut - 1) / SummaryFanOut;
            summary[i] = new int[n];
        }

        Initialize();
    }

    internal int Length { get; }

    internal int FreeCount { get; private set; }

    internal int UsedCount => Length - FreeCount;

    private void Initialize()
    {
        FreeCount = 0;
        Array.Fill(map, (byte)0xff);

        for (int i = 0; i < Length / 8; i++)
        {
            ClearBits(i, 0, 8);
        }

        if ((Length & 0x07) != 0)
        {
            ClearBits(Length / 8, 0, Length & 0x07);
        }
    }

    private static int LeadingFree(byte value) => LRContiguousTable[value] >> 4;

    private static int TrailingFree(byte value) => LRContiguousTable[value] & 0x0f;

    private static int MaxFreeStart(byte value) => MaxFreeTable[value] >> 4;

    private static int MaxFree(byte value) => MaxFreeTable[value] & 0x0f;

    private static int MakeMask(int startIndex, int length)
    {
        int a = 0xff >> startIndex;
        int b = 0xff << (8 - length - startIndex);
        return a & b;
    }

    private void SetBits(int byteIndex, int bitIndex, int length)
    {
        Debug.Assert(length is >= 0 and <= 8);
        Debug.Assert(bitIndex >= 0 && bitIndex + length <= 8);
        int tmp = map[byteIndex];
        int mask = MakeMask(bitIndex, length);
        tmp ^= mask;
        Debug.Assert((tmp & mask) == mask);
        map[byteIndex] = (byte)tmp;
        SummarizeAlloc(byteIndex, length);
    }

    private void ClearBits(int byteIndex, int bitIndex, int length)
    {
        Debug.Assert(length is >= 0 and <= 8);
        Debug.Assert(bitIndex >= 0 && bitIndex + length <= 8);
        int tmp = map[byteIndex];
        int mask = MakeMask(bitIndex, length);
        tmp ^= mask;
        Debug.Assert((tmp & mask) == 0);
        map[byteIndex] = (byte)tmp;
        SummarizeFree(byteIndex, length);
    }

    private void SetRegion(int byteIndex, int bitIndex, int length)
    {
        int lhs = 8 - bitIndex;
        SetBits(byteIndex, bitIndex, lhs);

        int fill8 = (length - lhs) / 8;
        for (int i = 1; i <= fill8; i++)
        {
            SetBits(byteIndex + i, 0, 8);
        }

        int rhs = length - (lhs + (fill8 * 8));
        if (rhs != 0)
        {
            SetBits(byteIndex + fill8 + 1, 0, rhs);
        }
    }

    private void ClearRegion(int byteIndex, int bitIndex, int length)
    {
        int lhs = 8 - bitIndex;
        ClearBits(byteIndex, bitIndex, lhs);

        int fill8 = (length - lhs) / 8;
        for (int i = 1; i <= fill8; i++)
        {
            ClearBits(byteIndex + i, 0, 8);
        }

        int rhs = length - (lhs + (fill8 * 8));
        if (rhs != 0)
        {
            ClearBits(byteIndex + fill8 + 1, 0, rhs);
        }
    }

    private bool IsAllocated(int bitIndex)
    {
        int mask = 0x80 >> (bitIndex & 0x7);
        int value = map[bitIndex / 8];
        return (value & mask) == mask;
    }

    [ExcludeFromMethodTrace]
    internal bool IsBitSet(int bitIndex) =>
        bitIndex >= 0 && bitIndex < Length && (map[bitIndex / 8] & (0x80 >> (bitIndex & 0x7))) != 0;

    private int GetLeadingClearBytes(int startByte, int maxLength)
    {
        for (int i = 0; i < maxLength; i++)
        {
            if (map[startByte + i] != 0)
            {
                return i;
            }
        }

        return maxLength;
    }

    private bool HintAllocateSmall(
        int requestLength,
        int hintStart,
        out int allocStart,
        out int allocLength)
    {
        Debug.Assert(!IsAllocated(hintStart));
        Debug.Assert(requestLength <= SmallAllocationLength);

        int byteIndex = hintStart / 8;
        int bitIndex = hintStart - (byteIndex * 8);

        int edgeMask = (0xff00 >> bitIndex) & 0xff;
        int lhs = LeftEdgeContiguousTable[map[byteIndex] | edgeMask];

        if (lhs >= requestLength)
        {
            allocStart = hintStart;
            allocLength = requestLength;
            SetBits(byteIndex, bitIndex, allocLength);
            return true;
        }

        int rhs = LeadingFree(map[byteIndex + 1]);
        if (lhs == 8 - bitIndex && lhs + rhs >= requestLength)
        {
            allocStart = hintStart;
            allocLength = requestLength;
            SetBits(byteIndex, 8 - lhs, lhs);
            SetBits(byteIndex + 1, 0, requestLength - lhs);
            return true;
        }

        return ScanAllocateSmall(byteIndex + 1, requestLength, out allocStart, out allocLength);
    }

    private bool HintAllocateLarge(
        int requestLength,
        int hintStart,
        out int allocStart,
        out int allocLength)
    {
        bool didFiddle = false;
        int bitIndex = 0;
        int byteIndex = 0;
        if (hintStart > 0 && !IsAllocated(hintStart - 1))
        {
            byteIndex = (hintStart - 1) / 8;
            bitIndex = (hintStart - 1) - (byteIndex * 8);
            SetBits(byteIndex, bitIndex, 1);
            didFiddle = true;
        }

        try
        {
            return ScanAllocateLarge(hintStart / 8, requestLength, out allocStart, out allocLength);
        }
        finally
        {
            if (didFiddle)
            {
                ClearBits(byteIndex, bitIndex, 1);
            }
        }
    }

    private bool HintAllocate(
        int requestLength,
        int hintStart,
        out int allocStart,
        out int allocLength) =>
        requestLength <= SmallAllocationLength
            ? HintAllocateSmall(requestLength, hintStart, out allocStart, out allocLength)
            : HintAllocateLarge(requestLength, hintStart, out allocStart, out allocLength);

    private bool ScanAllocateSmall(
        int startByte,
        int requestLength,
        out int allocStart,
        out int allocLength)
    {
        if (startByte >= map.Length)
        {
            allocStart = 0;
            allocLength = 0;
            return false;
        }

        int endByte = Math.Min(startByte + SummaryFanOut, map.Length);
        for (int i = startByte; i < endByte; i++)
        {
            int maxFree = MaxFree(map[i]);
            if (maxFree == 0)
            {
                continue;
            }

            int startFree = MaxFreeStart(map[i]);
            if (maxFree >= requestLength)
            {
                allocStart = (i * 8) + startFree;
                allocLength = requestLength;
                SetBits(i, startFree, requestLength);
                return true;
            }

            int lhs = TrailingFree(map[i]);
            int rhs = LeadingFree(map[i + 1]);
            if (lhs + rhs >= requestLength)
            {
                Debug.Assert(lhs != requestLength);
                allocStart = (i * 8) + 8 - lhs;
                allocLength = requestLength;
                SetBits(i, 8 - lhs, lhs);
                SetBits(i + 1, 0, requestLength - lhs);
                return true;
            }
        }

        allocStart = 0;
        allocLength = 0;
        return false;
    }

    private bool ScanAllocateLarge(
        int startByte,
        int requestLength,
        out int allocStart,
        out int allocLength)
    {
        if (startByte >= map.Length)
        {
            allocStart = 0;
            allocLength = 0;
            return false;
        }

        int maxRangeBytes = (requestLength + 14) / 8;
        int endByte = Math.Min(startByte + SummaryFanOut, map.Length - maxRangeBytes);

        for (int i = startByte; i < endByte; i++)
        {
            int lhs = TrailingFree(map[i]);
            if (lhs == 0)
            {
                continue;
            }

            int clearBytes = GetLeadingClearBytes(i + 1, maxRangeBytes - 1);
            if (lhs + (clearBytes * 8) >= requestLength)
            {
                SetRegion(i, 8 - lhs, requestLength);
                allocStart = (i * 8) + (8 - lhs);
                allocLength = requestLength;
                return true;
            }

            int rhs = LeadingFree(map[i + clearBytes + 1]);
            if (rhs + lhs + (clearBytes * 8) >= requestLength)
            {
                SetRegion(i, 8 - lhs, requestLength);
                allocStart = (i * 8) + (8 - lhs);
                allocLength = requestLength;
                return true;
            }

            i += maxRangeBytes - 2;
        }

        allocStart = 0;
        allocLength = 0;
        return false;
    }

    private bool ScanAllocate(
        int startByte,
        int requestLength,
        out int allocStart,
        out int allocLength) =>
        requestLength < SmallAllocationLength
            ? ScanAllocateSmall(startByte, requestLength, out allocStart, out allocLength)
            : ScanAllocateLarge(startByte, requestLength, out allocStart, out allocLength);

    internal bool Allocate(
        int requestStart,
        int requestLength,
        out int allocStart,
        out int allocLength)
    {
        if (requestLength > MaxAllocationLength || FreeCount == 0)
        {
            allocStart = 0;
            allocLength = 0;
            return false;
        }

        return (requestStart >= 0 &&
                requestStart < Length &&
                !IsAllocated(requestStart) &&
                HintAllocate(requestLength, requestStart, out allocStart, out allocLength)) ||
               Allocate(requestLength, out allocStart, out allocLength);
    }

    private bool DrillDownScan(
        int depth,
        int position,
        int requestLength,
        out int allocStart,
        out int allocLength)
    {
        if (depth == summary.Length)
        {
            return ScanAllocate(position, requestLength, out allocStart, out allocLength);
        }

        int[] totals = summary[depth];
        int end = Math.Min(position + SummaryFanOut, totals.Length);
        for (int i = position; i < end; i++)
        {
            if (totals[i] >= requestLength ||
                (totals.Length > i + 1 && totals[i] + totals[i + 1] >= requestLength))
            {
                if (DrillDownScan(depth + 1, i * SummaryFanOut, requestLength, out allocStart, out allocLength))
                {
                    return true;
                }
            }
        }

        allocStart = 0;
        allocLength = 0;
        return false;
    }

    internal bool Allocate(int requestLength, out int allocStart, out int allocLength)
    {
        if (requestLength > MaxAllocationLength || FreeCount == 0)
        {
            allocStart = 0;
            allocLength = 0;
            return false;
        }

        return DrillDownScan(0, 0, requestLength, out allocStart, out allocLength);
    }

    private void FreeSmall(int start, int length)
    {
        Debug.Assert(length <= SmallAllocationLength);
        int byteIndex = start / 8;
        int bitIndex = start - (byteIndex * 8);
        if (bitIndex + length <= 8)
        {
            ClearBits(byteIndex, bitIndex, length);
        }
        else
        {
            ClearBits(byteIndex, bitIndex, 8 - bitIndex);
            ClearBits(byteIndex + 1, 0, length - (8 - bitIndex));
        }
    }

    private void FreeLarge(int start, int length)
    {
        int byteIndex = start / 8;
        int bitIndex = start - (byteIndex * 8);
        ClearRegion(byteIndex, bitIndex, length);
    }

    internal void Free(int start, int length)
    {
        if (length <= SmallAllocationLength)
        {
            FreeSmall(start, length);
        }
        else
        {
            FreeLarge(start, length);
        }
    }

    internal int GetFirstSetBitFrom(int startBit)
    {
        int byteIndex = startBit / 8;
        int bitIndex = startBit - (byteIndex * 8);

        int m = MakeMask(bitIndex, 8 - bitIndex) & map[byteIndex];
        int skip = LeadingFree((byte)m);
        Debug.Assert(skip >= bitIndex);
        if (skip != 8)
        {
            return startBit - bitIndex + skip;
        }

        for (int i = byteIndex + 1; i < map.Length; i++)
        {
            skip = LeadingFree(map[i]);
            if (skip != 8)
            {
                return (8 * i) + skip;
            }
        }

        return -1;
    }

    internal int GetFirstClearBitFrom(int startBit)
    {
        int byteIndex = startBit / 8;
        int bitIndex = startBit - (byteIndex * 8);

        int m = MakeMask(bitIndex, 8 - bitIndex) & ~map[byteIndex];
        int skip = LeadingFree((byte)m);
        Debug.Assert(skip >= bitIndex);
        if (skip != 8)
        {
            return startBit - bitIndex + skip;
        }

        for (int i = byteIndex + 1; i < map.Length; i++)
        {
            int tmp = ~map[i];
            skip = LeadingFree((byte)tmp);
            if (skip != 8)
            {
                return (8 * i) + skip;
            }
        }

        return -1;
    }

    internal int GetFirstBitSetBefore(int startBit)
    {
        Debug.Assert(startBit <= Length);
        int byteIndex = startBit / 8;
        int bitIndex = startBit - (byteIndex * 8);

        int m = MakeMask(0, bitIndex) & map[byteIndex];
        int r = TrailingFree((byte)m);
        if (r != 8)
        {
            return (byteIndex * 8) + (7 - r);
        }

        for (int i = byteIndex - 1; i >= 0; i--)
        {
            r = TrailingFree(map[i]);
            if (r != 8)
            {
                return (8 * i) + (7 - r);
            }
        }

        return -1;
    }

    private void SummarizeAlloc(int byteIndex, int numberOfBits)
    {
        FreeCount -= numberOfBits;

        int n = byteIndex;
        for (int i = summary.Length - 1; i >= 0; i--)
        {
            n /= SummaryFanOut;
            summary[i][n] -= numberOfBits;
        }
    }

    private void SummarizeFree(int byteIndex, int numberOfBits)
    {
        FreeCount += numberOfBits;

        int n = byteIndex;
        for (int i = summary.Length - 1; i >= 0; i--)
        {
            n /= SummaryFanOut;
            summary[i][n] += numberOfBits;
        }
    }

    private static int Log2Up(int x)
    {
        for (int i = 0; i <= 30; i++)
        {
            if (1 << i >= x)
            {
                return i;
            }
        }

        Debug.Assert(false);
        return 0;
    }
}

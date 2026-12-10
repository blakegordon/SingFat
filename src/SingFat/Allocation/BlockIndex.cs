// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/BlockIndex.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Diagnostics;
using SingFat.Diagnostics;

namespace SingFat.Allocation;

/// <summary>
/// Port of Singularity's multi-level direct/indirect BlockIndex for FAT cluster chains.
/// </summary>
internal sealed class BlockIndex
{
    private abstract class BaseBlock;

    private sealed class DirectBlock : BaseBlock
    {
        internal const int Shift = 6;
        internal const int MaxItems = 1 << Shift;

        private readonly int[] items = new int[MaxItems];

        internal int this[int index]
        {
            get => items[index];
            set => items[index] = value;
        }
    }

    private sealed class IndirectBlock : BaseBlock
    {
        internal const int Shift = 7;
        internal const int MaxItems = 1 << Shift;

        private readonly BaseBlock?[] items = new BaseBlock?[MaxItems];

        internal BaseBlock? this[int index]
        {
            get => items[index];
            set
            {
                Debug.Assert(items[index] is null);
                items[index] = value;
            }
        }
    }

    private const int MaxIndirects = 3;

    private readonly DirectBlock direct = new();
    private readonly IndirectBlock?[] indirects = new IndirectBlock?[MaxIndirects];

    internal BlockIndex()
    {
        int total = DirectBlock.MaxItems;
        int delta = IndirectBlock.MaxItems * DirectBlock.MaxItems;
        for (int i = 0; i < MaxIndirects; i++)
        {
            total += delta;
            delta *= IndirectBlock.MaxItems;
        }

        MaxCount = total;
    }

    internal int Count { get; private set; }

    internal int MaxCount { get; }

    [ExcludeFromMethodTrace]
    internal void CopyTo(List<int> destination)
    {
        int directCount = Math.Min(Count, DirectBlock.MaxItems);
        for (int i = 0; i < directCount; i++)
        {
            destination.Add(direct[i]);
        }

        if (Count <= DirectBlock.MaxItems)
        {
            return;
        }

        int remaining = Count - DirectBlock.MaxItems;
        for (int depth = 0; depth < MaxIndirects && remaining > 0; depth++)
        {
            IndirectBlock? idb = indirects[depth];
            if (idb is null)
            {
                break;
            }

            CopyIndirectTo(depth, idb, ref remaining, destination);
        }
    }

    [ExcludeFromMethodTrace]
    private static void CopyIndirectTo(int depth, IndirectBlock idb, ref int remaining, List<int> destination)
    {
        if (depth == 0)
        {
            for (int i = 0; i < IndirectBlock.MaxItems && remaining > 0; i++)
            {
                var db = (DirectBlock?)idb[i];
                if (db is null)
                {
                    break;
                }

                int take = Math.Min(remaining, DirectBlock.MaxItems);
                for (int j = 0; j < take; j++)
                {
                    destination.Add(db[j]);
                }

                remaining -= take;
            }
        }
        else
        {
            for (int i = 0; i < IndirectBlock.MaxItems && remaining > 0; i++)
            {
                var child = (IndirectBlock?)idb[i];
                if (child is null)
                {
                    break;
                }

                CopyIndirectTo(depth - 1, child, ref remaining, destination);
            }
        }
    }

    private static int DirectOffset(int value) => value & ((1 << DirectBlock.Shift) - 1);

    private static int IndirectOffset(int maxDepth, int depth, int value)
    {
        value >>= DirectBlock.Shift;
        value >>= IndirectBlock.Shift * (maxDepth - depth);
        return value & ((1 << IndirectBlock.Shift) - 1);
    }

    internal bool Lookup(int nthBlock, out int blockId)
    {
        if (Count <= nthBlock || nthBlock < 0)
        {
            blockId = int.MinValue;
            return false;
        }

        if (nthBlock < DirectBlock.MaxItems)
        {
            blockId = direct[nthBlock];
            return true;
        }

        nthBlock -= DirectBlock.MaxItems;

        int threshold = IndirectBlock.MaxItems * DirectBlock.MaxItems;
        int depth = 0;

        while (nthBlock >= threshold)
        {
            nthBlock -= threshold;
            threshold *= IndirectBlock.MaxItems;
            depth++;
        }

        IndirectBlock ib = indirects[depth]!;
        for (int i = 0; i < depth; i++)
        {
            ib = (IndirectBlock)ib[IndirectOffset(depth, i, nthBlock)]!;
        }

        var db = (DirectBlock)ib[IndirectOffset(depth, depth, nthBlock)]!;
        blockId = db[DirectOffset(nthBlock)];
        return true;
    }

    private static bool ScanDirectBlockForId(
        DirectBlock db,
        int blockLength,
        int blockId,
        out int dbIndex)
    {
        for (dbIndex = 0; dbIndex < blockLength; dbIndex++)
        {
            if (db[dbIndex] == blockId)
            {
                return true;
            }
        }

        dbIndex = -1;
        return false;
    }

    private bool ScanIndirectBlockForId(
        int depth,
        IndirectBlock idb,
        int done,
        int stepSize,
        int blockId,
        out DirectBlock? db,
        out int dbIndex,
        out int absoluteIndex)
    {
        if (depth == 0)
        {
            int i = 0;
            while (i < IndirectBlock.MaxItems && done < Count)
            {
                db = (DirectBlock)idb[i]!;
                if (ScanDirectBlockForId(
                    db,
                    Math.Min(Count - done, DirectBlock.MaxItems),
                    blockId,
                    out dbIndex))
                {
                    absoluteIndex = done + dbIndex;
                    return true;
                }

                done += stepSize;
                i++;
            }
        }
        else
        {
            int i = 0;
            while (i < IndirectBlock.MaxItems && done < Count)
            {
                var child = (IndirectBlock)idb[i]!;
                int childStepSize = stepSize / IndirectBlock.MaxItems;
                if (ScanIndirectBlockForId(
                    depth - 1,
                    child,
                    done,
                    childStepSize,
                    blockId,
                    out db,
                    out dbIndex,
                    out absoluteIndex))
                {
                    return true;
                }

                done += stepSize;
                i++;
            }
        }

        db = null;
        dbIndex = 0;
        absoluteIndex = 0;
        return false;
    }

    private bool FindId(
        int blockId,
        out DirectBlock? db,
        out int dbIndex,
        out int absoluteIndex)
    {
        db = null;
        dbIndex = -1;
        absoluteIndex = -1;

        if (ScanDirectBlockForId(direct, Math.Min(Count, DirectBlock.MaxItems), blockId, out dbIndex))
        {
            db = direct;
            absoluteIndex = dbIndex;
            return true;
        }

        if (Count <= DirectBlock.MaxItems)
        {
            return false;
        }

        int done = DirectBlock.MaxItems;
        int step = DirectBlock.MaxItems;
        int depth = 0;
        while (done < Count)
        {
            IndirectBlock idb = indirects[depth]!;
            if (ScanIndirectBlockForId(depth, idb, done, step, blockId, out db, out dbIndex, out absoluteIndex))
            {
                return true;
            }

            depth++;
            step *= IndirectBlock.MaxItems;
            done += step;
        }

        return false;
    }

    internal bool Replace(int oldBlockId, int newBlockId)
    {
        if (FindId(oldBlockId, out DirectBlock? db, out int dbIndex, out _))
        {
            Debug.Assert(db is not null);
            Debug.Assert(dbIndex is >= 0 and < DirectBlock.MaxItems);
            Debug.Assert(db[dbIndex] == oldBlockId);
            db[dbIndex] = newBlockId;
            return true;
        }

        return false;
    }

    internal bool TruncateAtBlockId(int lastBlockId)
    {
        if (FindId(lastBlockId, out DirectBlock? db, out int dbIndex, out int absIndex))
        {
            Debug.Assert(absIndex >= 0 && absIndex < Count);
            Debug.Assert(db is not null);
            Debug.Assert(db[dbIndex] == lastBlockId);
            Count = absIndex;
            return true;
        }

        return false;
    }

    internal bool TruncateToLength(int clusterLength)
    {
        Debug.Assert(clusterLength >= 0 && clusterLength <= Count);
        Count = clusterLength;
        return true;
    }

    internal bool Append(int blockId)
    {
        if (Count == MaxCount)
        {
            return false;
        }

        int nthBlock = Count;
        Count++;

        if (nthBlock < DirectBlock.MaxItems)
        {
            direct[nthBlock] = blockId;
            return true;
        }

        nthBlock -= DirectBlock.MaxItems;
        int threshold = IndirectBlock.MaxItems * DirectBlock.MaxItems;
        int depth = 0;
        while (nthBlock >= threshold)
        {
            nthBlock -= threshold;
            threshold *= IndirectBlock.MaxItems;
            depth++;
        }

        indirects[depth] ??= new IndirectBlock();

        IndirectBlock ib = indirects[depth]!;
        for (int i = 0; i < depth; i++)
        {
            int offset = IndirectOffset(depth, i, nthBlock);
            if (ib[offset] is null)
            {
                var tmp = new IndirectBlock();
                ib[offset] = tmp;
                ib = tmp;
            }
            else
            {
                ib = (IndirectBlock)ib[offset]!;
            }
        }

        int lastOffset = IndirectOffset(depth, depth, nthBlock);
        DirectBlock db;
        if (ib[lastOffset] is null)
        {
            db = new DirectBlock();
            ib[lastOffset] = db;
        }
        else
        {
            db = (DirectBlock)ib[lastOffset]!;
        }

        db[DirectOffset(nthBlock)] = blockId;
        return true;
    }

    internal bool Append(int startBlockId, int length)
    {
        Debug.Assert(length >= 1);
        if (Count + length >= MaxCount)
        {
            return false;
        }

        int done = 0;
        while (done != length)
        {
            if (!Append(startBlockId + done))
            {
                Count -= done;
                return false;
            }

            done++;
        }

        return true;
    }
}

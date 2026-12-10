// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/BlockCache.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Diagnostics;
using SingFat.Device;
using SingFat.Diagnostics;
using SingFat.Volume.Models;

namespace SingFat.Cache;

internal enum NodeState
{
    Unused = 0,
    Clean = 1,
    CleanBorrowed = 2,
    Dirty = 3,
    DirtyBorrowed = 4,
    WritePending = 5,
    ReadPending = 6,
}

internal struct BlockCacheNode(NodeState ns, ulong sectorId, byte[] blockData, int lruTicks)
{
    private byte[]? blockData = blockData;

    internal NodeState State { get; private set; } = ns;

    internal ulong SectorId { get; private set; } = sectorId;

    internal int LruTicks { get; private set; } = lruTicks;

    internal bool Acquired { get; private set; }

    // Port extension: not in BlockCache.sg. The original enqueued a block for writing while it was still
    // DirtyBorrowed (CreateBlockAndBeginQuickOperation), which deadlocked the synchronous writer. The port defers
    // enqueueing to EndQuickBlockOperation and uses this flag to avoid double-enqueueing.
    internal bool EnqueuedForWrite { get; private set; }

    private static bool TransitionValid(NodeState oldState, NodeState newState) =>
        (oldState, newState) switch
        {
            (NodeState.Unused, NodeState.ReadPending) => true,
            (NodeState.Unused, NodeState.Dirty) => true,
            // Port extension: I/O failure rollback transitions (see RollbackFailedRead / WriteFailed).
            (NodeState.ReadPending, NodeState.Unused) => true,
            (NodeState.ReadPending, NodeState.Clean) => true,
            (NodeState.ReadPending, NodeState.CleanBorrowed) => true,
            (NodeState.Clean, NodeState.CleanBorrowed) => true,
            (NodeState.Clean, NodeState.Dirty) => true,
            (NodeState.Clean, NodeState.ReadPending) => true,
            (NodeState.CleanBorrowed, NodeState.Clean) => true,
            (NodeState.CleanBorrowed, NodeState.Dirty) => true,
            (NodeState.Dirty, NodeState.Dirty) => true,
            (NodeState.Dirty, NodeState.DirtyBorrowed) => true,
            (NodeState.Dirty, NodeState.WritePending) => true,
            (NodeState.DirtyBorrowed, NodeState.Dirty) => true,
            (NodeState.WritePending, NodeState.Clean) => true,
            (NodeState.WritePending, NodeState.Dirty) => true,
            _ => false,
        };

    internal byte[] Acquire()
    {
        Debug.Assert(State is NodeState.Unused or NodeState.Clean or NodeState.Dirty);
        Debug.Assert(blockData is not null);
        byte[] bytes = blockData;
        blockData = null;
        Acquired = true;
        return bytes;
    }

    internal void AcquiredTransition(NodeState newNodeState, int newLruTicks)
    {
        Debug.Assert(TransitionValid(State, newNodeState));
        State = newNodeState;
        LruTicks = newLruTicks;
    }

    internal void AcquiredSetSectorId(ulong newSectorId)
    {
        Debug.Assert(Acquired);
        SectorId = newSectorId;
    }

    internal void MarkEnqueuedForWrite(bool enqueued) => EnqueuedForWrite = enqueued;

    internal void Release(byte[] bytes, NodeState newNodeState, int newLruTicks)
    {
        Debug.Assert(TransitionValid(State, newNodeState));
        Debug.Assert(newNodeState is NodeState.Unused or NodeState.Clean or NodeState.Dirty);

        State = newNodeState;
        LruTicks = newLruTicks;
        Acquired = false;
        blockData = bytes;
    }
}

internal readonly struct BlockCacheConfiguration
{
    internal BlockCacheConfiguration(
        ulong startSectorId,
        uint bytesPerSector,
        uint sectorsPerBlock,
        uint totalBlocks,
        uint maxCacheKb)
    {
        Debug.Assert(bytesPerSector != 0 && (bytesPerSector & (bytesPerSector - 1)) == 0);
        Debug.Assert(sectorsPerBlock != 0 && (sectorsPerBlock & (sectorsPerBlock - 1)) == 0);
        Debug.Assert(totalBlocks != 0);

        StartSectorId = startSectorId;
        BytesPerSector = bytesPerSector;
        SectorsPerBlock = sectorsPerBlock;
        TotalBlocks = totalBlocks;
        MaxCacheKb = maxCacheKb;
    }

    internal ulong StartSectorId { get; }

    // Original bug (BlockCache.sg:200): this getter returned sectorsPerBlock instead of bytesPerSector.
    internal uint BytesPerSector { get; }

    internal uint SectorsPerBlock { get; }

    internal uint BytesPerBlock => SectorsPerBlock * BytesPerSector;

    internal uint TotalBlocks { get; }

    internal uint MaxCacheKb { get; }
}

/// <summary>
/// Port of Singularity's n-way set-associative LRU BlockCache.
/// </summary>
internal sealed class BlockCache : IBlockWriterUser
{
    private enum CandidateResult
    {
        FoundExact = 1,
        FoundVictim = 2,
        NodeBlocked = -1,
        CacheLineBlocked = -2,
    }

    private const int CacheLineBlockedRetryMs = 250;

    private readonly string cacheName;
    private readonly BlockCacheConfiguration config;
    private readonly uint cacheStride;
    private readonly uint cacheAssociativity;
    private readonly BlockCacheNode[][] cache;
    private readonly int[] cacheTicks;
    private readonly Disk disk;
    private readonly BlockWriter blockWriter;

    private long hits;
    private long nodeBlocked;
    private long misses;
    private long evictions;
    private long cacheLineBlocked;

    internal BlockCache(string cacheName, BlockCacheConfiguration configuration, Disk disk, BlockWriter blockWriter)
    {
        this.cacheName = cacheName;
        config = configuration;
        this.disk = disk;
        this.blockWriter = blockWriter;

        SizeCache(config, out cacheStride, out cacheAssociativity);

        ulong usedKb = (ulong)cacheStride * cacheAssociativity * config.BytesPerBlock / 1024;
        if (FatTrace.IsEnabled(FatTraceLevel.Info))
        {
            FatTrace.Log(
                FatTraceLevel.Info,
                $"BlockCache ({this.cacheName}): suggested = {config.MaxCacheKb} K, actual = {usedKb} K ({cacheStride} x {cacheAssociativity} x {config.BytesPerBlock} B).");
        }

        cache = new BlockCacheNode[cacheStride][];
        cacheTicks = new int[cacheStride];

        ulong allocated = 0;
        for (uint i = 0; i < cacheStride; i++)
        {
            var cacheLine = new BlockCacheNode[cacheAssociativity];
            cache[i] = cacheLine;
            cacheTicks[i] = 0;
            for (uint j = 0; j < cacheAssociativity; j++)
            {
                cacheLine[j] = new BlockCacheNode(
                    NodeState.Unused,
                    0,
                    new byte[config.BytesPerBlock],
                    cacheTicks[i]);
                allocated += config.BytesPerBlock;
            }
        }

        if (FatTrace.IsEnabled(FatTraceLevel.Debug))
        {
            FatTrace.Log(FatTraceLevel.Debug, $"BlockCache ({this.cacheName}): allocated {allocated} bytes.");
        }
    }

    internal readonly record struct OccupiedBlockInfo(uint BlockId, ulong SectorId, bool IsDirty);

    internal BlockCacheStatistics GetStatistics() =>
        new(
            Interlocked.Read(ref hits),
            Interlocked.Read(ref nodeBlocked),
            Interlocked.Read(ref misses),
            Interlocked.Read(ref evictions),
            Interlocked.Read(ref cacheLineBlocked));

    [ExcludeFromMethodTrace]
    internal BlockCacheSnapshot GetSnapshot(List<OccupiedBlockInfo>? occupiedBlocks = null)
    {
        int unused = 0;
        int clean = 0;
        int cleanBorrowed = 0;
        int dirty = 0;
        int dirtyBorrowed = 0;
        int readPending = 0;
        int writePending = 0;

        ulong startSectorId = config.StartSectorId;
        uint sectorsPerBlock = config.SectorsPerBlock;

        for (int line = 0; line < cache.Length; line++)
        {
            BlockCacheNode[] cacheLine = cache[line];
            Monitor.Enter(cacheLine);
            try
            {
                for (int i = 0; i < cacheLine.Length; i++)
                {
                    NodeState state = cacheLine[i].State;
                    switch (state)
                    {
                        case NodeState.Unused:
                            unused++;
                            continue;
                        case NodeState.Clean:
                            clean++;
                            break;
                        case NodeState.CleanBorrowed:
                            cleanBorrowed++;
                            break;
                        case NodeState.Dirty:
                            dirty++;
                            break;
                        case NodeState.DirtyBorrowed:
                            dirtyBorrowed++;
                            break;
                        case NodeState.ReadPending:
                            readPending++;
                            break;
                        case NodeState.WritePending:
                            writePending++;
                            break;
                    }

                    if (occupiedBlocks is not null)
                    {
                        ulong sectorId = cacheLine[i].SectorId;
                        uint blockId = unchecked((uint)(sectorId - startSectorId)) / sectorsPerBlock;
                        bool isDirty = state is NodeState.Dirty or NodeState.DirtyBorrowed or NodeState.WritePending;
                        occupiedBlocks.Add(new OccupiedBlockInfo(blockId, sectorId, isDirty));
                    }
                }
            }
            finally
            {
                Monitor.Exit(cacheLine);
            }
        }

        var stats = new BlockCacheStatistics(
            Interlocked.Read(ref hits),
            Interlocked.Read(ref nodeBlocked),
            Interlocked.Read(ref misses),
            Interlocked.Read(ref evictions),
            Interlocked.Read(ref cacheLineBlocked));

        return new BlockCacheSnapshot(
            cacheName,
            (int)cacheStride,
            (int)cacheAssociativity,
            (int)config.BytesPerBlock,
            unused,
            clean,
            cleanBorrowed,
            dirty,
            dirtyBorrowed,
            readPending,
            writePending,
            stats);
    }

    internal ulong StartSectorId => config.StartSectorId;

    internal uint TotalBlocks => config.TotalBlocks;

    internal uint BytesPerBlock => config.BytesPerBlock;

    private uint GetCacheLine(uint blockId)
    {
        Debug.Assert(blockId < TotalBlocks);
        return blockId % cacheStride;
    }

    private ulong BlockToSectorId(uint blockId)
    {
        Debug.Assert(blockId < TotalBlocks);
        return unchecked(config.StartSectorId + (blockId * (ulong)config.SectorsPerBlock));
    }

    private uint SectorToBlockId(ulong sectorId)
    {
        Debug.Assert((long)sectorId >= (long)StartSectorId);
        return unchecked((uint)(sectorId - config.StartSectorId)) / config.SectorsPerBlock;
    }

    private CandidateResult GetCandidateNode(
        BlockCacheNode[] cacheLine,
        int clockTicks,
        ulong sectorId,
        out int nodeIndex,
        bool recordStats = true)
    {
        int freeIndex = -1;
        int lruIndex = -1;
        uint lastLruAge = 0;

        for (int i = 0; i < cacheLine.Length; i++)
        {
            if (cacheLine[i].State == NodeState.Unused)
            {
                freeIndex = i;
            }
            else if (cacheLine[i].SectorId == sectorId)
            {
                nodeIndex = i;
                if (cacheLine[i].State is NodeState.Clean or NodeState.Dirty)
                {
                    if (recordStats)
                    {
                        _ = Interlocked.Increment(ref hits);
                    }

                    return CandidateResult.FoundExact;
                }

                if (recordStats)
                {
                    _ = Interlocked.Increment(ref nodeBlocked);
                }

                return CandidateResult.NodeBlocked;
            }
            else if (cacheLine[i].State == NodeState.Clean)
            {
                uint lruAge = unchecked((uint)(clockTicks - cacheLine[i].LruTicks));
                if (lruIndex < 0 || lruAge > lastLruAge)
                {
                    lruIndex = i;
                    lastLruAge = lruAge;
                }
            }
        }

        if (freeIndex >= 0)
        {
            nodeIndex = freeIndex;
            if (recordStats)
            {
                _ = Interlocked.Increment(ref misses);
            }

            return CandidateResult.FoundVictim;
        }

        if (lruIndex >= 0)
        {
            nodeIndex = lruIndex;
            if (recordStats)
            {
                _ = Interlocked.Increment(ref evictions);
            }

            return CandidateResult.FoundVictim;
        }

        nodeIndex = -1;
        if (recordStats)
        {
            _ = Interlocked.Increment(ref cacheLineBlocked);
        }

        return CandidateResult.CacheLineBlocked;
    }

    internal byte[] CreateBlockAndBeginQuickOperation(uint blockId, bool zeroBuffer)
    {
        uint line = GetCacheLine(blockId);
        BlockCacheNode[] cacheLine = cache[line];
        ulong sectorId = BlockToSectorId(blockId);

        Monitor.Enter(cacheLine);
        try
        {
            int nodeIndex;
            CandidateResult cr;
            for (; ; )
            {
                cr = GetCandidateNode(cacheLine, cacheTicks[line], sectorId, out nodeIndex);
                if (cr == CandidateResult.NodeBlocked)
                {
                    Monitor.Wait(cacheLine);
                    continue;
                }

                if (cr == CandidateResult.CacheLineBlocked)
                {
                    blockWriter.WakeUp();

                    // Timed wait (port addition): if every slot in the line is dirty but stranded off the write
                    // queue after an I/O failure, nobody would ever pulse; re-check periodically instead of hanging.
                    _ = Monitor.Wait(cacheLine, CacheLineBlockedRetryMs);
                    continue;
                }

                break;
            }

            byte[] bytes = cacheLine[nodeIndex].Acquire();

            if (cr == CandidateResult.FoundExact)
            {
                Debug.Assert(cacheLine[nodeIndex].SectorId == sectorId);
                Debug.Assert(cacheLine[nodeIndex].State is NodeState.Clean or NodeState.Dirty);

                if (cacheLine[nodeIndex].State == NodeState.Clean)
                {
                    cacheLine[nodeIndex].AcquiredTransition(NodeState.Dirty, cacheTicks[line]++);
                }

                if (zeroBuffer)
                {
                    Array.Clear(bytes);
                }

                cacheLine[nodeIndex].AcquiredTransition(NodeState.DirtyBorrowed, cacheTicks[line]++);
            }
            else
            {
                Debug.Assert(cr == CandidateResult.FoundVictim);
                Debug.Assert(cacheLine[nodeIndex].State is NodeState.Clean or NodeState.Unused);

                cacheLine[nodeIndex].AcquiredSetSectorId(sectorId);
                cacheLine[nodeIndex].AcquiredTransition(NodeState.Dirty, cacheTicks[line]++);

                if (zeroBuffer)
                {
                    Array.Clear(bytes);
                }

                cacheLine[nodeIndex].AcquiredTransition(NodeState.DirtyBorrowed, cacheTicks[line]++);
            }

            return bytes;
        }
        finally
        {
            Monitor.Exit(cacheLine);
        }
    }

    internal byte[] BeginQuickBlockOperation(uint blockId)
    {
        uint line = GetCacheLine(blockId);
        BlockCacheNode[] cacheLine = cache[line];
        ulong sectorId = BlockToSectorId(blockId);

        Monitor.Enter(cacheLine);

        int nodeIndex;
        CandidateResult cr;
        for (; ; )
        {
            cr = GetCandidateNode(cacheLine, cacheTicks[line], sectorId, out nodeIndex);
            if (cr == CandidateResult.NodeBlocked)
            {
                Monitor.Wait(cacheLine);
                continue;
            }

            if (cr == CandidateResult.CacheLineBlocked)
            {
                blockWriter.WakeUp();
                _ = Monitor.Wait(cacheLine, CacheLineBlockedRetryMs);
                continue;
            }

            break;
        }

        byte[] bytes = cacheLine[nodeIndex].Acquire();

        if (cr == CandidateResult.FoundExact)
        {
            Debug.Assert(cacheLine[nodeIndex].SectorId == sectorId);
            Debug.Assert(cacheLine[nodeIndex].State is NodeState.Clean or NodeState.Dirty);

            if (cacheLine[nodeIndex].State == NodeState.Clean)
            {
                cacheLine[nodeIndex].AcquiredTransition(NodeState.CleanBorrowed, cacheTicks[line]++);
            }
            else
            {
                cacheLine[nodeIndex].AcquiredTransition(NodeState.DirtyBorrowed, cacheTicks[line]++);
            }

            Monitor.Exit(cacheLine);
            return bytes;
        }

        Debug.Assert(cr == CandidateResult.FoundVictim);
        Debug.Assert(cacheLine[nodeIndex].State is NodeState.Clean or NodeState.Unused);

        cacheLine[nodeIndex].AcquiredSetSectorId(sectorId);
        cacheLine[nodeIndex].AcquiredTransition(NodeState.ReadPending, cacheTicks[line]++);
        Monitor.Exit(cacheLine);

        byte[]? inData;
        try
        {
            inData = disk.Read(sectorId, bytes);
        }
        catch
        {
            RollbackFailedRead(cacheLine, line, nodeIndex, bytes);
            throw;
        }

        if (inData is null)
        {
            RollbackFailedRead(cacheLine, line, nodeIndex, bytes);
            throw new IOException($"Failed to read sector {sectorId}.");
        }

        Monitor.Enter(cacheLine);
        cacheLine[nodeIndex].AcquiredTransition(NodeState.CleanBorrowed, cacheTicks[line]++);
        Monitor.Exit(cacheLine);

        return inData;
    }

    // Port extension (no .sg counterpart): undo ReadPending after a failed disk read so the slot isn't wedged.
    private void RollbackFailedRead(BlockCacheNode[] cacheLine, uint line, int nodeIndex, byte[] bytes)
    {
        Monitor.Enter(cacheLine);
        try
        {
            Debug.Assert(cacheLine[nodeIndex].State == NodeState.ReadPending);
            cacheLine[nodeIndex].AcquiredSetSectorId(0);
            cacheLine[nodeIndex].Release(bytes, NodeState.Unused, cacheTicks[line]++);
            Monitor.PulseAll(cacheLine);
        }
        finally
        {
            Monitor.Exit(cacheLine);
        }
    }

    internal void EndQuickBlockOperation(uint blockId, byte[] blockData, bool dirtiedBuffer)
    {
        uint line = GetCacheLine(blockId);
        BlockCacheNode[] cacheLine = cache[line];

        Monitor.Enter(cacheLine);

        CandidateResult cr = GetCandidateNode(
            cacheLine,
            cacheTicks[line],
            BlockToSectorId(blockId),
            out int nodeIndex,
            recordStats: false);

        Debug.Assert(cr == CandidateResult.NodeBlocked);
        Debug.Assert(nodeIndex >= 0);
        Debug.Assert(cacheLine[nodeIndex].Acquired);
        Debug.Assert(cacheLine[nodeIndex].State is NodeState.CleanBorrowed or NodeState.DirtyBorrowed);

        bool enqueueBlock = false;
        NodeState newState;

        if (cacheLine[nodeIndex].State == NodeState.CleanBorrowed)
        {
            if (dirtiedBuffer)
            {
                enqueueBlock = true;
                newState = NodeState.Dirty;
            }
            else
            {
                newState = NodeState.Clean;
            }
        }
        else
        {
            Debug.Assert(cacheLine[nodeIndex].State == NodeState.DirtyBorrowed);
            newState = NodeState.Dirty;
            if (!cacheLine[nodeIndex].EnqueuedForWrite)
            {
                enqueueBlock = true;
            }
        }

        if (enqueueBlock)
        {
            cacheLine[nodeIndex].MarkEnqueuedForWrite(true);
        }

        ulong sectorId = cacheLine[nodeIndex].SectorId;
        cacheLine[nodeIndex].Release(blockData, newState, cacheTicks[line]++);

        if (enqueueBlock)
        {
            Monitor.PulseAll(cacheLine);
            Monitor.Exit(cacheLine);
            blockWriter.Enqueue(this, sectorId, nodeIndex);
        }
        else
        {
            Monitor.PulseAll(cacheLine);
            Monitor.Exit(cacheLine);
        }
    }

    internal void WriteEntireBlock(uint blockId, byte[] srcBuffer, int srcOffset)
    {
        Debug.Assert(blockId < TotalBlocks);
        Debug.Assert(srcOffset >= 0);
        Debug.Assert(srcOffset + BytesPerBlock <= srcBuffer.Length);

        uint line = GetCacheLine(blockId);
        BlockCacheNode[] cacheLine = cache[line];
        ulong sectorId = BlockToSectorId(blockId);

        Monitor.Enter(cacheLine);

        int nodeIndex;
        CandidateResult cr;
        for (; ; )
        {
            cr = GetCandidateNode(cacheLine, cacheTicks[line], sectorId, out nodeIndex);
            if (cr == CandidateResult.NodeBlocked)
            {
                Monitor.Wait(cacheLine);
                continue;
            }

            if (cr == CandidateResult.CacheLineBlocked)
            {
                blockWriter.WakeUp();
                _ = Monitor.Wait(cacheLine, CacheLineBlockedRetryMs);
                continue;
            }

            break;
        }

        byte[] blockData = cacheLine[nodeIndex].Acquire();
        bool enqueueBlock = !cacheLine[nodeIndex].EnqueuedForWrite;
        if (enqueueBlock)
        {
            cacheLine[nodeIndex].MarkEnqueuedForWrite(true);
        }

        cacheLine[nodeIndex].AcquiredSetSectorId(sectorId);
        Buffer.BlockCopy(srcBuffer, srcOffset, blockData, 0, (int)BytesPerBlock);
        cacheLine[nodeIndex].Release(blockData, NodeState.Dirty, cacheTicks[line]++);

        Monitor.PulseAll(cacheLine);
        Monitor.Exit(cacheLine);

        if (enqueueBlock)
        {
            blockWriter.Enqueue(this, sectorId, nodeIndex);
        }
    }

    internal void ZeroBlock(uint blockId)
    {
        uint line = GetCacheLine(blockId);
        BlockCacheNode[] cacheLine = cache[line];
        ulong sectorId = BlockToSectorId(blockId);

        Monitor.Enter(cacheLine);

        int nodeIndex;
        CandidateResult cr;
        for (; ; )
        {
            cr = GetCandidateNode(cacheLine, cacheTicks[line], sectorId, out nodeIndex);
            if (cr == CandidateResult.NodeBlocked)
            {
                Monitor.Wait(cacheLine);
                continue;
            }

            if (cr == CandidateResult.CacheLineBlocked)
            {
                blockWriter.WakeUp();
                _ = Monitor.Wait(cacheLine, CacheLineBlockedRetryMs);
                continue;
            }

            break;
        }

        byte[] blockData = cacheLine[nodeIndex].Acquire();
        bool enqueueBlock = !cacheLine[nodeIndex].EnqueuedForWrite;
        if (enqueueBlock)
        {
            cacheLine[nodeIndex].MarkEnqueuedForWrite(true);
        }

        cacheLine[nodeIndex].AcquiredSetSectorId(sectorId);
        Array.Clear(blockData, 0, (int)BytesPerBlock);
        cacheLine[nodeIndex].Release(blockData, NodeState.Dirty, cacheTicks[line]++);

        Monitor.PulseAll(cacheLine);
        Monitor.Exit(cacheLine);

        if (enqueueBlock)
        {
            blockWriter.Enqueue(this, sectorId, nodeIndex);
        }
    }

    byte[] IBlockWriterUser.GetDataForWrite(ulong sectorId, int cookie)
    {
        uint line = GetCacheLine(SectorToBlockId(sectorId));
        BlockCacheNode[] cacheLine = cache[line];

        Monitor.Enter(cacheLine);
        try
        {
            int nodeIndex = cookie;
            Debug.Assert(nodeIndex >= 0 && nodeIndex < cacheLine.Length);
            Debug.Assert(cacheLine[nodeIndex].SectorId == sectorId);
            Debug.Assert(cacheLine[nodeIndex].State is NodeState.Dirty or NodeState.DirtyBorrowed);

            while (cacheLine[nodeIndex].State == NodeState.DirtyBorrowed)
            {
                Monitor.Wait(cacheLine);
            }

            byte[] blockData = cacheLine[nodeIndex].Acquire();
            cacheLine[nodeIndex].AcquiredTransition(NodeState.WritePending, cacheTicks[line]++);
            return blockData;
        }
        finally
        {
            Monitor.Exit(cacheLine);
        }
    }

    bool IBlockWriterUser.TryGetDataForWrite(ulong sectorId, int cookie, out byte[]? buffer)
    {
        uint line = GetCacheLine(SectorToBlockId(sectorId));
        BlockCacheNode[] cacheLine = cache[line];

        Monitor.Enter(cacheLine);
        try
        {
            int nodeIndex = cookie;
            Debug.Assert(nodeIndex >= 0 && nodeIndex < cacheLine.Length);
            Debug.Assert(cacheLine[nodeIndex].SectorId == sectorId);
            Debug.Assert(cacheLine[nodeIndex].State is NodeState.Dirty or NodeState.DirtyBorrowed);

            if (cacheLine[nodeIndex].State == NodeState.DirtyBorrowed)
            {
                buffer = null;
                return false;
            }

            buffer = cacheLine[nodeIndex].Acquire();
            cacheLine[nodeIndex].AcquiredTransition(NodeState.WritePending, cacheTicks[line]++);
            return true;
        }
        finally
        {
            Monitor.Exit(cacheLine);
        }
    }

    void IBlockWriterUser.WriteComplete(ulong sectorId, byte[] blockData, int cookie)
    {
        uint line = GetCacheLine(SectorToBlockId(sectorId));
        BlockCacheNode[] cacheLine = cache[line];

        Monitor.Enter(cacheLine);
        try
        {
            int nodeIndex = cookie;
            Debug.Assert(nodeIndex >= 0 && nodeIndex < cacheLine.Length);
            Debug.Assert(cacheLine[nodeIndex].SectorId == sectorId);
            Debug.Assert(cacheLine[nodeIndex].State == NodeState.WritePending);

            cacheLine[nodeIndex].MarkEnqueuedForWrite(false);
            cacheLine[nodeIndex].Release(blockData, NodeState.Clean, cacheTicks[line]++);
            Monitor.PulseAll(cacheLine);
        }
        finally
        {
            Monitor.Exit(cacheLine);
        }
    }

    // Port extension (no .sg counterpart): undo WritePending after a failed disk write, keeping the data Dirty.
    void IBlockWriterUser.WriteFailed(ulong sectorId, byte[] blockData, int cookie, bool keepEnqueued)
    {
        uint line = GetCacheLine(SectorToBlockId(sectorId));
        BlockCacheNode[] cacheLine = cache[line];

        Monitor.Enter(cacheLine);
        try
        {
            int nodeIndex = cookie;
            Debug.Assert(nodeIndex >= 0 && nodeIndex < cacheLine.Length);
            Debug.Assert(cacheLine[nodeIndex].SectorId == sectorId);
            Debug.Assert(cacheLine[nodeIndex].State == NodeState.WritePending);

            cacheLine[nodeIndex].MarkEnqueuedForWrite(keepEnqueued);
            cacheLine[nodeIndex].Release(blockData, NodeState.Dirty, cacheTicks[line]++);
            Monitor.PulseAll(cacheLine);
        }
        finally
        {
            Monitor.Exit(cacheLine);
        }
    }

    void IBlockWriterUser.ClearEnqueuedForWrite(ulong sectorId, int cookie)
    {
        uint line = GetCacheLine(SectorToBlockId(sectorId));
        BlockCacheNode[] cacheLine = cache[line];

        Monitor.Enter(cacheLine);
        try
        {
            int nodeIndex = cookie;
            if (nodeIndex >= 0 && nodeIndex < cacheLine.Length && cacheLine[nodeIndex].SectorId == sectorId)
            {
                cacheLine[nodeIndex].MarkEnqueuedForWrite(false);
            }
        }
        finally
        {
            Monitor.Exit(cacheLine);
        }
    }

    // Port extension (no .sg counterpart): re-queue Dirty blocks that fell off the write queue after failures.
    internal void RequeueUnqueuedDirtyBlocks()
    {
        List<(ulong SectorId, int NodeIndex)>? toEnqueue = null;
        for (int line = 0; line < cache.Length; line++)
        {
            BlockCacheNode[] cacheLine = cache[line];
            Monitor.Enter(cacheLine);
            try
            {
                for (int i = 0; i < cacheLine.Length; i++)
                {
                    if (cacheLine[i].State == NodeState.Dirty && !cacheLine[i].EnqueuedForWrite)
                    {
                        cacheLine[i].MarkEnqueuedForWrite(true);
                        toEnqueue ??= [];
                        toEnqueue.Add((cacheLine[i].SectorId, i));
                    }
                }
            }
            finally
            {
                Monitor.Exit(cacheLine);
            }
        }

        if (toEnqueue is not null)
        {
            foreach ((ulong sectorId, int nodeIndex) in toEnqueue)
            {
                _ = blockWriter.Enqueue(this, sectorId, nodeIndex);
            }
        }
    }

    // Original bug (BlockCache.sg:898): the check was "!= Unused && != Clean" written as "== Unused && == Clean",
    // which could never be true, so dirty blocks at unmount were never detected.
    internal void ValidateAllClean()
    {
        for (int line = 0; line < cache.Length; line++)
        {
            BlockCacheNode[] bcns = cache[line];
            for (int i = 0; i < bcns.Length; i++)
            {
                if (bcns[i].State is not NodeState.Unused and not NodeState.Clean)
                {
                    string message =
                        $"BlockCache ({cacheName}) node[{line}][{i}] (sectorId {bcns[i].SectorId}) is not clean: {bcns[i].State}.";
                    FatTrace.Log(FatTraceLevel.Error, message);
                    throw new InvalidOperationException(message);
                }
            }
        }
    }

    private static void SizeCache(BlockCacheConfiguration config, out uint stride, out uint associativity)
    {
        ulong maxBlocks64 = config.MaxCacheKb * 1024UL / config.BytesPerBlock;
        uint maxBlocks = maxBlocks64 > config.TotalBlocks ? config.TotalBlocks : (uint)maxBlocks64;

        if (maxBlocks == 0)
        {
            stride = 1;
            associativity = 1;
        }
        else
        {
            stride = 0;
            associativity = 64;
            while (stride == 0)
            {
                associativity /= 2;
                stride = maxBlocks / associativity;
            }
        }
    }
}

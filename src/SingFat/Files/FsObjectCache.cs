// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/FsObjectCache.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Diagnostics;
using SingFat.Diagnostics;

namespace SingFat.Files;

/// <summary>
/// Port of Singularity's LRU + hash-chained cache for recently closed FsObjects.
/// </summary>
internal sealed class FsObjectCache
{
    private sealed class FsoNode
    {
        private const int ColorBit = 0x40000000;
        private const int InvalidBit = 0x20000000;
        private const int MaskBits = ColorBit | InvalidBit;

        internal FsoNode? HashPrev;
        internal FsoNode? HashNext;
        internal FsoNode LruPrev;
        internal FsoNode LruNext;

        private int firstCluster = InvalidBit;

        internal FsoNode()
        {
            HashPrev = this;
            HashNext = this;
            LruPrev = this;
            LruNext = this;
        }

        internal void Assign(int cluster, FsObject obj)
        {
            firstCluster = cluster & ~MaskBits;
            FsObject = obj;
        }

        internal void Invalidate()
        {
            firstCluster |= InvalidBit;
            FsObject = null;
        }

        internal int FirstCluster => firstCluster & ~MaskBits;

        internal FsObject? FsObject { get; private set; }

        internal bool Color
        {
            get => (firstCluster & ColorBit) != 0;
            set
            {
                if (value)
                {
                    firstCluster |= ColorBit;
                }
                else
                {
                    firstCluster &= ~ColorBit;
                }
            }
        }
    }

    private readonly Lock cacheLock = new();
    private readonly FsoNode freeSentinel;
    private readonly FsoNode lruSentinel;
    private readonly FsoNode[] hashSentinels;
    private readonly uint capacity;
    private readonly uint hashChainCount;

    internal FsObjectCache(uint capacity)
    {
        this.capacity = capacity;
        lruSentinel = new FsoNode();

        hashChainCount = ComputeHashChainCount(capacity);
        hashSentinels = new FsoNode[hashChainCount];
        for (uint i = 0; i < hashChainCount; i++)
        {
            hashSentinels[i] = new FsoNode();
        }

        freeSentinel = new FsoNode();
        for (uint i = 0; i < capacity; i++)
        {
            var tmp = new FsoNode();
            FsoNode lruNext = freeSentinel.LruNext;
            tmp.LruPrev = freeSentinel;
            tmp.LruNext = lruNext;
            freeSentinel.LruNext = tmp;
            lruNext.LruPrev = tmp;
        }

        lock (cacheLock)
        {
            LockedAssertConsistent();
        }
    }

    internal int Capacity => (int)capacity;

    [ExcludeFromMethodTrace]
    internal int GetCount()
    {
        lock (cacheLock)
        {
            int count = 0;
            FsoNode current = lruSentinel.LruNext;
            while (current != lruSentinel)
            {
                count++;
                current = current.LruNext;
            }

            return count;
        }
    }

    [ExcludeFromMethodTrace]
    internal List<FsObject> Snapshot()
    {
        lock (cacheLock)
        {
            List<FsObject> items = [];
            FsoNode current = lruSentinel.LruNext;
            while (current != lruSentinel)
            {
                if (current.FsObject is not null)
                {
                    items.Add(current.FsObject);
                }

                current = current.LruNext;
            }

            return items;
        }
    }

    private static uint ComputeHashChainCount(uint capacity)
    {
        const int Log2TypicalChainLength = 4;
        uint n = 1u << Log2TypicalChainLength;
        while (n < capacity)
        {
            n <<= 1;
        }

        return n >> Log2TypicalChainLength;
    }

    private int GetHashChain(int firstCluster) => firstCluster % (int)hashChainCount;

    private void HashTableInsert(FsoNode hashSentinel, FsoNode node)
    {
        FsoNode hashNext = hashSentinel.HashNext!;
        node.HashNext = hashNext;
        node.HashPrev = hashSentinel;
        hashSentinel.HashNext = node;
        hashNext.HashPrev = node;

        FsoNode lruNext = lruSentinel.LruNext;
        node.LruNext = lruNext;
        node.LruPrev = lruSentinel;
        lruSentinel.LruNext = node;
        lruNext.LruPrev = node;
    }

    private static void HashTableRemove(FsoNode node)
    {
        FsoNode hashNext = node.HashNext!;
        FsoNode hashPrev = node.HashPrev!;
        hashPrev.HashNext = hashNext;
        hashNext.HashPrev = hashPrev;

        node.HashNext = null;
        node.HashPrev = null;

        FsoNode lruNext = node.LruNext;
        FsoNode lruPrev = node.LruPrev;
        lruNext.LruPrev = lruPrev;
        lruPrev.LruNext = lruNext;
        node.LruNext = node;
        node.LruPrev = node;
    }

    private void AddFsoNodeToFreeList(FsoNode node)
    {
        FsoNode lruNext = freeSentinel.LruNext;
        node.LruNext = lruNext;
        node.LruPrev = freeSentinel;
        freeSentinel.LruNext = node;
        lruNext.LruPrev = node;
    }

    private FsoNode GetFsoNodeFromFreeList()
    {
        FsoNode n = freeSentinel.LruNext;
        FsoNode lruNext = n.LruNext;
        FsoNode lruPrev = n.LruPrev;
        lruNext.LruPrev = lruPrev;
        lruPrev.LruNext = lruNext;
        return n;
    }

    private void MoveLruToFreeList()
    {
        FsoNode lru = lruSentinel.LruPrev;

        FsoNode hashNext = lru.HashNext!;
        FsoNode hashPrev = lru.HashPrev!;
        hashNext.HashPrev = hashPrev;
        hashPrev.HashNext = hashNext;
        lru.HashNext = null;
        lru.HashPrev = null;

        FsoNode lruNext = lru.LruNext;
        FsoNode lruPrev = lru.LruPrev;
        lruPrev.LruNext = lruNext;
        lruNext.LruPrev = lruPrev;

        lru.Invalidate();
        AddFsoNodeToFreeList(lru);
    }

    private bool FreeListIsEmpty => freeSentinel.LruNext == freeSentinel;

    internal void Add(int firstCluster, FsObject fsObject)
    {
        if (capacity == 0)
        {
            return;
        }

        lock (cacheLock)
        {
            LockedAssertConsistent();
            LockedAssertExpectPresent(firstCluster, false);

            int chain = GetHashChain(firstCluster);
            FsoNode sentinel = hashSentinels[chain];

            if (FreeListIsEmpty)
            {
                MoveLruToFreeList();
            }

            FsoNode current = GetFsoNodeFromFreeList();
            current.Assign(firstCluster, fsObject);
            HashTableInsert(sentinel, current);

            LockedAssertConsistent();
            LockedAssertExpectPresent(firstCluster, true);
        }
    }

    internal FsObject? Get(int firstCluster)
    {
        if (capacity == 0)
        {
            return null;
        }

        FsObject? found = null;
        lock (cacheLock)
        {
            LockedAssertConsistent();

            int chain = GetHashChain(firstCluster);
            FsoNode sentinel = hashSentinels[chain];
            FsoNode current = sentinel.HashNext!;
            while (current != sentinel)
            {
                if (current.FirstCluster == firstCluster)
                {
                    found = current.FsObject;
                    HashTableRemove(current);
                    current.Invalidate();
                    AddFsoNodeToFreeList(current);
                    break;
                }

                current = current.HashNext!;
            }

            LockedAssertConsistent();
            LockedAssertExpectPresent(firstCluster, false);
        }

        return found;
    }

    [Conditional("DEBUG")]
    private static void LockedAssertChainConsistent(FsoNode sentinel)
    {
        FsoNode current = sentinel.HashNext!;
        while (current != sentinel)
        {
            Debug.Assert(!current.Color);
            current.Color = true;
            current = current.HashNext!;
        }

        current = current.HashPrev!;
        while (current != sentinel)
        {
            Debug.Assert(current.Color);
            current.Color = false;
            current = current.HashPrev!;
        }
    }

    [Conditional("DEBUG")]
    private static void LockedAssertListConsistent(FsoNode sentinel)
    {
        FsoNode current = sentinel.LruNext;
        while (current != sentinel)
        {
            Debug.Assert(!current.Color);
            current.Color = true;
            current = current.LruNext;
        }

        current = current.LruPrev;
        while (current != sentinel)
        {
            Debug.Assert(current.Color);
            current.Color = false;
            current = current.LruPrev;
        }
    }

    [Conditional("DEBUG")]
    private void LockedAssertConsistent()
    {
        for (int i = 0; i < hashChainCount; i++)
        {
            LockedAssertChainConsistent(hashSentinels[i]);
        }

        LockedAssertListConsistent(freeSentinel);
        LockedAssertListConsistent(lruSentinel);
    }

    [Conditional("DEBUG")]
    private void LockedAssertExpectPresent(int firstCluster, bool isPresent)
    {
        FsoNode current = lruSentinel.LruNext;
        bool found = false;
        while (current != lruSentinel && !found)
        {
            found = firstCluster == current.FirstCluster;
            current = current.LruNext;
        }

        Debug.Assert(found == isPresent);
    }
}

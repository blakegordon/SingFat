// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Fat16.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Buffers.Binary;
using System.Diagnostics;
using SingFat.Cache;
using SingFat.Diagnostics;
using SingFat.OnDisk;

namespace SingFat.Allocation;

/// <summary>
/// Port of Singularity's FAT16 allocation table implementation.
/// </summary>
internal sealed class Fat16(BlockCache theBlockCache, BpbSummary theBpbSummary) : Fat
{
    private readonly Fat16Internal fatInternal = new(theBlockCache, theBpbSummary);

    internal override bool AllocateChain(
        int hintClusterArea,
        int targetLength,
        out int allocStart,
        out int allocLength) =>
        fatInternal.AllocateChain(hintClusterArea, targetLength, out allocStart, out allocLength);

    internal override void FreeChain(int startCluster) =>
        fatInternal.FreeChain(startCluster);

    internal override bool GrowChain(
        BlockIndex index,
        int requestedExtensionLength,
        out int actualExtensionLength) =>
        fatInternal.GrowChain(index, requestedExtensionLength, out actualExtensionLength);

    internal override void TruncateChain(BlockIndex index, int lengthInClusters) =>
        fatInternal.TruncateChain(index, lengthInClusters);

    internal override void PopulateIndex(BlockIndex index, int firstCluster) =>
        fatInternal.PopulateIndex(index, firstCluster);

    internal override bool CleanShutdown
    {
        get => fatInternal.CleanShutdown;
        set => fatInternal.CleanShutdown = value;
    }

    internal override bool HardError
    {
        get => fatInternal.HardError;
        set => fatInternal.HardError = value;
    }

    internal override int TotalClusters => fatInternal.TotalClusters;

    internal override int FreeClusters => fatInternal.FreeClusters;

    internal override int EndOfChain => Fat16Internal.EndOfChain;

    internal override int BadCluster => Fat16Internal.BadCluster;

    private sealed class Fat16Internal
    {
        private const int CleanShutdownMask = 0x8000;
        private const int HardErrorMask = 0x4000;
        private const int UnallocatedMarker = 0x0000;
        private const int EndOfChainMarker = 0xffff;
        private const int EndOfChainMinimum = 0xfff8;
        private const int BadClusterMarker = 0xfff7;
        private const int MaxClusters = 0xfff7;
        private const int ReservedClusters = 2;
        private const int EntryBytes = 2;

        private readonly Lock fatLock = new();
        private readonly BlockCache blockCache;
        private readonly BpbSummary bpbSummary;
        private readonly Bitmap bitmap;
        private uint preferredFat;

        internal Fat16Internal(BlockCache theBlockCache, BpbSummary theBpbSummary)
        {
            Debug.Assert(theBpbSummary.Version == FatVersion.Fat16);
            Debug.Assert(theBpbSummary.SectorsPerFat >= 1);
            Debug.Assert(theBpbSummary.NumberOfFats >= 1);
            Debug.Assert(theBpbSummary.ClusterCount >= 1);

            blockCache = theBlockCache;
            bpbSummary = theBpbSummary;
            preferredFat = 0;
            bitmap = new Bitmap((int)theBpbSummary.ClusterCount + ReservedClusters);
            InitializeBitmap(preferredFat);
        }

        internal bool CleanShutdown
        {
            get
            {
                GetNext(1, out int next);
                return (next & CleanShutdownMask) == CleanShutdownMask;
            }
            set
            {
                GetNext(1, out int next);
                int repl = value ? (next | CleanShutdownMask) : (next & ~CleanShutdownMask);
                if (repl != next)
                {
                    SetNext(1, repl);
                }
            }
        }

        internal bool HardError
        {
            get
            {
                GetNext(1, out int next);
                return (next & HardErrorMask) == HardErrorMask;
            }
            set
            {
                GetNext(1, out int next);
                int repl = value ? (next | HardErrorMask) : (next & ~HardErrorMask);
                if (repl != next)
                {
                    SetNext(1, repl);
                }
            }
        }

        internal int TotalClusters => (int)bpbSummary.ClusterCount + ReservedClusters;

        internal int FreeClusters => bitmap.FreeCount;

        internal static int EndOfChain => EndOfChainMarker;

        internal static int BadCluster => BadClusterMarker;

        private int GetSector(uint fat, int cluster)
        {
            int byteOffset = EntryBytes * cluster;
            return (int)bpbSummary.FirstFatSector +
                   (int)(fat * bpbSummary.SectorsPerFat) +
                   (byteOffset / (int)bpbSummary.BytesPerSector);
        }

        private int GetEntriesPerSector() => (int)bpbSummary.BytesPerSector / EntryBytes;

        private void ValidateClusterAssignment(int cluster, ushort oldValue, ushort newValue)
        {
            if (cluster < ReservedClusters)
            {
                if (cluster == 1)
                {
                    const int ignoreMask = CleanShutdownMask | HardErrorMask;
                    Debug.Assert((oldValue & ~ignoreMask) == (newValue & ~ignoreMask));
                }

                return;
            }

            if (oldValue is >= EndOfChainMinimum and < EndOfChainMarker)
            {
                oldValue = EndOfChainMarker;
            }

            Debug.Assert(oldValue < TotalClusters || oldValue == BadCluster || oldValue == EndOfChainMarker);
            Debug.Assert(newValue < TotalClusters || newValue == BadCluster || newValue == EndOfChainMarker);
        }

        private void InitializeBitmap(uint fat)
        {
            int startSector = GetSector(fat, 0);
            int endSector = startSector + (int)bpbSummary.SectorsPerFat;
            int clustersPerSector = GetEntriesPerSector();

            int cluster = 0;
            for (int sector = startSector; sector != endSector; sector++)
            {
                byte[] buffer = blockCache.BeginQuickBlockOperation((uint)sector);
                int n = Math.Min(clustersPerSector, TotalClusters - cluster);

                for (int i = 0; i < n; i++, cluster++)
                {
                    ushort v = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(i * EntryBytes));
                    if (v != UnallocatedMarker)
                    {
                        bitmap.Allocate(cluster, 1, out int aStart, out int aLength);
                        Debug.Assert(aStart == cluster);
                        Debug.Assert(aLength == 1);
                    }
                }

                blockCache.EndQuickBlockOperation((uint)sector, buffer, false);
            }

            for (int i = 0; i < ReservedClusters; i++)
            {
                if (bitmap.GetFirstSetBitFrom(i) != i)
                {
                    bitmap.Allocate(i, 1, out int aStart, out int aLength);
                    Debug.Assert(aStart == i);
                    Debug.Assert(aLength == 1);
                }
            }
        }

        internal bool GrowChain(BlockIndex index, int clustersToAdd, out int clustersAdded)
        {
            Debug.Assert(index.Count > 0);
            Debug.Assert(clustersToAdd > 0);

            if (clustersToAdd > Bitmap.MaxAllocationLength)
            {
                clustersToAdd = Bitmap.MaxAllocationLength;
            }

            lock (fatLock)
            {
                bool ok = index.Lookup(index.Count - 1, out int tail);
                Debug.Assert(ok);

                if (LockedAllocateChain(tail, clustersToAdd, index, out int newTailStart, out clustersAdded))
                {
                    SetNext(tail, newTailStart);
                    if (FatTrace.IsEnabled(FatTraceLevel.Debug))
                    {
                        FatTrace.Log(FatTraceLevel.Debug, $"Fat16: grew chain from tail {tail} by {clustersAdded} clusters starting at {newTailStart}.");
                    }

                    return true;
                }

                return false;
            }
        }

        internal bool AllocateChain(int hintStart, int length, out int allocStart, out int allocLength)
        {
            Debug.Assert(hintStart >= 0);
            Debug.Assert(length > 0);

            if (length > Bitmap.MaxAllocationLength)
            {
                length = Bitmap.MaxAllocationLength;
            }

            lock (fatLock)
            {
                bool ok = LockedAllocateChain(hintStart, length, null, out allocStart, out allocLength);
                if (ok && FatTrace.IsEnabled(FatTraceLevel.Debug))
                {
                    FatTrace.Log(FatTraceLevel.Debug, $"Fat16: allocated chain start={allocStart}, length={allocLength}.");
                }

                return ok;
            }
        }

        private bool LockedAllocateChain(
            int tail,
            int clustersToAdd,
            BlockIndex? index,
            out int chainHead,
            out int chainLength)
        {
            chainHead = tail;
            chainLength = 0;
            int chainTail = tail;
            int request = Math.Min(Bitmap.MaxAllocationLength, clustersToAdd);

            while (request != 0)
            {
                if (bitmap.Allocate(chainTail, request, out int allocStart, out int allocLength))
                {
                    LockedWriteChain(allocStart, allocLength);
                    index?.Append(allocStart, allocLength);

                    if (chainLength == 0)
                    {
                        chainHead = allocStart;
                    }
                    else
                    {
                        SetNext(chainTail, allocStart);
                    }

                    chainTail = allocStart + allocLength - 1;
                    chainLength += allocLength;
                    request = Math.Min(Bitmap.MaxAllocationLength, clustersToAdd - chainLength);
                }
                else
                {
                    request /= 2;
                }
            }

            return chainLength > 0;
        }

        private void LockedWriteChain(int chainStart, int chainLength)
        {
            for (uint i = 0; i < bpbSummary.NumberOfFats; i++)
            {
                LockedWriteChainInFat(i, chainStart, chainLength);
            }
        }

        private void LockedWriteChainInFat(uint fat, int chainStart, int chainLength)
        {
            Debug.Assert(chainStart >= ReservedClusters && chainStart < TotalClusters);
            Debug.Assert(chainStart + chainLength <= TotalClusters);
            Debug.Assert(chainLength != 0);

            int entriesPerSector = GetEntriesPerSector();
            ushort lastMarker = EndOfChainMarker;
            int entryStart = chainStart % entriesPerSector;

            if (entryStart + chainLength > entriesPerSector)
            {
                int skip = entriesPerSector - entryStart;
                LockedWriteChainInFat(fat, chainStart + skip, chainLength - skip);
                chainLength = skip;
                Debug.Assert(chainStart + skip < MaxClusters);
                lastMarker = (ushort)(chainStart + skip);
                Debug.Assert(lastMarker % entriesPerSector == 0);
            }

            int sector = GetSector(fat, chainStart);
            byte[] blockData = blockCache.BeginQuickBlockOperation((uint)sector);

            for (int i = 0; i < chainLength - 1; i++)
            {
                int offset = EntryBytes * (entryStart + i);
                ushort oldCluster = BinaryPrimitives.ReadUInt16LittleEndian(blockData.AsSpan(offset));
                ushort newCluster = (ushort)(chainStart + i + 1);
                ValidateClusterAssignment(chainStart + i, oldCluster, newCluster);
                BinaryPrimitives.WriteUInt16LittleEndian(blockData.AsSpan(offset), newCluster);
            }

            int entryEnd = entryStart + chainLength - 1;
            int endOffset = EntryBytes * entryEnd;
            ushort oldEnd = BinaryPrimitives.ReadUInt16LittleEndian(blockData.AsSpan(endOffset));
            ValidateClusterAssignment(chainStart + chainLength - 1, oldEnd, lastMarker);
            BinaryPrimitives.WriteUInt16LittleEndian(blockData.AsSpan(endOffset), lastMarker);

            blockCache.EndQuickBlockOperation((uint)sector, blockData, true);
        }

        internal void TruncateChain(BlockIndex index, int clusterLength)
        {
            Debug.Assert(clusterLength >= 0 && clusterLength <= index.Count);
            if (clusterLength == index.Count)
            {
                return;
            }

            if (clusterLength == 0)
            {
                bool ok = index.Lookup(0, out int headCluster);
                Debug.Assert(ok);
                FreeChain(headCluster);
                index.TruncateToLength(clusterLength);
                return;
            }

            bool okTail = index.Lookup(clusterLength - 1, out int newTail);
            Debug.Assert(okTail);
            bool okZap = index.Lookup(clusterLength, out int zap);
            Debug.Assert(okZap);

            lock (fatLock)
            {
                SetNext(newTail, EndOfChainMarker);
                LockedFreeChain(zap);
            }

            index.TruncateToLength(clusterLength);
        }

        internal void FreeChain(int startCluster)
        {
            Debug.Assert(startCluster is >= ReservedClusters and < MaxClusters);
            lock (fatLock)
            {
                if (FatTrace.IsEnabled(FatTraceLevel.Debug))
                {
                    FatTrace.Log(FatTraceLevel.Debug, $"Fat16: freeing chain starting at {startCluster}.");
                }

                LockedFreeChain(startCluster);
            }
        }

        private void LockedFreeChain(int startCluster)
        {
            Debug.Assert(startCluster is >= ReservedClusters and < MaxClusters);
            bool updateBitmap = true;
            for (uint i = 0; i < bpbSummary.NumberOfFats; i++)
            {
                LockedFreeChainInFat(i, startCluster, updateBitmap);
                updateBitmap = false;
            }
        }

        private void LockedFreeChainInFat(uint fat, int cluster, bool updateBitmap)
        {
            Debug.Assert(cluster is >= ReservedClusters and < MaxClusters);
            int sector = GetSector(fat, cluster);
            int entriesPerSector = GetEntriesPerSector();

            byte[] blockData = blockCache.BeginQuickBlockOperation((uint)sector);
            long remaining = TotalClusters;

            for (; ; )
            {
                int byteOffset = EntryBytes * (cluster % entriesPerSector);
                ushort oldValue = BinaryPrimitives.ReadUInt16LittleEndian(blockData.AsSpan(byteOffset));
                const ushort newValue = UnallocatedMarker;

                ValidateClusterAssignment(cluster, oldValue, newValue);
                BinaryPrimitives.WriteUInt16LittleEndian(blockData.AsSpan(byteOffset), newValue);

                if (updateBitmap)
                {
                    bitmap.Free(cluster, 1);
                }

                cluster = oldValue;
                if (cluster >= MaxClusters)
                {
                    break;
                }

                // Port addition: stop on corrupt links or cycles (see Fat32.LockedFreeChainInFat).
                if (cluster < ReservedClusters || cluster >= TotalClusters || --remaining <= 0)
                {
                    FatTrace.Log(FatTraceLevel.Error, $"Fat16: corrupt cluster chain (next={cluster}); stopping free.");
                    break;
                }

                int nextSector = GetSector(fat, cluster);
                if (nextSector != sector)
                {
                    blockCache.EndQuickBlockOperation((uint)sector, blockData, true);
                    sector = nextSector;
                    blockData = blockCache.BeginQuickBlockOperation((uint)sector);
                }
            }

            blockCache.EndQuickBlockOperation((uint)sector, blockData, true);
        }

        private void PopulateIndexFromFat(uint fat, BlockIndex index, int firstCluster)
        {
            Debug.Assert(firstCluster >= ReservedClusters);
            Debug.Assert(index.Count == 0);

            int cluster = firstCluster;
            int sector = GetSector(fat, cluster);
            int entriesPerSector = GetEntriesPerSector();

            byte[] blockData = blockCache.BeginQuickBlockOperation((uint)sector);
            long remaining = TotalClusters;

            for (; ; )
            {
                index.Append(cluster);

                int byteOffset = EntryBytes * (cluster % entriesPerSector);
                cluster = BinaryPrimitives.ReadUInt16LittleEndian(blockData.AsSpan(byteOffset));
                if (cluster is < ReservedClusters or >= MaxClusters)
                {
                    break;
                }

                // Port addition: guard against out-of-range links and cycles in a damaged FAT.
                if (cluster >= TotalClusters || --remaining <= 0)
                {
                    FatTrace.Log(FatTraceLevel.Error, $"Fat16: corrupt cluster chain from {firstCluster} (next={cluster}).");
                    break;
                }

                int nextSector = GetSector(fat, cluster);
                if (nextSector != sector)
                {
                    blockCache.EndQuickBlockOperation((uint)sector, blockData, false);
                    sector = nextSector;
                    blockData = blockCache.BeginQuickBlockOperation((uint)sector);
                }
            }

            blockCache.EndQuickBlockOperation((uint)sector, blockData, false);
        }

        internal void PopulateIndex(BlockIndex index, int firstCluster) =>
            PopulateIndexFromFat(preferredFat, index, firstCluster);

        private bool GetNext(int cluster, out int next)
        {
            Debug.Assert(cluster < TotalClusters);

            for (uint i = 0; i < bpbSummary.NumberOfFats; i++)
            {
                try
                {
                    GetNextInFat(preferredFat, cluster, out next);
                    return true;
                }
                catch (IOException ex)
                {
                    FatTrace.Log(FatTraceLevel.Warning, $"Fat16: read error on FAT {preferredFat} for cluster {cluster}: {ex.Message}");
                    preferredFat = (preferredFat + 1) % bpbSummary.NumberOfFats;
                }
            }

            next = 0;
            return false;
        }

        private void GetNextInFat(uint fat, int cluster, out int next)
        {
            int entriesPerSector = GetEntriesPerSector();
            int sector = GetSector(fat, cluster);

            byte[] blockData = blockCache.BeginQuickBlockOperation((uint)sector);
            int offset = EntryBytes * (cluster % entriesPerSector);
            next = BinaryPrimitives.ReadUInt16LittleEndian(blockData.AsSpan(offset));
            blockCache.EndQuickBlockOperation((uint)sector, blockData, false);

            if (cluster >= ReservedClusters && next >= EndOfChainMinimum)
            {
                next = EndOfChainMarker;
            }
        }

        private void SetNext(int cluster, int next)
        {
            Debug.Assert(cluster < TotalClusters);
            Debug.Assert(
                next < TotalClusters ||
                next is >= BadClusterMarker and <= EndOfChainMarker ||
                cluster < ReservedClusters);

            for (uint i = 0; i < bpbSummary.NumberOfFats; i++)
            {
                SetNextInFat(i, cluster, next);
            }
        }

        private void SetNextInFat(uint fat, int cluster, int next)
        {
            int sector = GetSector(fat, cluster);
            int entryOffset = EntryBytes * (cluster % GetEntriesPerSector());

            byte[] blockData = blockCache.BeginQuickBlockOperation((uint)sector);
            ushort oldCluster = BinaryPrimitives.ReadUInt16LittleEndian(blockData.AsSpan(entryOffset));
            ushort newCluster = (ushort)next;
            ValidateClusterAssignment(cluster, oldCluster, newCluster);
            BinaryPrimitives.WriteUInt16LittleEndian(blockData.AsSpan(entryOffset), newCluster);

            blockCache.EndQuickBlockOperation((uint)sector, blockData, true);
        }
    }
}

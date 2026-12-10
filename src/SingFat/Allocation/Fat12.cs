// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Fat12.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Diagnostics;
using SingFat.Cache;
using SingFat.Diagnostics;
using SingFat.OnDisk;

namespace SingFat.Allocation;

/// <summary>
/// Port of Singularity's FAT12 allocation table implementation.
/// </summary>
internal sealed class Fat12(BlockCache theBlockCache, BpbSummary theBpbSummary) : Fat
{
    private readonly Fat12Internal fatInternal = new(theBlockCache, theBpbSummary);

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

    internal override int EndOfChain => Fat12Internal.EndOfChain;

    internal override int BadCluster => Fat12Internal.BadCluster;

    private sealed class Fat12Internal
    {
        private const int UnallocatedMarker = 0;
        private const int EndOfChainMarker = 0xfff;
        private const int EndOfChainMinimum = 0xff8;
        private const int BadClusterMarker = 0xff7;
        private const int MaxClusters = 0xff7;
        private const int ReservedClusters = 2;

        private readonly Lock fatLock = new();
        private readonly BlockCache blockCache;
        private readonly BpbSummary bpbSummary;
        private readonly Bitmap bitmap;
        private uint preferredFat;

        internal Fat12Internal(BlockCache theBlockCache, BpbSummary theBpbSummary)
        {
            Debug.Assert(theBpbSummary.Version == FatVersion.Fat12);
            Debug.Assert(theBpbSummary.SectorsPerFat >= 1);
            Debug.Assert(theBpbSummary.NumberOfFats >= 1);
            Debug.Assert(theBpbSummary.ClusterCount >= 1);

            blockCache = theBlockCache;
            bpbSummary = theBpbSummary;
            preferredFat = 0;
            bitmap = new Bitmap((int)theBpbSummary.ClusterCount + ReservedClusters);
            CleanShutdown = true;
            HardError = false;
            InitializeBitmap(preferredFat);
        }

        internal bool CleanShutdown { get; set; }

        internal bool HardError { get; set; }

        internal int TotalClusters => (int)bpbSummary.ClusterCount + ReservedClusters;

        internal int FreeClusters => bitmap.FreeCount;

        internal static int EndOfChain => EndOfChainMarker;

        internal static int BadCluster => BadClusterMarker;

        private void InitializeBitmap(uint fat)
        {
            bitmap.Allocate(0, ReservedClusters, out int allocStart, out int allocLength);
            Debug.Assert(allocStart == 0);
            Debug.Assert(allocLength == ReservedClusters);

            for (int i = ReservedClusters; i < bitmap.Length; i++)
            {
                GetNextInFat(fat, i, out int next);
                if (next != UnallocatedMarker)
                {
                    bitmap.Allocate(i, 1, out allocStart, out allocLength);
                    Debug.Assert(allocStart == i);
                    Debug.Assert(allocLength == 1);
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
                bool found = index.Lookup(index.Count - 1, out int tail);
                Debug.Assert(found);

                if (LockedAllocateChain(tail, clustersToAdd, index, out int newTailStart, out clustersAdded))
                {
                    SetNext(tail, newTailStart);
                    if (FatTrace.IsEnabled(FatTraceLevel.Debug))
                    {
                        FatTrace.Log(FatTraceLevel.Debug, $"Fat12: grew chain from tail {tail} by {clustersAdded} clusters starting at {newTailStart}.");
                    }

                    return true;
                }

                return false;
            }
        }

        internal bool AllocateChain(int hintStart, int targetLength, out int allocStart, out int allocLength)
        {
            Debug.Assert(hintStart < MaxClusters);
            Debug.Assert(targetLength > 0);

            if (targetLength > Bitmap.MaxAllocationLength)
            {
                targetLength = Bitmap.MaxAllocationLength;
            }

            lock (fatLock)
            {
                bool ok = LockedAllocateChain(hintStart, targetLength, null, out allocStart, out allocLength);
                if (ok && FatTrace.IsEnabled(FatTraceLevel.Debug))
                {
                    FatTrace.Log(FatTraceLevel.Debug, $"Fat12: allocated chain start={allocStart}, length={allocLength}.");
                }

                return ok;
            }
        }

        private static void LockedBlockIndexAppend(BlockIndex? index, int tail, int length) =>
            index?.Append(tail, length);

        private bool LockedAllocateChain(
            int tail,
            int clustersToAdd,
            BlockIndex? index,
            out int newTailStart,
            out int newTailAllocated)
        {
            Debug.Assert(clustersToAdd >= 1);
            if (!bitmap.Allocate(tail, 1, out newTailStart, out newTailAllocated))
            {
                return false;
            }

            LockedBlockIndexAppend(index, newTailStart, newTailAllocated);

            int current = newTailStart;
            while (newTailAllocated != clustersToAdd)
            {
                if (!bitmap.Allocate(current, 1, out int next, out int delta))
                {
                    break;
                }

                Debug.Assert(delta == 1);
                LockedBlockIndexAppend(index, next, delta);
                newTailAllocated++;
                SetNext(current, next);
                current = next;
            }

            SetNext(current, EndOfChainMarker);
            return true;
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
                    FatTrace.Log(FatTraceLevel.Debug, $"Fat12: freeing chain starting at {startCluster}.");
                }

                LockedFreeChain(startCluster);
            }
        }

        private void LockedFreeChain(int startCluster)
        {
            long remaining = TotalClusters;
            do
            {
                if (!GetNext(startCluster, out int nextCluster))
                {
                    break;
                }

                bitmap.Free(startCluster, 1);
                SetNext(startCluster, UnallocatedMarker);
                startCluster = nextCluster;

                // Port addition: stop on corrupt links or cycles (see Fat32.LockedFreeChainInFat).
                if (startCluster < MaxClusters &&
                    (startCluster < ReservedClusters || startCluster >= TotalClusters || --remaining <= 0))
                {
                    FatTrace.Log(FatTraceLevel.Error, $"Fat12: corrupt cluster chain (next={startCluster}); stopping free.");
                    break;
                }
            } while (startCluster < MaxClusters);
        }

        internal void PopulateIndex(BlockIndex index, int firstCluster)
        {
            Debug.Assert(firstCluster >= ReservedClusters);
            Debug.Assert(index.Count == 0);

            int totalClusters = TotalClusters;
            int cluster = firstCluster;
            int remaining = totalClusters;
            do
            {
                index.Append(cluster);
            } while (GetNext(cluster, out cluster) &&
                     cluster >= ReservedClusters &&
                     cluster < totalClusters &&
                     --remaining > 0);
        }

        private void GetNextInFat(uint fat, int cluster, out int next)
        {
            int fatOffset = cluster + (cluster / 2);
            int sectorOffset = fatOffset / (int)bpbSummary.BytesPerSector;
            int entryOffset = fatOffset % (int)bpbSummary.BytesPerSector;
            int sector = (int)(bpbSummary.FirstFatSector + (fat * bpbSummary.SectorsPerFat)) + sectorOffset;

            byte b0, b1;
            if (entryOffset == bpbSummary.BytesPerSector - 1)
            {
                byte[] blockData0 = blockCache.BeginQuickBlockOperation((uint)sector);
                b0 = blockData0[entryOffset];
                blockCache.EndQuickBlockOperation((uint)sector, blockData0, false);

                byte[] blockData1 = blockCache.BeginQuickBlockOperation((uint)sector + 1);
                b1 = blockData1[0];
                blockCache.EndQuickBlockOperation((uint)sector + 1, blockData1, false);
            }
            else
            {
                byte[] blockData = blockCache.BeginQuickBlockOperation((uint)sector);
                b0 = blockData[entryOffset];
                b1 = blockData[entryOffset + 1];
                blockCache.EndQuickBlockOperation((uint)sector, blockData, false);
            }

            GetClusterValue(cluster, b0, b1, out next);

            if (cluster >= ReservedClusters && next >= EndOfChainMinimum)
            {
                next = EndOfChainMarker;
            }
        }

        private static void GetClusterValue(int cluster, byte b0, byte b1, out int next)
        {
            int tmp = (b1 << 8) + b0;
            if ((cluster & 0x1) == 0x1)
            {
                tmp >>= 4;
            }
            else
            {
                tmp &= 0xfff;
            }

            next = tmp;
        }

        private static void SetClusterValue(int cluster, int next, ref byte b0, ref byte b1)
        {
            Debug.Assert(cluster is >= ReservedClusters and <= EndOfChainMarker && next <= EndOfChainMarker);

            if ((cluster & 0x1) == 0x1)
            {
                b0 = (byte)((b0 & 0xf) + ((next << 4) & 0xff));
                b1 = (byte)((next >> 4) & 0xff);
            }
            else
            {
                b0 = (byte)(next & 0xff);
                b1 = (byte)((b1 & 0xf0) + (next >> 8));
            }
        }

        private void SetNextInFat(uint fat, int cluster, int next)
        {
            int fatOffset = cluster + (cluster / 2);
            int sectorOffset = fatOffset / (int)bpbSummary.BytesPerSector;
            int entryOffset = fatOffset % (int)bpbSummary.BytesPerSector;
            int sector = (int)(bpbSummary.FirstFatSector + (fat * bpbSummary.SectorsPerFat)) + sectorOffset;

            if (entryOffset == bpbSummary.BytesPerSector - 1)
            {
                byte dummy = 0;

                byte[] blockData0 = blockCache.BeginQuickBlockOperation((uint)sector);
                SetClusterValue(cluster, next, ref blockData0[entryOffset], ref dummy);
                blockCache.EndQuickBlockOperation((uint)sector, blockData0, true);

                byte[] blockData1 = blockCache.BeginQuickBlockOperation((uint)sector + 1);
                SetClusterValue(cluster, next, ref dummy, ref blockData1[0]);
                blockCache.EndQuickBlockOperation((uint)sector + 1, blockData1, true);
            }
            else
            {
                byte[] blockData = blockCache.BeginQuickBlockOperation((uint)sector);
                SetClusterValue(cluster, next, ref blockData[entryOffset], ref blockData[entryOffset + 1]);
                blockCache.EndQuickBlockOperation((uint)sector, blockData, true);
            }
        }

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
                    FatTrace.Log(FatTraceLevel.Warning, $"Fat12: read error on FAT {preferredFat} for cluster {cluster}: {ex.Message}");
                    preferredFat = (preferredFat + 1) % bpbSummary.NumberOfFats;
                }
            }

            next = 0;
            return false;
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
    }
}

// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Directory.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SingFat.Allocation;
using SingFat.Cache;
using SingFat.Diagnostics;
using SingFat.Files;
using SingFat.OnDisk;
using SingFat.Volume;
using SingFat.Directories.Models;
using SingFat.Files.Models;
using SingFat.Volume.Models;

namespace SingFat.Directories;

/// <summary>
/// Port of Singularity's FAT Directory implementation (<c>Directory.sg</c>).
/// </summary>
public sealed class FatDirectory : FsObject
{
    private const int MaxDirectoryEntryLimit = 0xffff;
    internal const int EnumerationChunkSize = 1024;
    internal const uint FinalWhence = uint.MaxValue;

    private static readonly Lock RootLock = new();
    private static FatDirectory? rootDirectory;

    private readonly Lock dirLock = new();
    private readonly BlockIndex? blockIndex;
    private readonly uint startBlockId;
    private readonly uint endBlockId;
    private readonly DHashtable dirHash = new();
    private readonly Dictionary<int, FsObject> openFsObjects = [];
    private readonly Bitmap entryBitmap;

    private uint lastEntry = uint.MaxValue;
    private int shortNameSeed;

    private FatDirectory(FatDirectory parent, int shortEntryOffset, int firstCluster)
        : base(parent, shortEntryOffset)
    {
        blockIndex = new BlockIndex();
        startBlockId = uint.MaxValue;
        endBlockId = uint.MaxValue;
        entryBitmap = new Bitmap(MaxDirectoryEntryLimit);

        FatVolume.Fat.PopulateIndex(blockIndex, firstCluster);
        BuildSummaries();
    }

    private FatDirectory(BlockIndex theBlockIndex)
    {
        blockIndex = theBlockIndex;
        startBlockId = uint.MaxValue;
        endBlockId = uint.MaxValue;
        entryBitmap = new Bitmap(MaxDirectoryEntryLimit);
        BuildSummaries();
    }

    private FatDirectory(uint theStartBlockId, uint theEndBlockId)
    {
        blockIndex = null;
        startBlockId = theStartBlockId;
        endBlockId = theEndBlockId;
        entryBitmap = new Bitmap(CurrentDirectoryEntryLimit);
        BuildSummaries();
    }

    public bool IsRoot => !HasParent;

    public bool IsEmpty => dirHash.Count == 0;

    private bool UseClusterCache => FatVolume.FatVersion == FatVersion.Fat32 || !IsRoot;

    internal override int FirstCluster
    {
        get
        {
            if (UseClusterCache)
            {
                bool ok = blockIndex!.Lookup(0, out int blockId);
                Debug.Assert(ok);
                return blockId;
            }

            return 0;
        }
    }

    private int CurrentDirectoryEntryLimit =>
        UseClusterCache
            ? blockIndex!.Count * DirectoryEntriesPerBlock
            : (int)(endBlockId - startBlockId) * DirectoryEntriesPerBlock;

    private bool IsFixedSize => !UseClusterCache;

    private static bool ValidName(char[] name) =>
        name.Length > 0 &&
        !char.IsWhiteSpace(name[0]) &&
        !char.IsWhiteSpace(name[^1]) &&
        LongDirectoryEntry.ValidName(name);

    internal int DirectoryEntriesPerBlock
    {
        get
        {
            Debug.Assert(Unsafe.SizeOf<DirectoryEntry>() == DirectoryEntry.Length);
            Debug.Assert(Unsafe.SizeOf<LongDirectoryEntry>() == LongDirectoryEntry.Length);
            BlockCache bc = UseClusterCache ? FatVolume.ClusterCache : FatVolume.NonClusterCache;
            return (int)(bc.BytesPerBlock / DirectoryEntry.Length);
        }
    }

    private void BuildSummaries()
    {
        uint longEntryOffset = FinalWhence;
        int longEntriesComing = 0;
        byte longEntryChecksum = 0;
        int runningChecksum = 0;

        uint entryOffset = 0;
        int entriesPerBlock = DirectoryEntriesPerBlock;
        int blockNumber = 0;

        byte[]? current = AcquireBlock(blockNumber);
        Debug.Assert(current is not null);

        bool done = false;
        do
        {
            if (entryOffset == CurrentDirectoryEntryLimit)
            {
                break;
            }

            for (uint i = 0; i < entriesPerBlock; i++, entryOffset++)
            {
                int cOffset = (int)(i * DirectoryEntry.Length);
                ref DirectoryEntry de = ref MemoryMarshal.AsRef<DirectoryEntry>(current.AsSpan(cOffset));

                if (entryOffset == 0 && IsRoot && de.IsVolumeId)
                {
                    lastEntry = entryOffset;
                    entryBitmap.Allocate(0, 1, out _, out _);
                }

                if (de.IsFinalFreeEntry)
                {
                    lastEntry = entryOffset;
                    done = true;
                    break;
                }

                if (de.IsLongEntry)
                {
                    ref LongDirectoryEntry le = ref MemoryMarshal.AsRef<LongDirectoryEntry>(current.AsSpan(cOffset));
                    if (le.IsLastEntry)
                    {
                        longEntryOffset = entryOffset;
                        longEntryChecksum = le.Checksum;
                        longEntriesComing = le.GetNumberOfLongEntries() - 1;

                        int clen = le.GetPathComponentLength();
                        runningChecksum = le.GetDirHashCode(0, clen);
                    }
                    else if (longEntriesComing-- > 0 && le.Checksum == longEntryChecksum)
                    {
                        runningChecksum = le.GetDirHashCode(runningChecksum, LongDirectoryEntry.CharactersPerEntry);
                    }
                    else
                    {
                        longEntryOffset = FinalWhence;
                    }
                }
                else if (de.IsSelfPointer || de.IsParentPointer)
                {
                    entryBitmap.Allocate((int)entryOffset, 1, out int start, out int length);
                    Debug.Assert(start == entryOffset && length == 1);
                    Debug.Assert(entryOffset < CurrentDirectoryEntryLimit);
                }
                else if (!de.IsFreeEntry && (de.IsDirectory || de.IsFile))
                {
                    if (de.Checksum == longEntryChecksum && longEntryOffset != FinalWhence)
                    {
                        int totalEntryLength = (int)entryOffset - (int)longEntryOffset + 1;
                        entryBitmap.Allocate((int)longEntryOffset, totalEntryLength, out int start, out int length);
                        Debug.Assert(start == longEntryOffset);
                        Debug.Assert(length == totalEntryLength);
                        Debug.Assert(longEntryOffset < CurrentDirectoryEntryLimit);

                        bool success = dirHash.Insert(runningChecksum, (ushort)longEntryOffset, (ushort)totalEntryLength);
                        Debug.Assert(success);
                        success = dirHash.Insert(de.GetDirHashCode(), (ushort)longEntryOffset, (ushort)totalEntryLength);
                        Debug.Assert(success);
                    }
                    else
                    {
                        entryBitmap.Allocate((int)entryOffset, 1, out int start, out int length);
                        Debug.Assert(start == entryOffset && length == 1);
                        Debug.Assert(entryOffset < CurrentDirectoryEntryLimit);

                        bool success = dirHash.Insert(de.GetDirHashCode(), (ushort)entryOffset, 1);
                        Debug.Assert(success);
                    }

                    longEntryOffset = FinalWhence;
                }
                else
                {
                    longEntryOffset = FinalWhence;
                }
            }

            ReleaseBlock(blockNumber++, current, false);
            current = null;
        } while (!done && (current = AcquireBlock(blockNumber)) is not null);

        if (current is not null)
        {
            ReleaseBlock(blockNumber, current, false);
        }

        if (!done)
        {
            lastEntry = entryOffset;
        }
    }

    // Original bug (Directory.sg:296-311, LockedProvisionDirectory): grown directory clusters were not zeroed, so
    // stale bytes on a pre-used disk appeared after the 0x00 end marker (CHKDSK: "trailing folder entries").
    private bool LockedProvisionDirectory(int requestedEntryCount)
    {
        Debug.Assert(requestedEntryCount <= MaxDirectoryEntryLimit);
        Debug.Assert(requestedEntryCount > CurrentDirectoryEntryLimit);
        Debug.Assert(!IsFixedSize);
        Debug.Assert(blockIndex is not null);

        int oldClusterCount = blockIndex.Count;
        int entriesPerBlock = DirectoryEntriesPerBlock;
        int targetClusterCount = (requestedEntryCount + entriesPerBlock - 1) / entriesPerBlock;
        int neededClusters = targetClusterCount - oldClusterCount;

        while (neededClusters > 0)
        {
            int request = Math.Min(neededClusters, Fat.MaxAllocationLength);
            if (!FatVolume.Fat.GrowChain(blockIndex, request, out int actualClusters))
            {
                FatVolume.Fat.TruncateChain(blockIndex, oldClusterCount);
                return false;
            }

            neededClusters -= actualClusters;
        }

        // Zero every newly allocated directory cluster so stale disk bytes never appear past the 0x00 end marker.
        for (int i = oldClusterCount; i < blockIndex.Count; i++)
        {
            bool ok = blockIndex.Lookup(i, out int newCluster);
            Debug.Assert(ok);
            FatVolume.ClusterCache.ZeroBlock((uint)newCluster);
        }

        return true;
    }

    private void LockedInitializeNewDirectory(int newDirectoryCluster)
    {
        byte[] cluster = FatVolume.ClusterCache.CreateBlockAndBeginQuickOperation(
            (uint)newDirectoryCluster,
            zeroBuffer: true);

        int offset = 0;
        ref DirectoryEntry selfEntry = ref MemoryMarshal.AsRef<DirectoryEntry>(cluster.AsSpan(offset));
        selfEntry.InitializeAsSelfPointer((uint)newDirectoryCluster);
        offset += (int)DirectoryEntry.Length;

        ref DirectoryEntry parentEntry = ref MemoryMarshal.AsRef<DirectoryEntry>(cluster.AsSpan(offset));
        parentEntry.InitializeAsParentPointer(IsRoot ? 0u : (uint)FirstCluster);
        offset += (int)DirectoryEntry.Length;

        ref DirectoryEntry endEntry = ref MemoryMarshal.AsRef<DirectoryEntry>(cluster.AsSpan(offset));
        endEntry.Invalidate(true);

        FatVolume.ClusterCache.EndQuickBlockOperation((uint)newDirectoryCluster, cluster, true);
    }

    private void GenerateShortNameEntry(char[] longName, char[] shortNameEntry)
    {
        Debug.Assert(shortNameEntry.Length == DirectoryEntry.ShortNameEntryLength);

        const int SmallLimit = 11;
        for (int i = 1; i < SmallLimit; i++)
        {
            LongDirectoryEntry.WriteShortNameEntry(longName, i, shortNameEntry);
            if (!LockedFileOrDirectoryExists(shortNameEntry))
            {
                return;
            }
        }

        const int LargeLimit = 524288;
        Debug.Assert(LargeLimit + SmallLimit < LongDirectoryEntry.MaxShortNameAttempts);

        shortNameSeed++;
        int h1 = shortNameSeed * 15307 % LargeLimit;
        int h2 = (shortNameSeed * 2 % LargeLimit) + 1;

        for (int i = 0; i < LargeLimit; i++)
        {
            int j = (h1 + (i * h2)) % LargeLimit;
            LongDirectoryEntry.WriteShortNameEntry(longName, SmallLimit + j, shortNameEntry);
            if (!LockedFileOrDirectoryExists(shortNameEntry))
            {
                return;
            }
        }
    }

    private FatErrorCode LockedCreateFileOrDirectory(
        char[] longName,
        char[] shortNameEntry,
        int firstCluster,
        bool isFile)
    {
        Debug.Assert(shortNameEntry.Length == DirectoryEntry.ShortNameEntryLength);

        if (LockedFileOrDirectoryExists(longName))
        {
            return FatErrorCode.AlreadyExists;
        }

        GenerateShortNameEntry(longName, shortNameEntry);

        int cpe = LongDirectoryEntry.CharactersPerEntry;
        int entryCount = ((longName.Length + cpe - 1) / cpe) + 1;
        if (!entryBitmap.Allocate(entryCount, out int allocStart, out int allocLength))
        {
            return FatErrorCode.DirectoryFull;
        }

        Debug.Assert(allocStart + allocLength <= MaxDirectoryEntryLimit);
        Debug.Assert(allocLength == entryCount);

        int totalEntriesNeeded = Math.Min(allocStart + allocLength + 1, MaxDirectoryEntryLimit);
        if (totalEntriesNeeded > CurrentDirectoryEntryLimit)
        {
            if (IsFixedSize || !LockedProvisionDirectory(totalEntriesNeeded))
            {
                entryBitmap.Free(allocStart, allocLength);
                return FatErrorCode.DirectoryFull;
            }
        }

        int entry = allocStart;
        int entriesPerBlock = DirectoryEntriesPerBlock;
        int blockNumber = allocStart / entriesPerBlock;
        byte checksum = LongDirectoryEntry.ComputeChecksum(shortNameEntry);

        byte[] block = AcquireBlock(blockNumber)!;
        for (int k = 0; k < allocLength - 1; k++)
        {
            int offset = entry % entriesPerBlock * (int)DirectoryEntry.Length;
            ref LongDirectoryEntry le = ref MemoryMarshal.AsRef<LongDirectoryEntry>(block.AsSpan(offset));

            le.SetNameComponent(allocLength - 1 - k, allocLength - 1, longName, checksum);

            entry++;
            int nextBlockNumber = entry / entriesPerBlock;
            if (nextBlockNumber != blockNumber)
            {
                ReleaseBlock(blockNumber, block, true);
                blockNumber = nextBlockNumber;
                block = AcquireBlock(blockNumber)!;
            }
        }

        int shortOffset = entry % entriesPerBlock * (int)DirectoryEntry.Length;
        ref DirectoryEntry de = ref MemoryMarshal.AsRef<DirectoryEntry>(block.AsSpan(shortOffset));
        if (isFile)
        {
            de.InitializeAsFile(shortNameEntry, (uint)firstCluster);
        }
        else
        {
            de.InitializeAsDirectory(shortNameEntry, (uint)firstCluster);
        }

        int sneHashCode = de.GetDirHashCode();
        entry++;

        Debug.Assert(checksum == de.Checksum);
        Debug.Assert(entry <= CurrentDirectoryEntryLimit);

        if (entry > (int)lastEntry)
        {
            if (entry != MaxDirectoryEntryLimit)
            {
                int nextBlockNumber = entry / entriesPerBlock;
                if (nextBlockNumber != blockNumber)
                {
                    ReleaseBlock(blockNumber, block, true);
                    blockNumber = nextBlockNumber;
                    block = AcquireBlock(blockNumber)!;
                }

                int lastOffset = entry % entriesPerBlock * (int)DirectoryEntry.Length;
                ref DirectoryEntry last = ref MemoryMarshal.AsRef<DirectoryEntry>(block.AsSpan(lastOffset));
                last.Invalidate(true);
            }

            lastEntry = (uint)entry;
            Debug.Assert(lastEntry <= MaxDirectoryEntryLimit);
        }

        ReleaseBlock(blockNumber, block, true);

        dirHash.Insert(LongDirectoryEntry.GetDirHashCode(longName), (ushort)allocStart, (ushort)allocLength);
        dirHash.Insert(sneHashCode, (ushort)allocStart, (ushort)allocLength);

        if (!isFile)
        {
            LockedInitializeNewDirectory(firstCluster);
        }

        return FatErrorCode.NoError;
    }

    private static void LockedDeleteLongEntries(
        byte[] buffer,
        int entryOffset,
        int entryLength,
        ref int dirHashCode)
    {
        while (entryLength > 0)
        {
            int byteOffset = entryOffset * (int)DirectoryEntry.Length;
            ref DirectoryEntry de = ref MemoryMarshal.AsRef<DirectoryEntry>(buffer.AsSpan(byteOffset));
            Debug.Assert(de.IsLongEntry);

            ref LongDirectoryEntry le = ref MemoryMarshal.AsRef<LongDirectoryEntry>(buffer.AsSpan(byteOffset));
            dirHashCode = le.IsLastEntry
                ? le.GetDirHashCode(dirHashCode, le.GetPathComponentLength())
                : le.GetDirHashCode(dirHashCode, LongDirectoryEntry.CharactersPerEntry);

            de.Invalidate(false);
            entryOffset++;
            entryLength--;
        }
    }

    private static void LockedDeleteShortEntry(
        byte[] buffer,
        int entryOffset,
        out int dirHashCode,
        out uint firstCluster)
    {
        int byteOffset = entryOffset * (int)DirectoryEntry.Length;
        ref DirectoryEntry de = ref MemoryMarshal.AsRef<DirectoryEntry>(buffer.AsSpan(byteOffset));
        Debug.Assert(!de.IsLongEntry);

        dirHashCode = de.GetDirHashCode();
        firstCluster = de.FirstCluster;
        de.Invalidate(false);
    }

    private void LockedDeleteMatchEntries(ref FindMatch match)
    {
        int entriesPerBlock = DirectoryEntriesPerBlock;
        int absoluteOffset = match.AbsoluteEntryOffset;
        int entryLength = match.AbsoluteEntryLength;
        int entryOffset = absoluteOffset % entriesPerBlock;
        int shortOffset = entryOffset + entryLength - 1;
        int blockNumber = absoluteOffset / entriesPerBlock;

        Debug.Assert(absoluteOffset is >= 0 and < MaxDirectoryEntryLimit);
        Debug.Assert(entryLength > 0 && absoluteOffset + entryLength <= MaxDirectoryEntryLimit);

        entryBitmap.Free(absoluteOffset, entryLength);

        if (entryLength > 1)
        {
            int longDirHashCode = 0;
            if (entryOffset + entryLength - 1 < entriesPerBlock)
            {
                byte[] block = AcquireBlock(blockNumber)!;
                LockedDeleteLongEntries(block, entryOffset, entryLength - 1, ref longDirHashCode);
                ReleaseBlock(blockNumber, block, true);
            }
            else
            {
                byte[] block = AcquireBlock(blockNumber)!;
                LockedDeleteLongEntries(block, entryOffset, entriesPerBlock - entryOffset, ref longDirHashCode);
                ReleaseBlock(blockNumber, block, true);

                block = AcquireBlock(blockNumber + 1)!;
                LockedDeleteLongEntries(
                    block,
                    0,
                    entryOffset + entryLength - 1 - entriesPerBlock,
                    ref longDirHashCode);
                ReleaseBlock(blockNumber + 1, block, true);
            }

            int m = dirHash.Count;
            dirHash.Remove(longDirHashCode, (ushort)absoluteOffset, (ushort)entryLength);
            Debug.Assert(dirHash.Count == m - 1);
        }

        int shortDirHashCode;
        uint firstCluster;
        if (shortOffset >= entriesPerBlock)
        {
            byte[] seBlock = AcquireBlock(blockNumber + 1)!;
            LockedDeleteShortEntry(seBlock, shortOffset - entriesPerBlock, out shortDirHashCode, out firstCluster);
            ReleaseBlock(blockNumber + 1, seBlock, true);
        }
        else
        {
            byte[] seBlock = AcquireBlock(blockNumber)!;
            LockedDeleteShortEntry(seBlock, shortOffset, out shortDirHashCode, out firstCluster);
            ReleaseBlock(blockNumber, seBlock, true);
        }

        int n = dirHash.Count;
        dirHash.Remove(shortDirHashCode, (ushort)absoluteOffset, (ushort)entryLength);
        Debug.Assert(dirHash.Count == n - 1);

        if (firstCluster != 0)
        {
            FatVolume.Fat.FreeChain((int)firstCluster);
        }
    }

    private void LockedInvalidateEntriesWithinBlock(int blockNumber, int entryStart, int entryCount)
    {
        Debug.Assert(blockNumber >= 0 && entryStart >= 0 && entryCount >= 0);
        if (entryCount > 0)
        {
            byte[] block = AcquireBlock(blockNumber)!;
            try
            {
                Array.Clear(
                    block,
                    entryStart * (int)DirectoryEntry.Length,
                    entryCount * (int)DirectoryEntry.Length);
            }
            finally
            {
                ReleaseBlock(blockNumber, block, true);
            }
        }
    }

    private void LockedInvalidateEndDirectoryEntries(int start, int end)
    {
        Debug.Assert(start >= 0 && end >= start);
        int entriesPerBlock = DirectoryEntriesPerBlock;
        int curBlock = start / entriesPerBlock;
        int endBlock = end / entriesPerBlock;

        if (curBlock == endBlock)
        {
            LockedInvalidateEntriesWithinBlock(curBlock, start % entriesPerBlock, end - start);
        }
        else
        {
            int startInBlock = start % entriesPerBlock;
            LockedInvalidateEntriesWithinBlock(curBlock++, startInBlock, entriesPerBlock - startInBlock);
            while (curBlock < endBlock)
            {
                LockedInvalidateEntriesWithinBlock(curBlock++, 0, entriesPerBlock);
            }

            LockedInvalidateEntriesWithinBlock(endBlock, 0, end - (endBlock * entriesPerBlock));
        }
    }

    private void LockedUpdateEndOfDirectoryMarker(int oldMarker)
    {
        int firstFree = entryBitmap.GetFirstBitSetBefore(oldMarker) + 1;

        LockedInvalidateEndDirectoryEntries(
            firstFree,
            Math.Min((int)lastEntry + 1, CurrentDirectoryEntryLimit));

        lastEntry = (uint)firstFree;

        if (FatVolume.FatVersion == FatVersion.Fat32 || !IsRoot)
        {
            int entriesPerBlock = DirectoryEntriesPerBlock;
            int newClusterCount = (firstFree / entriesPerBlock) + 1;

            Debug.Assert(blockIndex!.Count >= newClusterCount);

            if (blockIndex.Count > newClusterCount)
            {
                FatVolume.Fat.TruncateChain(blockIndex, newClusterCount);
            }

            Debug.Assert(newClusterCount == blockIndex.Count);
        }
    }

    private void LockedDeleteMatch(ref FindMatch match)
    {
        LockedDeleteMatchEntries(ref match);

        int entryEnd = match.AbsoluteEntryOffset + match.AbsoluteEntryLength;
        Debug.Assert(lastEntry >= entryEnd);
        if (entryEnd == lastEntry)
        {
            LockedUpdateEndOfDirectoryMarker(entryEnd);
        }
    }

    public FatErrorCode DeleteFile(string filename)
    {
        ArgumentNullException.ThrowIfNull(filename);
        return DeleteFile(filename.ToCharArray());
    }

    internal FatErrorCode DeleteFile(char[] filename)
    {
        if (FatVolume.IsReadOnly)
        {
            return FatErrorCode.AccessDenied;
        }

        if (filename.Length == 0)
        {
            return FatErrorCode.BadArguments;
        }

        FindMatch match = default;
        lock (dirLock)
        {
            if (!LockedFindByName(filename, ref match))
            {
                return FatErrorCode.NotFound;
            }

            if (!match.IsFile)
            {
                return FatErrorCode.NotFile;
            }

            if (LockedLookupOpenFsObject(match.ShortEntryOffset) is not null)
            {
                return FatErrorCode.IsOpen;
            }

            if (match.FirstCluster != 0)
            {
                _ = FatVolume.FileCache.Get(match.FirstCluster);
            }

            LockedDeleteMatch(ref match);
        }

        return FatErrorCode.NoError;
    }

    public FatErrorCode DeleteDirectory(string dirname)
    {
        ArgumentNullException.ThrowIfNull(dirname);
        return DeleteDirectory(dirname.ToCharArray());
    }

    internal FatErrorCode DeleteDirectory(char[] dirname)
    {
        if (FatVolume.IsReadOnly)
        {
            return FatErrorCode.AccessDenied;
        }

        if (dirname.Length == 0)
        {
            return FatErrorCode.BadArguments;
        }

        FindMatch match = default;
        lock (dirLock)
        {
            if (!LockedFindByName(dirname, ref match))
            {
                return FatErrorCode.NotFound;
            }

            if (!match.IsDirectory)
            {
                return FatErrorCode.NotDirectory;
            }

            if (LockedLookupOpenFsObject(match.ShortEntryOffset) is not null)
            {
                return FatErrorCode.IsOpen;
            }

            FatDirectory? toDelete = FatVolume.DirectoryCache.Get(match.FirstCluster);
            toDelete ??= new FatDirectory(this, match.ShortEntryOffset, match.FirstCluster);

            if (!toDelete.IsEmpty)
            {
                FatVolume.DirectoryCache.Add(match.FirstCluster, toDelete);
                return FatErrorCode.DirectoryNotEmpty;
            }

            LockedDeleteMatch(ref match);
        }

        return FatErrorCode.NoError;
    }

    private struct FindMatch
    {
        internal void Initialize(int theEntryOffset, int theEntryLength, byte[] lastBlock)
        {
            AbsoluteEntryOffset = theEntryOffset;
            AbsoluteEntryLength = theEntryLength;

            int deBytes = (int)DirectoryEntry.Length;
            int entryMask = (lastBlock.Length / deBytes) - 1;
            int shortEntry = (theEntryOffset + theEntryLength - 1) & entryMask;

            ref DirectoryEntry de = ref MemoryMarshal.AsRef<DirectoryEntry>(lastBlock.AsSpan(shortEntry * deBytes));
            Debug.Assert(de.IsShortEntry);
            Debug.Assert(de.IsFile || de.IsDirectory);

            IsFile = de.IsFile;
            FirstCluster = (int)de.FirstCluster;
        }

        internal int AbsoluteEntryOffset { get; private set; }

        internal int AbsoluteEntryLength { get; private set; }

        internal readonly int ShortEntryOffset => AbsoluteEntryOffset + AbsoluteEntryLength - 1;

        internal bool IsFile { get; private set; }

        internal readonly bool IsDirectory => !IsFile;

        internal int FirstCluster { get; private set; }
    }

    private bool LockedFindByName(char[] name, ref FindMatch match)
    {
        Debug.Assert(name.Length > 0);
        return LockedFindByLongName(name, ref match) || LockedFindByShortName(name, ref match);
    }

    private bool LockedFindByLongName(char[] name, ref FindMatch match)
    {
        const int deLength = (int)DirectoryEntry.Length;

        int hashCode = LongDirectoryEntry.GetDirHashCode(name);
        int entriesPerBlock = DirectoryEntriesPerBlock;

        dirHash.ResetSearch();
        while (dirHash.Search(hashCode, out ushort entryOffset, out ushort entryLength))
        {
            Debug.Assert(entryOffset < lastEntry);
            Debug.Assert(entryBitmap.GetFirstSetBitFrom(entryOffset) == entryOffset);

            int blockNumber = entryOffset / entriesPerBlock;
            ushort relOffset = (ushort)(entryOffset % entriesPerBlock);
            int byteOffset = relOffset * deLength;

            byte[] block = AcquireBlock(blockNumber)!;
            ref DirectoryEntry de = ref MemoryMarshal.AsRef<DirectoryEntry>(block.AsSpan(byteOffset));
            if (!de.IsLongEntry)
            {
                ReleaseBlock(blockNumber, block, false);
                continue;
            }

            ref LongDirectoryEntry le = ref MemoryMarshal.AsRef<LongDirectoryEntry>(block.AsSpan(byteOffset));
            Debug.Assert(le.IsValid && le.IsLastEntry);
            if (le.GetPathLength() != name.Length)
            {
                ReleaseBlock(blockNumber, block, false);
                continue;
            }

            Debug.Assert(le.GetNumberOfLongEntries() == entryLength - 1);
            if (relOffset + entryLength - 1 < entriesPerBlock)
            {
                if (LockedMatchLongFragments(name, block, relOffset, entryLength - 1, entryLength - 1))
                {
                    match.Initialize(entryOffset, entryLength, block);
                    ReleaseBlock(blockNumber, block, false);
                    return true;
                }

                ReleaseBlock(blockNumber, block, false);
                continue;
            }

            int excess = relOffset + entryLength - entriesPerBlock;
            Debug.Assert(excess >= 1 && excess < entryLength);
            if (!LockedMatchLongFragments(name, block, relOffset, entriesPerBlock - relOffset, entryLength - 1))
            {
                ReleaseBlock(blockNumber, block, false);
                continue;
            }

            ReleaseBlock(blockNumber, block, false);

            blockNumber++;
            block = AcquireBlock(blockNumber)!;
            if (LockedMatchLongFragments(name, block, 0, excess - 1, excess - 1))
            {
                match.Initialize(entryOffset, entryLength, block);
                ReleaseBlock(blockNumber, block, false);
                return true;
            }

            ReleaseBlock(blockNumber, block, false);
        }

        return false;
    }

    private static bool LockedMatchLongFragments(
        char[] name,
        byte[] block,
        int entryOffset,
        int entryCount,
        int expectedOrdinal)
    {
        const int deLength = (int)DirectoryEntry.Length;
        int done = 0;
        while (done < entryCount)
        {
            ref LongDirectoryEntry le = ref MemoryMarshal.AsRef<LongDirectoryEntry>(block.AsSpan(entryOffset * deLength));
            Debug.Assert(le.IsValid && le.ComponentNumber == expectedOrdinal - done);
            if (!le.NameComponentMatches(name))
            {
                return false;
            }

            entryOffset++;
            done++;
        }

        return true;
    }

    private bool LockedFindByShortName(char[] name, ref FindMatch match)
    {
        if (!DirectoryEntry.ValidShortName(name) && !DirectoryEntry.ValidPackedName(name))
        {
            return false;
        }

        const int deLength = (int)DirectoryEntry.Length;
        int checksum = DirectoryEntry.GetDirHashCode(name);
        int entriesPerBlock = DirectoryEntriesPerBlock;

        dirHash.ResetSearch();
        while (dirHash.Search(checksum, out ushort entryOffset, out ushort entryLength))
        {
            Debug.Assert(entryOffset < lastEntry);
            Debug.Assert(entryLength > 0);
            Debug.Assert(entryBitmap.GetFirstSetBitFrom(entryOffset) == entryOffset);

            int index = entryOffset + entryLength - 1;
            int blockNumber = index / entriesPerBlock;
            byte[] block = AcquireBlock(blockNumber)!;

            int byteOffset = index % entriesPerBlock * deLength;
            ref DirectoryEntry de = ref MemoryMarshal.AsRef<DirectoryEntry>(block.AsSpan(byteOffset));
            Debug.Assert(!de.IsLongEntry);

            if (de.HasName(name))
            {
                match.Initialize(entryOffset, entryLength, block);
                ReleaseBlock(blockNumber, block, false);
                return true;
            }

            ReleaseBlock(blockNumber, block, false);
        }

        return false;
    }

    private bool LockedFileOrDirectoryExists(char[] name)
    {
        FindMatch match = default;
        return LockedFindByName(name, ref match);
    }

    public bool Exists(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.Length > 0 && FileOrDirectoryExists(name.ToCharArray());
    }

    internal bool FileOrDirectoryExists(char[] name)
    {
        lock (dirLock)
        {
            return LockedFileOrDirectoryExists(name);
        }
    }

    public IReadOnlyList<FatEnumerationRecord> Enumerate()
    {
        List<FatEnumerationRecord> results = [];
        for (uint whence = 0; whence != FinalWhence;)
        {
            FatEnumerationRecord[] chunk = Enumerate2(whence, out uint nextWhence);
            results.AddRange(chunk);
            whence = nextWhence;
        }

        return results;
    }

    private struct EnumEntry
    {
        internal char[]? Path;
        internal FatNodeType Type;
    }

    private int LockedGetEnumerationRecords2(EnumEntry[] entries, uint whence, out uint nextWhence)
    {
        int entriesPerBlock = DirectoryEntriesPerBlock;
        int blockNumber = int.MaxValue;
        byte[]? current = null;
        int done = 0;

        try
        {
            do
            {
                int nextBit = entryBitmap.GetFirstSetBitFrom((int)whence);
                if (nextBit < 0 || (uint)nextBit >= lastEntry)
                {
                    if (current is not null)
                    {
                        ReleaseBlock(blockNumber, current, false);
                        current = null;
                    }

                    nextWhence = FinalWhence;
                    return done;
                }

                whence = (uint)nextBit;

                int newBlockNumber = (int)whence / entriesPerBlock;
                if (newBlockNumber != blockNumber)
                {
                    if (current is not null)
                    {
                        ReleaseBlock(blockNumber, current, false);
                        current = null;
                    }

                    blockNumber = newBlockNumber;
                    current = AcquireBlock(blockNumber);
                }

                Debug.Assert(current is not null);

                int offset = (int)whence % entriesPerBlock;
                int bOff = offset * (int)DirectoryEntry.Length;

                ref DirectoryEntry de = ref MemoryMarshal.AsRef<DirectoryEntry>(current.AsSpan(bOff));
                if (de.IsLongEntry)
                {
                    ref LongDirectoryEntry le = ref MemoryMarshal.AsRef<LongDirectoryEntry>(current.AsSpan(bOff));
                    Debug.Assert(le.IsLastEntry);
                    int length = le.GetNumberOfLongEntries() + 1;
                    if (offset + length > entriesPerBlock)
                    {
                        ReleaseBlock(blockNumber, current, false);
                        current = null;
                        bool success = ReadSplitLongEntry(blockNumber, offset, length, ref entries[done]);
                        Debug.Assert(success);
                        blockNumber = int.MaxValue;
                    }
                    else
                    {
                        bool success = ReadLongEntry(current, offset, length, ref entries[done]);
                        Debug.Assert(success);
                    }

                    whence += (uint)length;
                }
                else if (de.IsShortEntry)
                {
                    bool success = ReadShortEntry(ref de, ref entries[done]);
                    Debug.Assert(success);
                    whence += 1;
                }
                else if (whence == 0 && de.IsVolumeId)
                {
                    whence += 1;
                    continue;
                }
                else
                {
                    Debug.Assert(false);
                    whence += 1;
                    continue;
                }

                done++;
            } while (done < entries.Length);

            if (current is not null)
            {
                ReleaseBlock(blockNumber, current, false);
                current = null;
            }

            nextWhence = whence;
            return done;
        }
        finally
        {
            if (current is not null)
            {
                ReleaseBlock(blockNumber, current, false);
            }
        }
    }

    internal FatEnumerationRecord[] Enumerate2(uint whence, out uint nextWhence)
    {
        Debug.Assert(whence != FinalWhence);
        var entries = new EnumEntry[EnumerationChunkSize];

        if (whence == 0 && !IsRoot)
        {
            whence += 2;
        }

        int count;
        lock (dirLock)
        {
            count = LockedGetEnumerationRecords2(entries, whence, out nextWhence);
        }

        var records = new FatEnumerationRecord[count];
        for (int i = 0; i < count; i++)
        {
            records[i] = new FatEnumerationRecord(new string(entries[i].Path!), entries[i].Type);
        }

        return records;
    }

    private bool ReadSplitLongEntry(int blockNumber, int offset, int length, ref EnumEntry result)
    {
        int entriesPerBlock = DirectoryEntriesPerBlock;
        byte[] buffer = AcquireBlock(blockNumber)!;

        ref LongDirectoryEntry lastLde = ref MemoryMarshal.AsRef<LongDirectoryEntry>(
            buffer.AsSpan(offset * (int)DirectoryEntry.Length));

        char[] name = new char[lastLde.GetPathLength()];
        lastLde.GetPathComponent(name);
        byte leChecksum = lastLde.Checksum;

        offset++;
        length--;

        try
        {
            while (offset < entriesPerBlock)
            {
                ref LongDirectoryEntry le = ref MemoryMarshal.AsRef<LongDirectoryEntry>(
                    buffer.AsSpan(offset * (int)DirectoryEntry.Length));
                if (le.Checksum != leChecksum || le.ComponentNumber != length - 1)
                {
                    return false;
                }

                le.GetPathComponent(name);
                offset++;
                length--;
            }
        }
        finally
        {
            ReleaseBlock(blockNumber, buffer, false);
        }

        blockNumber++;
        buffer = AcquireBlock(blockNumber)!;

        try
        {
            offset = 0;
            while (length > 1)
            {
                ref LongDirectoryEntry le = ref MemoryMarshal.AsRef<LongDirectoryEntry>(
                    buffer.AsSpan(offset * (int)DirectoryEntry.Length));
                if (le.Checksum != leChecksum || le.ComponentNumber != length - 1)
                {
                    return false;
                }

                le.GetPathComponent(name);
                offset++;
                length--;
            }

            ref DirectoryEntry de = ref MemoryMarshal.AsRef<DirectoryEntry>(
                buffer.AsSpan(offset * (int)DirectoryEntry.Length));
            if ((!de.IsFile && !de.IsDirectory) || de.Checksum != leChecksum)
            {
                return false;
            }

            result.Path = name;
            result.Type = de.IsFile ? FatNodeType.File : FatNodeType.Directory;
            return true;
        }
        finally
        {
            ReleaseBlock(blockNumber, buffer, false);
        }
    }

    private bool ReadLongEntry(byte[] buffer, int offset, int length, ref EnumEntry result)
    {
        int entriesPerBlock = DirectoryEntriesPerBlock;
        int finalOffset = offset + length - 1;
        Debug.Assert(finalOffset < entriesPerBlock);

        ref LongDirectoryEntry lastLde = ref MemoryMarshal.AsRef<LongDirectoryEntry>(
            buffer.AsSpan(offset * (int)DirectoryEntry.Length));
        ref DirectoryEntry shortEntry = ref MemoryMarshal.AsRef<DirectoryEntry>(
            buffer.AsSpan(finalOffset * (int)DirectoryEntry.Length));

        if (shortEntry.Checksum != lastLde.Checksum)
        {
            FatTrace.Log(FatTraceLevel.Warning, $"Directory: bad LFN checksum ({shortEntry.Checksum} != {lastLde.Checksum}).");
            return false;
        }

        if (!shortEntry.IsFile && !shortEntry.IsDirectory)
        {
            FatTrace.Log(FatTraceLevel.Warning, "Directory: LFN entry is neither file nor directory.");
            return false;
        }

        char[] path = new char[lastLde.GetPathLength()];
        while (offset != finalOffset)
        {
            ref LongDirectoryEntry lde = ref MemoryMarshal.AsRef<LongDirectoryEntry>(
                buffer.AsSpan(offset * (int)DirectoryEntry.Length));
            lde.GetPathComponent(path);
            offset++;
        }

        result.Path = path;
        result.Type = shortEntry.IsFile ? FatNodeType.File : FatNodeType.Directory;
        return true;
    }

    private static bool ReadShortEntry(ref DirectoryEntry de, ref EnumEntry result)
    {
        if (!de.IsFile && !de.IsDirectory)
        {
            return false;
        }

        result.Path = de.GetPath();
        result.Type = de.IsFile ? FatNodeType.File : FatNodeType.Directory;
        return true;
    }

    private int LockedGetEnumerationRecords(EnumEntry[] entries, uint whence, out uint nextWhence)
    {
        int done = 0;
        nextWhence = whence;

        byte[]? current = null;
        int entriesPerBlock = DirectoryEntriesPerBlock;
        int offset = (int)whence % entriesPerBlock;
        int blockNumber = (int)whence / entriesPerBlock;

        try
        {
            current = AcquireBlock(blockNumber);
            if (current is null)
            {
                nextWhence = FinalWhence;
                return 0;
            }

            while (done != entries.Length)
            {
                Debug.Assert(current is not null);
                int bOff = offset * (int)DirectoryEntry.Length;
                ref DirectoryEntry de = ref MemoryMarshal.AsRef<DirectoryEntry>(current.AsSpan(bOff));

                if (de.IsFinalFreeEntry)
                {
                    nextWhence = FinalWhence;
                    ReleaseBlock(blockNumber, current, false);
                    current = null;
                    return done;
                }

                if (de.IsLongEntry)
                {
                    ref LongDirectoryEntry le = ref MemoryMarshal.AsRef<LongDirectoryEntry>(current.AsSpan(bOff));
                    if (le.IsLastEntry)
                    {
                        int length = le.GetNumberOfLongEntries() + 1;
                        if (offset + length > entriesPerBlock)
                        {
                            ReleaseBlock(blockNumber, current, false);
                            current = null;
                            if (ReadSplitLongEntry(blockNumber, offset, length, ref entries[done]))
                            {
                                done++;
                            }
                        }
                        else if (ReadLongEntry(current, offset, length, ref entries[done]))
                        {
                            done++;
                        }

                        offset += length;
                    }
                    else
                    {
                        offset++;
                    }
                }
                else if (de.IsShortEntry)
                {
                    if (ReadShortEntry(ref de, ref entries[done]))
                    {
                        done++;
                    }

                    offset++;
                }
                else
                {
                    if (!de.IsFreeEntry && !de.IsVolumeId)
                    {
                        FatTrace.Log(
                            FatTraceLevel.Warning,
                            $"Directory: skipped unexpected entry (root={IsRoot}, blockNumber={blockNumber}, offset={offset}).");
                    }

                    offset++;
                }

                if (offset >= entriesPerBlock)
                {
                    if (current is not null)
                    {
                        ReleaseBlock(blockNumber, current, false);
                        current = null;
                    }

                    blockNumber++;
                    offset %= entriesPerBlock;
                    current = AcquireBlock(blockNumber);
                    if (current is null)
                    {
                        nextWhence = FinalWhence;
                        return done;
                    }
                }
            }

            nextWhence = (uint)((blockNumber * entriesPerBlock) + offset);
            if (current is not null)
            {
                ReleaseBlock(blockNumber, current, false);
                current = null;
            }

            return done;
        }
        finally
        {
            if (current is not null)
            {
                ReleaseBlock(blockNumber, current, false);
            }
        }
    }

    internal FatEnumerationRecord[] Enumerate(uint whence, out uint nextWhence)
    {
        Debug.Assert(whence != FinalWhence);
        var entries = new EnumEntry[EnumerationChunkSize];

        if (whence == 0 && !IsRoot)
        {
            whence += 2;
        }

        int count;
        lock (dirLock)
        {
            count = LockedGetEnumerationRecords(entries, whence, out nextWhence);
        }

        var records = new FatEnumerationRecord[count];
        for (int i = 0; i < count; i++)
        {
            records[i] = new FatEnumerationRecord(new string(entries[i].Path!), entries[i].Type);
        }

        return records;
    }

    private byte[]? AcquireBlock(int blockNumber) =>
        UseClusterCache ? AcquireClusterBlock(blockNumber) : AcquireNonClusterBlock(blockNumber);

    private void ReleaseBlock(int blockNumber, byte[] buffer, bool dirty)
    {
        if (UseClusterCache)
        {
            ReleaseClusterBlock(blockNumber, buffer, dirty);
        }
        else
        {
            ReleaseNonClusterBlock(blockNumber, buffer, dirty);
        }
    }

    private byte[]? AcquireClusterBlock(int blockNumber)
    {
        Debug.Assert(blockIndex!.Count > 0);
        return blockIndex.Lookup(blockNumber, out int cluster)
            ? FatVolume.ClusterCache.BeginQuickBlockOperation((uint)cluster)
            : null;
    }

    private void ReleaseClusterBlock(int blockNumber, byte[] buffer, bool dirty)
    {
        bool ok = blockIndex!.Lookup(blockNumber, out int cluster);
        Debug.Assert(ok);
        FatVolume.ClusterCache.EndQuickBlockOperation((uint)cluster, buffer, dirty);
    }

    private byte[]? AcquireNonClusterBlock(int blockNumber)
    {
        if (blockNumber >= FatVolume.BpbSummary.RootDirectorySectors)
        {
            return null;
        }

        Debug.Assert(startBlockId != endBlockId);
        uint n = startBlockId + (uint)blockNumber;
        return FatVolume.NonClusterCache.BeginQuickBlockOperation(n);
    }

    private void ReleaseNonClusterBlock(int blockNumber, byte[] buffer, bool dirty)
    {
        uint n = startBlockId + (uint)blockNumber;
        FatVolume.NonClusterCache.EndQuickBlockOperation(n, buffer, dirty);
    }

    private void GetBlockAndByteOffsets(int entryOffset, out int blockOffset, out int byteOffset)
    {
        int epb = DirectoryEntriesPerBlock;
        blockOffset = entryOffset / epb;
        byteOffset = (entryOffset - (blockOffset * epb)) * (int)DirectoryEntry.Length;
    }

    internal void UpdateLastAccessTime(int shortEntryOffset)
    {
        Debug.Assert(shortEntryOffset >= 0);
        GetBlockAndByteOffsets(shortEntryOffset, out int blockOffset, out int byteOffset);
        lock (dirLock)
        {
            byte[] sector = AcquireBlock(blockOffset)!;
            bool updated = false;
            try
            {
                ref DirectoryEntry de = ref MemoryMarshal.AsRef<DirectoryEntry>(sector.AsSpan(byteOffset));
                updated = de.UpdateAccessTime();
            }
            finally
            {
                ReleaseBlock(blockOffset, sector, updated);
            }
        }
    }

    internal void UpdateFileSize(int shortEntryOffset, uint newFileBytes)
    {
        Debug.Assert(shortEntryOffset >= 0);
        GetBlockAndByteOffsets(shortEntryOffset, out int blockOffset, out int byteOffset);
        lock (dirLock)
        {
            bool updated = false;
            byte[] sector = AcquireBlock(blockOffset)!;
            try
            {
                ref DirectoryEntry de = ref MemoryMarshal.AsRef<DirectoryEntry>(sector.AsSpan(byteOffset));
                updated = de.UpdateFileSize(newFileBytes);
                Debug.Assert(de.FileSize == newFileBytes);
            }
            finally
            {
                ReleaseBlock(blockOffset, sector, updated);
            }
        }
    }

    internal void UpdateFirstCluster(int shortEntryOffset, uint newFirstCluster)
    {
        Debug.Assert(shortEntryOffset >= 0);
        GetBlockAndByteOffsets(shortEntryOffset, out int blockOffset, out int byteOffset);
        lock (dirLock)
        {
            bool updated = false;
            byte[] sector = AcquireBlock(blockOffset)!;
            try
            {
                ref DirectoryEntry de = ref MemoryMarshal.AsRef<DirectoryEntry>(sector.AsSpan(byteOffset));
                updated = de.UpdateFirstCluster(newFirstCluster);
                Debug.Assert(de.FirstCluster == newFirstCluster);
            }
            finally
            {
                ReleaseBlock(blockOffset, sector, updated);
            }
        }
    }

    private void LockedAddOpenFsObject(FsObject fsObject)
    {
        Debug.Assert(fsObject.HasOneReference);
        Debug.Assert(!openFsObjects.ContainsKey(fsObject.ShortEntryOffset));
        openFsObjects.Add(fsObject.ShortEntryOffset, fsObject);

        // Original bug (Directory.sg): an open child did not keep its parent alive, so the parent could be
        // evicted from DirectoryCache and re-instantiated without knowledge of its open children (allowing an
        // open file to be deleted or opened twice). The port pins the parent for as long as any child is open.
        if (HasParent)
        {
            AddRef();
        }
    }

    private FsObject? LockedLookupOpenFsObject(int shortEntryOffset) =>
        openFsObjects.GetValueOrDefault(shortEntryOffset);

    private void LockedRemoveOpenFsObject(FsObject fsObject)
    {
        Debug.Assert(fsObject.HasNoReferences);
        _ = openFsObjects.Remove(fsObject.ShortEntryOffset);
    }

    private static void LockedCacheClosedObject(FsObject fsObject)
    {
        int firstCluster = fsObject.FirstCluster;
        if (fsObject is FatFile file)
        {
            if (firstCluster != 0)
            {
                FatVolume.FileCache.Add(firstCluster, file);
            }
        }
        else if (fsObject is FatDirectory directory)
        {
            FatVolume.DirectoryCache.Add(firstCluster, directory);
        }
    }

    internal void CloseOpenFsObject(FsObject fsObject)
    {
        bool releaseParentPin = false;
        lock (dirLock)
        {
            fsObject.Release();
            if (fsObject.HasNoReferences)
            {
                LockedRemoveOpenFsObject(fsObject);
                LockedCacheClosedObject(fsObject);
                releaseParentPin = HasParent;
            }
        }

        // Drop the pin taken in LockedAddOpenFsObject outside dirLock (parent locks are always taken before
        // child locks elsewhere, so releasing child-then-parent while holding dirLock could deadlock).
        if (releaseParentPin)
        {
            CloseInstance();
        }
    }

    public void Close() => CloseInstance();

    private FatErrorCode CreateFileOrDirectory(char[] longName, bool isFile)
    {
        if (FatVolume.IsReadOnly)
        {
            return FatErrorCode.AccessDenied;
        }

        if (!ValidName(longName))
        {
            return FatErrorCode.BadArguments;
        }

        char[] shortName = new char[DirectoryEntry.ShortNameEntryLength];
        int newFsObjectCluster = 0;

        if (!isFile)
        {
            if (!FatVolume.Fat.AllocateChain(FirstCluster, 1, out newFsObjectCluster, out int newFsObjectLength))
            {
                return FatErrorCode.CapacityReached;
            }

            Debug.Assert(newFsObjectLength == 1);
        }

        lock (dirLock)
        {
            FatErrorCode ec = LockedCreateFileOrDirectory(longName, shortName, newFsObjectCluster, isFile);
            if (ec != FatErrorCode.NoError && newFsObjectCluster != 0)
            {
                FatVolume.Fat.FreeChain(newFsObjectCluster);
            }

            return ec;
        }
    }

    public FatErrorCode CreateDirectory(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return CreateDirectory(name.ToCharArray());
    }

    internal FatErrorCode CreateDirectory(char[] longName) =>
        CreateFileOrDirectory(longName, isFile: false);

    public FatErrorCode CreateFile(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return CreateFile(name.ToCharArray());
    }

    internal FatErrorCode CreateFile(char[] longName) =>
        CreateFileOrDirectory(longName, isFile: true);

    public FatResult<FatFile> CreateAndOpenFile(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        FatErrorCode error = CreateAndOpenFile(name.ToCharArray(), out FatFile? file);
        return new FatResult<FatFile>(error, file);
    }

    internal FatErrorCode CreateAndOpenFile(char[] longName, out FatFile? file)
    {
        file = null;
        lock (dirLock)
        {
            FatErrorCode error = CreateFile(longName);
            return error == FatErrorCode.NoError ? OpenFile(longName, out file) : error;
        }
    }

    // Original bug (Directory.sg, LockedGetName): compared an in-block (modulo) entry offset against an absolute
    // entry offset, so names whose LFN entries spanned a block boundary were resolved incorrectly.
    private char[] LockedGetName(int absoluteShortEntryOffset)
    {
        ushort entryOffset = 0;
        ushort entryLength;
        bool found = false;

        int entriesPerBlock = DirectoryEntriesPerBlock;
        int blockNumber = absoluteShortEntryOffset / entriesPerBlock;
        int relShortEntryOffset = absoluteShortEntryOffset % entriesPerBlock;

        byte[] buffer = AcquireBlock(blockNumber)!;
        try
        {
            int bOffset = relShortEntryOffset * (int)DirectoryEntry.Length;
            ref DirectoryEntry de = ref MemoryMarshal.AsRef<DirectoryEntry>(buffer.AsSpan(bOffset));

            int hash = de.GetDirHashCode();
            dirHash.ResetSearch();
            entryLength = 0;
            while (dirHash.Search(hash, out entryOffset, out entryLength))
            {
                if (absoluteShortEntryOffset >= entryOffset &&
                    absoluteShortEntryOffset < entryOffset + entryLength)
                {
                    found = true;
                    break;
                }
            }

            Debug.Assert(found);
            if (entryLength == 1)
            {
                return de.GetPath();
            }

            if (entryOffset / entriesPerBlock == blockNumber)
            {
                int lbOffset = entryOffset % entriesPerBlock * (int)LongDirectoryEntry.Length;
                ref LongDirectoryEntry lde = ref MemoryMarshal.AsRef<LongDirectoryEntry>(buffer.AsSpan(lbOffset));
                int pathLength = lde.GetPathLength();
                char[] longName = new char[pathLength];

                int component = lde.ComponentNumber;
                while (component-- > 0)
                {
                    ref LongDirectoryEntry l = ref MemoryMarshal.AsRef<LongDirectoryEntry>(buffer.AsSpan(lbOffset));
                    l.GetPathComponent(longName, component * LongDirectoryEntry.CharactersPerEntry);
                    lbOffset += (int)LongDirectoryEntry.Length;
                }

                return longName;
            }
        }
        finally
        {
            ReleaseBlock(blockNumber, buffer, false);
        }

        return LockedGetNameSpanning(entryOffset);
    }

    private char[] LockedGetNameSpanning(int entryStart)
    {
        int entriesPerBlock = DirectoryEntriesPerBlock;
        int localEntry = entryStart % entriesPerBlock;
        int blockNumber = entryStart / entriesPerBlock;

        int component;
        char[] longName;

        byte[] buffer = AcquireBlock(blockNumber)!;
        try
        {
            ref LongDirectoryEntry lde = ref MemoryMarshal.AsRef<LongDirectoryEntry>(
                buffer.AsSpan(localEntry * (int)LongDirectoryEntry.Length));

            component = lde.ComponentNumber;
            longName = new char[lde.GetPathLength()];

            while (localEntry < entriesPerBlock && component > 0)
            {
                component--;
                ref LongDirectoryEntry l = ref MemoryMarshal.AsRef<LongDirectoryEntry>(
                    buffer.AsSpan(localEntry * (int)LongDirectoryEntry.Length));
                l.GetPathComponent(longName, component * LongDirectoryEntry.CharactersPerEntry);
                localEntry++;
            }
        }
        finally
        {
            ReleaseBlock(blockNumber, buffer, false);
        }

        if (component <= 0)
        {
            return longName;
        }

        localEntry = 0;
        blockNumber++;
        buffer = AcquireBlock(blockNumber)!;
        try
        {
            while (localEntry < entriesPerBlock && component > 0)
            {
                component--;
                ref LongDirectoryEntry l = ref MemoryMarshal.AsRef<LongDirectoryEntry>(
                    buffer.AsSpan(localEntry * (int)LongDirectoryEntry.Length));
                l.GetPathComponent(longName, component * LongDirectoryEntry.CharactersPerEntry);
                localEntry++;
            }
        }
        finally
        {
            ReleaseBlock(blockNumber, buffer, false);
        }

        return longName;
    }

    internal char[] GetName(int shortEntryOffset)
    {
        lock (dirLock)
        {
            return LockedGetName(shortEntryOffset);
        }
    }

    [ExcludeFromMethodTrace]
    internal bool TryGetNameForDiagnostics(int shortEntryOffset, out string name)
    {
        lock (dirLock)
        {
            if (!entryBitmap.IsBitSet(shortEntryOffset))
            {
                name = string.Empty;
                return false;
            }

            name = new string(LockedGetName(shortEntryOffset));
            return true;
        }
    }

    [ExcludeFromMethodTrace]
    internal void CopyClusterIds(List<int> destination)
    {
        if (!UseClusterCache || blockIndex is null)
        {
            return;
        }

        lock (dirLock)
        {
            blockIndex.CopyTo(destination);
        }
    }

    [ExcludeFromMethodTrace]
    internal static int CountOpenObjects()
    {
        FatDirectory? root;
        lock (RootLock)
        {
            root = rootDirectory;
        }

        if (root is null)
        {
            return 0;
        }

        int count = 0;
        Stack<FatDirectory> pending = new();
        pending.Push(root);
        while (pending.Count > 0)
        {
            FatDirectory current = pending.Pop();
            FsObject[] children;
            lock (current.dirLock)
            {
                children = [.. current.openFsObjects.Values];
            }

            count += children.Length;
            foreach (FsObject child in children)
            {
                if (child is FatDirectory childDir)
                {
                    pending.Push(childDir);
                }
            }
        }

        return count;
    }

    [ExcludeFromMethodTrace]
    internal static void CollectKnownObjects(
        HashSet<FsObject> openSet,
        List<FsObject> allKnown)
    {
        HashSet<FsObject> seen = [with(ReferenceEqualityComparer.Instance)];

        FatDirectory? root;
        lock (RootLock)
        {
            root = rootDirectory;
        }

        if (root is not null)
        {
            if (seen.Add(root))
            {
                allKnown.Add(root);
            }

            Stack<FatDirectory> pending = new();
            pending.Push(root);
            while (pending.Count > 0)
            {
                FatDirectory current = pending.Pop();
                FsObject[] children;
                lock (current.dirLock)
                {
                    children = [.. current.openFsObjects.Values];
                }

                foreach (FsObject child in children)
                {
                    _ = openSet.Add(child);
                    if (seen.Add(child))
                    {
                        allKnown.Add(child);
                    }

                    if (child is FatDirectory childDir)
                    {
                        pending.Push(childDir);
                    }
                }
            }
        }

        foreach (FsObject cachedDir in FatVolume.DirectoryCache.Snapshot())
        {
            if (seen.Add(cachedDir))
            {
                allKnown.Add(cachedDir);
            }
        }

        foreach (FsObject cachedFile in FatVolume.FileCache.Snapshot())
        {
            if (seen.Add(cachedFile))
            {
                allKnown.Add(cachedFile);
            }
        }
    }

    private FatFileAttributes LockedGetAttributes(int shortEntryOffset)
    {
        int entriesPerBlock = DirectoryEntriesPerBlock;
        int blockNumber = shortEntryOffset / entriesPerBlock;
        int relOffset = shortEntryOffset % entriesPerBlock;

        byte[] buffer = AcquireBlock(blockNumber)!;
        try
        {
            int bOffset = relOffset * (int)DirectoryEntry.Length;
            ref DirectoryEntry de = ref MemoryMarshal.AsRef<DirectoryEntry>(buffer.AsSpan(bOffset));

            FatNodeType type = de.IsFile
                ? FatNodeType.File
                : de.IsDirectory ? FatNodeType.Directory : FatNodeType.BadNode;

            return new FatFileAttributes(
                de.CreationDateTime,
                de.LastAccessDateTime,
                de.LastWriteDateTime,
                de.FileSize,
                type);
        }
        finally
        {
            ReleaseBlock(blockNumber, buffer, false);
        }
    }

    internal FatFileAttributes GetAttributes(int shortEntryOffset)
    {
        lock (dirLock)
        {
            return LockedGetAttributes(shortEntryOffset);
        }
    }

    public FatResult<FatFileAttributes> GetAttributes(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length == 0)
        {
            return new FatResult<FatFileAttributes>(FatErrorCode.BadArguments, default);
        }

        lock (dirLock)
        {
            FindMatch match = default;
            return !LockedFindByName(name.ToCharArray(), ref match)
                ? new FatResult<FatFileAttributes>(
                    FatErrorCode.NotFound,
                    new FatFileAttributes(DateTime.MinValue, DateTime.MinValue, DateTime.MinValue, 0, FatNodeType.BadNode))
                : new FatResult<FatFileAttributes>(FatErrorCode.NoError, LockedGetAttributes(match.ShortEntryOffset));
        }
    }

    private FatFile LockedInstantiateFileObject(int shortEntryOffset)
    {
        int entriesPerBlock = DirectoryEntriesPerBlock;
        int blockNumber = shortEntryOffset / entriesPerBlock;

        byte[] buffer = AcquireBlock(blockNumber)!;
        try
        {
            int bOffset = shortEntryOffset % entriesPerBlock * (int)DirectoryEntry.Length;
            ref DirectoryEntry de = ref MemoryMarshal.AsRef<DirectoryEntry>(buffer.AsSpan(bOffset));
            return new FatFile(
                this,
                shortEntryOffset,
                (int)de.FirstCluster,
                de.MutableAttributes,
                de.FileSize);
        }
        finally
        {
            ReleaseBlock(blockNumber, buffer, false);
        }
    }

    private FatFile LockedOpenFile(int shortEntryOffset, int firstCluster)
    {
        var file = (FatFile?)LockedLookupOpenFsObject(shortEntryOffset);
        if (file is not null)
        {
            file.AddRef();
        }
        else if (firstCluster != 0 && (file = FatVolume.FileCache.Get(firstCluster)) is not null)
        {
            file.AddRef();
            LockedAddOpenFsObject(file);
        }
        else
        {
            file = LockedInstantiateFileObject(shortEntryOffset);
            LockedAddOpenFsObject(file);
        }

        return file;
    }

    public FatResult<FatFile> OpenFile(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        FatErrorCode error = OpenFile(name.ToCharArray(), out FatFile? file);
        return new FatResult<FatFile>(error, file);
    }

    internal FatErrorCode OpenFile(char[] name, out FatFile? file)
    {
        file = null;
        if (!ValidName(name))
        {
            return FatErrorCode.BadArguments;
        }

        lock (dirLock)
        {
            FindMatch match = default;
            if (!LockedFindByName(name, ref match))
            {
                return FatErrorCode.NotFound;
            }

            if (!match.IsFile)
            {
                return FatErrorCode.NotFile;
            }

            file = LockedOpenFile(match.ShortEntryOffset, match.FirstCluster);
            return FatErrorCode.NoError;
        }
    }

    private FatDirectory LockedOpenDirectory(int shortEntryOffset, int firstCluster)
    {
        var directory = (FatDirectory?)LockedLookupOpenFsObject(shortEntryOffset);
        if (directory is not null)
        {
            directory.AddRef();
        }
        else if ((directory = FatVolume.DirectoryCache.Get(firstCluster)) is not null)
        {
            directory.AddRef();
            LockedAddOpenFsObject(directory);
        }
        else
        {
            directory = new FatDirectory(this, shortEntryOffset, firstCluster);
            LockedAddOpenFsObject(directory);
        }

        return directory;
    }

    public FatResult<FatDirectory> OpenDirectory(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        FatErrorCode error = OpenDirectory(name.ToCharArray(), out FatDirectory? directory);
        return new FatResult<FatDirectory>(error, directory);
    }

    internal FatErrorCode OpenDirectory(char[] name, out FatDirectory? directory)
    {
        directory = null;
        if (name.Length == 2 && name[0] == '.' && name[1] == '.')
        {
            return FatErrorCode.AccessDenied;
        }

        if (name.Length == 1 && name[0] == '.')
        {
            AddRef();
            directory = this;
            return FatErrorCode.NoError;
        }

        if (!ValidName(name))
        {
            return FatErrorCode.BadArguments;
        }

        lock (dirLock)
        {
            FindMatch match = default;
            if (!LockedFindByName(name, ref match))
            {
                return FatErrorCode.NotFound;
            }

            if (!match.IsDirectory)
            {
                return FatErrorCode.NotDirectory;
            }

            directory = LockedOpenDirectory(match.ShortEntryOffset, match.FirstCluster);
            return FatErrorCode.NoError;
        }
    }

    internal FatErrorCode OpenFsObject(char[] name, out FsObject? fsObject)
    {
        fsObject = null;
        if (name.Length == 2 && name[0] == '.' && name[1] == '.')
        {
            return FatErrorCode.AccessDenied;
        }

        if (name.Length == 1 && name[0] == '.')
        {
            AddRef();
            fsObject = this;
            return FatErrorCode.NoError;
        }

        if (!ValidName(name))
        {
            return FatErrorCode.BadArguments;
        }

        lock (dirLock)
        {
            FindMatch match = default;
            if (!LockedFindByName(name, ref match))
            {
                return FatErrorCode.NotFound;
            }

            fsObject = match.IsDirectory
                ? LockedOpenDirectory(match.ShortEntryOffset, match.FirstCluster)
                : LockedOpenFile(match.ShortEntryOffset, match.FirstCluster);
            return FatErrorCode.NoError;
        }
    }

    internal FatDirectory OpenDirectory()
    {
        AddRef();
        return this;
    }

    internal static FatDirectory OpenRootDirectory()
    {
        lock (RootLock)
        {
            if (rootDirectory is null)
            {
                BpbSummary bpbSummary = FatVolume.BpbSummary;
                if (FatVolume.FatVersion == FatVersion.Fat32)
                {
                    var blockIndex = new BlockIndex();
                    FatVolume.Fat.PopulateIndex(blockIndex, (int)bpbSummary.RootCluster);
                    rootDirectory = new FatDirectory(blockIndex);
                }
                else
                {
                    uint startSector = bpbSummary.ReservedSectors + (bpbSummary.NumberOfFats * bpbSummary.SectorsPerFat);
                    uint endSector = startSector + bpbSummary.RootDirectorySectors;
                    rootDirectory = new FatDirectory(startSector, endSector);
                }
            }

            return rootDirectory;
        }
    }

    // Original bug (Directory.sg): the static root directory instance was never reset on unmount, so a
    // subsequent mount (of another volume) reused the previous volume's root. Called from FatVolume.Unmount.
    internal static void ResetRootDirectory()
    {
        lock (RootLock)
        {
            rootDirectory = null;
        }
    }
}

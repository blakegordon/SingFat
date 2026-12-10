// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/File.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Diagnostics;
using SingFat.Allocation;
using SingFat.Diagnostics;
using SingFat.Directories;
using SingFat.Volume;
using SingFat.Files.Models;

namespace SingFat.Files;

/// <summary>
/// Port of Singularity's FAT File implementation (<c>File.sg</c>).
/// </summary>
public sealed class FatFile : FsObject
{
    private const long MaxFileBytes = 0xffffffff;

    private readonly Lock fileLock = new();
    private readonly BlockIndex blockIndex = new();
    private readonly byte attributes;
    private uint bytes;
    private DateOnly lastAccessDateRecorded;

    internal FatFile(
        FatDirectory parent,
        int shortEntryOffset,
        int firstCluster,
        byte attributes,
        uint fileLength)
        : base(parent, shortEntryOffset)
    {
        this.attributes = attributes;
        bytes = fileLength;

        if (firstCluster != 0)
        {
            FatVolume.Fat.PopulateIndex(blockIndex, firstCluster);
        }
    }

    public long Length => bytes;

    [ExcludeFromMethodTrace]
    internal void CopyClusterIds(List<int> destination)
    {
        lock (fileLock)
        {
            blockIndex.CopyTo(destination);
        }
    }

    public bool IsReadOnly => (attributes & DirectoryEntry.AttributeReadOnly) != 0;

    private static uint BytesPerCluster => FatVolume.BpbSummary.BytesPerCluster;

    internal override int FirstCluster
    {
        get
        {
            int blockId = 0;
            if (blockIndex.Count != 0)
            {
                bool success = blockIndex.Lookup(0, out blockId);
                Debug.Assert(success);
            }

            return blockId;
        }
    }

    public void Close()
    {
        uint expectedClusters = (bytes + BytesPerCluster - 1) / BytesPerCluster;
        Debug.Assert(blockIndex.Count == expectedClusters);
        CloseInstance();
    }

    public FatIoResult Read(byte[] destBuffer, int destOffset, long fileOffset, int bytesToRead)
    {
        ArgumentNullException.ThrowIfNull(destBuffer);
        ArgumentOutOfRangeException.ThrowIfNegative(bytesToRead);
        if (fileOffset is < 0 or > MaxFileBytes)
        {
            return new FatIoResult(FatFileError.BadFileOffset, 0);
        }

        FatFileError error = Read(destBuffer, destOffset, (uint)fileOffset, bytesToRead, out int bytesRead);
        return new FatIoResult(error, bytesRead);
    }

    /// <summary>
    /// Pre-allocates the file's cluster chain and updates the directory entry up front for callers
    /// that are about to write the full range <c>[0..newLength)</c> sequentially, avoiding repeated
    /// FAT chain growth on every write chunk.
    /// </summary>
    public FatFileError Preallocate(long newLength)
    {
        if (FatVolume.IsReadOnly || IsReadOnly)
        {
            return FatFileError.ReadOnly;
        }

        if (newLength is < 0 or > MaxFileBytes)
        {
            return FatFileError.BadFileOffset;
        }

        lock (fileLock)
        {
            uint targetBytes = (uint)newLength;
            if (targetBytes <= bytes)
            {
                return FatFileError.NoError;
            }

            uint oldBytes = bytes;
            int oldClusterCount = blockIndex.Count;

            if (oldClusterCount == 0)
            {
                if (!LockedAllocateFileSpace(targetBytes))
                {
                    return FatFileError.NoSpace;
                }
            }
            else if (!LockedGrowFileSpace(targetBytes))
            {
                return FatFileError.NoSpace;
            }

            bytes = targetBytes;

            // Zero a newly allocated trailing partial cluster (no disk read) so slack bytes past EOF stay clean.
            if (targetBytes % BytesPerCluster != 0 && blockIndex.Count > oldClusterCount)
            {
                ZeroCluster(blockIndex.Count - 1);
            }

            if (oldBytes == 0u)
            {
                UpdateFirstCluster((uint)FirstCluster);
            }

            UpdateFileSize(bytes);
        }

        Debug.Assert(blockIndex.Count == (bytes + BytesPerCluster - 1) / BytesPerCluster);
        return FatFileError.NoError;
    }

    /// <summary>
    /// Resizes the file to <paramref name="newLength"/> bytes, zero-filling newly extended regions
    /// or freeing trailing clusters when truncating.
    /// </summary>
    public FatFileError SetLength(long newLength)
    {
        if (FatVolume.IsReadOnly || IsReadOnly)
        {
            return FatFileError.ReadOnly;
        }

        if (newLength is < 0 or > MaxFileBytes)
        {
            return FatFileError.BadFileOffset;
        }

        lock (fileLock)
        {
            uint targetBytes = (uint)newLength;
            if (targetBytes == bytes)
            {
                return FatFileError.NoError;
            }

            uint oldBytes = bytes;
            if (targetBytes > oldBytes)
            {
                if (blockIndex.Count == 0)
                {
                    if (!LockedAllocateFileSpace(targetBytes))
                    {
                        return FatFileError.NoSpace;
                    }
                }
                else if (!LockedGrowFileSpace(targetBytes))
                {
                    return FatFileError.NoSpace;
                }

                bytes = targetBytes;
                LockedZeroFileRegion(oldBytes, targetBytes - oldBytes);

                if (oldBytes == 0u)
                {
                    UpdateFirstCluster((uint)FirstCluster);
                }

                UpdateFileSize(bytes);
            }
            else
            {
                int newClusterCount = targetBytes == 0u
                    ? 0
                    : (int)((targetBytes + BytesPerCluster - 1) / BytesPerCluster);

                if (newClusterCount < blockIndex.Count)
                {
                    FatVolume.Fat.TruncateChain(blockIndex, newClusterCount);
                }

                bytes = targetBytes;
                if (targetBytes == 0u)
                {
                    UpdateFirstCluster(0u);
                }

                UpdateFileSize(bytes);
            }
        }

        Debug.Assert(blockIndex.Count == (bytes + BytesPerCluster - 1) / BytesPerCluster);
        return FatFileError.NoError;
    }

    public FatIoResult Write(byte[] srcBuffer, int srcOffset, long fileOffset, int bytesToWrite)
    {
        ArgumentNullException.ThrowIfNull(srcBuffer);
        ArgumentOutOfRangeException.ThrowIfNegative(bytesToWrite);
        if (fileOffset is < 0 or > MaxFileBytes)
        {
            return new FatIoResult(FatFileError.BadFileOffset, 0);
        }

        FatFileError error = Write(srcBuffer, srcOffset, (uint)fileOffset, bytesToWrite, out int bytesWritten);
        return new FatIoResult(error, bytesWritten);
    }

    internal FatFileError Read(
        byte[] destBuffer,
        int destOffset,
        uint fileOffset,
        int bytesToRead,
        out int bytesRead)
    {
        Debug.Assert(bytesToRead >= 0);
        bytesRead = 0;
        if (bytesToRead == 0)
        {
            return FatFileError.NoError;
        }

        if (destOffset < 0 || destOffset > destBuffer.Length)
        {
            return FatFileError.BadBufferOffset;
        }

        if (fileOffset > bytes)
        {
            return FatFileError.BadFileOffset;
        }

        lock (fileLock)
        {
            if (fileOffset > bytes)
            {
                return FatFileError.BadFileOffset;
            }

            bytesToRead = (int)Math.Min(bytes - fileOffset, (uint)bytesToRead);
            bytesToRead = Math.Min(destBuffer.Length - destOffset, bytesToRead);
            bytesRead = bytesToRead;

            int clusterNumber = (int)(fileOffset / BytesPerCluster);
            int clusterStart = (int)(fileOffset % BytesPerCluster);
            int clusterRemain = (int)Math.Min(BytesPerCluster - (uint)clusterStart, (uint)bytesToRead);

            while (bytesToRead != 0)
            {
                byte[] block = AcquireCluster(clusterNumber);
                try
                {
                    Buffer.BlockCopy(block, clusterStart, destBuffer, destOffset, clusterRemain);
                }
                finally
                {
                    ReleaseCluster(clusterNumber, block, false);
                }

                destOffset += clusterRemain;
                bytesToRead -= clusterRemain;
                clusterStart = 0;
                clusterRemain = (int)Math.Min(BytesPerCluster, (uint)bytesToRead);
                clusterNumber++;
            }
        }

        // Port optimization: FAT stores only a last-access *date*. The original took the parent's dirLock and
        // touched the directory block on every read; only do that the first time this instance is read each day.
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (today != lastAccessDateRecorded)
        {
            lastAccessDateRecorded = today;
            UpdateLastAccessTime();
        }

        return FatFileError.NoError;
    }

    private bool LockedAllocateFileSpace(uint proposedFileBytes)
    {
        Debug.Assert(bytes == 0);
        Debug.Assert(blockIndex.Count == 0);

        int newLength = (int)((proposedFileBytes + BytesPerCluster - 1) / BytesPerCluster);
        if (!FatVolume.Fat.AllocateChain(0, newLength, out int allocStart, out int currentLength))
        {
            return false;
        }

        blockIndex.Append(allocStart, currentLength);
        bytes = (uint)Math.Min(proposedFileBytes, (ulong)currentLength * BytesPerCluster);

        if (!LockedGrowFileSpace(proposedFileBytes))
        {
            FatVolume.Fat.TruncateChain(blockIndex, 0);
            Debug.Assert(blockIndex.Count == 0);
            bytes = 0;
            return false;
        }

        return true;
    }

    private bool LockedGrowFileSpace(uint proposedFileBytes)
    {
        Debug.Assert(bytes != 0);
        int oldChainLength = blockIndex.Count;
        int newChainLength = (int)((proposedFileBytes + BytesPerCluster - 1) / BytesPerCluster);

        int currentLength = oldChainLength;
        Debug.Assert(currentLength <= newChainLength);
        while (currentLength != newChainLength)
        {
            int allocLength = Math.Min(Fat.MaxAllocationLength, newChainLength - currentLength);
            if (FatVolume.Fat.GrowChain(blockIndex, allocLength, out int extensionLength))
            {
                currentLength += extensionLength;
            }
            else
            {
                FatVolume.Fat.TruncateChain(blockIndex, oldChainLength);
                return false;
            }
        }

        return true;
    }

    private void LockedZeroFileRegion(uint start, uint length)
    {
        int clusterNumber = (int)(start / BytesPerCluster);
        int clusterStart = (int)(start % BytesPerCluster);

        if (clusterStart != 0)
        {
            int trim = (int)Math.Min(BytesPerCluster - (uint)clusterStart, length);
            byte[] cluster = AcquireCluster(clusterNumber);
            Array.Clear(cluster, clusterStart, trim);
            ReleaseCluster(clusterNumber, cluster, true);
            length -= (uint)trim;
            clusterNumber++;
        }

        while (length >= BytesPerCluster)
        {
            ZeroCluster(clusterNumber);
            length -= BytesPerCluster;
            clusterNumber++;
        }

        if (length != 0)
        {
            byte[] cluster = AcquireCluster(clusterNumber);
            Array.Clear(cluster, 0, (int)length);
            ReleaseCluster(clusterNumber, cluster, true);
        }
    }

    private void LockedCopyFileRegion(byte[] srcBuffer, int srcOffset, uint fileOffset, int length)
    {
        int clusterNumber = (int)(fileOffset / BytesPerCluster);
        int clusterStart = (int)(fileOffset % BytesPerCluster);

        if (clusterStart != 0)
        {
            int toCopy = Math.Min((int)BytesPerCluster - clusterStart, length);
            byte[] cluster = AcquireCluster(clusterNumber);
            Buffer.BlockCopy(srcBuffer, srcOffset, cluster, clusterStart, toCopy);
            ReleaseCluster(clusterNumber, cluster, true);
            srcOffset += toCopy;
            length -= toCopy;
            clusterNumber++;
        }

        while (length >= BytesPerCluster)
        {
            WriteCluster(clusterNumber, srcBuffer, srcOffset);
            srcOffset += (int)BytesPerCluster;
            length -= (int)BytesPerCluster;
            clusterNumber++;
        }

        if (length != 0)
        {
            byte[] cluster2 = AcquireCluster(clusterNumber);
            Buffer.BlockCopy(srcBuffer, srcOffset, cluster2, 0, length);
            ReleaseCluster(clusterNumber, cluster2, true);
        }
    }

    internal FatFileError Write(
        byte[] srcBuffer,
        int srcOffset,
        uint fileOffset,
        int bytesToWrite,
        out int bytesWritten)
    {
        bytesWritten = 0;

        if (FatVolume.IsReadOnly || IsReadOnly)
        {
            return FatFileError.ReadOnly;
        }

        if (bytesToWrite == 0)
        {
            return FatFileError.NoError;
        }

        if (srcOffset < 0 || srcOffset > srcBuffer.Length)
        {
            return FatFileError.BadBufferOffset;
        }

        if (bytesToWrite > srcBuffer.Length || srcBuffer.Length - srcOffset < bytesToWrite)
        {
            return FatFileError.BadBufferOffset;
        }

        long writeLimit = fileOffset + bytesToWrite;
        if (writeLimit > MaxFileBytes)
        {
            return FatFileError.BadFileOffset;
        }

        lock (fileLock)
        {
            uint oldBytes = bytes;

            if (writeLimit > bytes)
            {
                if (blockIndex.Count == 0)
                {
                    if (!LockedAllocateFileSpace((uint)writeLimit))
                    {
                        return FatFileError.NoSpace;
                    }
                }
                else if (!LockedGrowFileSpace((uint)writeLimit))
                {
                    return FatFileError.NoSpace;
                }

                bytes = (uint)writeLimit;

                if (fileOffset > oldBytes)
                {
                    LockedZeroFileRegion(oldBytes, fileOffset - oldBytes);
                }
            }

            LockedCopyFileRegion(srcBuffer, srcOffset, fileOffset, bytesToWrite);
            bytesWritten = bytesToWrite;

            if (oldBytes == 0u)
            {
                UpdateFirstCluster((uint)FirstCluster);
            }

            UpdateFileSize(bytes);
        }

        Debug.Assert(writeLimit <= bytes);
        Debug.Assert(blockIndex.Count == (bytes + BytesPerCluster - 1) / BytesPerCluster);
        return FatFileError.NoError;
    }

    private bool ValidClusterNumber(int clusterNumber) =>
        clusterNumber >= 0 && clusterNumber < blockIndex.Count;

    private byte[] AcquireCluster(int clusterNumber)
    {
        Debug.Assert(ValidClusterNumber(clusterNumber));
        bool ok = blockIndex.Lookup(clusterNumber, out int blockId);
        Debug.Assert(ok);
        return FatVolume.ClusterCache.BeginQuickBlockOperation((uint)blockId);
    }

    private void ReleaseCluster(int clusterNumber, byte[] buffer, bool dirty)
    {
        Debug.Assert(ValidClusterNumber(clusterNumber));
        bool ok = blockIndex.Lookup(clusterNumber, out int blockId);
        Debug.Assert(ok);
        FatVolume.ClusterCache.EndQuickBlockOperation((uint)blockId, buffer, dirty);
    }

    private void WriteCluster(int clusterNumber, byte[] buffer, int bufferOffset)
    {
        Debug.Assert(ValidClusterNumber(clusterNumber));
        Debug.Assert(buffer.Length >= bufferOffset && buffer.Length - bufferOffset >= BytesPerCluster);
        bool ok = blockIndex.Lookup(clusterNumber, out int blockId);
        Debug.Assert(ok);
        FatVolume.ClusterCache.WriteEntireBlock((uint)blockId, buffer, bufferOffset);
    }

    private void ZeroCluster(int clusterNumber)
    {
        Debug.Assert(ValidClusterNumber(clusterNumber));
        bool ok = blockIndex.Lookup(clusterNumber, out int blockId);
        Debug.Assert(ok);
        FatVolume.ClusterCache.ZeroBlock((uint)blockId);
    }
}

// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/BlockWriter.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using SingFat.Allocation;
using SingFat.Device;
using SingFat.Diagnostics;
using SingFat.OnDisk;
using SingFat.Volume;

namespace SingFat.Cache;

internal interface IBlockWriterUser
{
    byte[] GetDataForWrite(ulong sectorId, int cookie);

    bool TryGetDataForWrite(ulong sectorId, int cookie, out byte[]? buffer);

    void WriteComplete(ulong sectorId, byte[] buffer, int cookie);

    void WriteFailed(ulong sectorId, byte[] buffer, int cookie, bool keepEnqueued);

    void ClearEnqueuedForWrite(ulong sectorId, int cookie);
}

internal readonly record struct BlockWriteRequest(IBlockWriterUser User, ulong SectorId, int UserCookie);

internal sealed class RequestQueue(uint maxLength)
{
    private readonly BlockWriteRequest[] requests = new BlockWriteRequest[maxLength];
    private int head;

    internal int MaxLength => requests.Length;

    internal int Count { get; private set; }

    internal bool Full => Count == requests.Length;

    internal bool Empty => Count == 0;

    internal void Enqueue(IBlockWriterUser user, ulong theSectorId, int userCookie)
    {
        Debug.Assert(!Full);
        int index = (head + Count) % requests.Length;
        requests[index] = new BlockWriteRequest(user, theSectorId, userCookie);
        Count++;
    }

    internal int Drain(Span<BlockWriteRequest> destination)
    {
        int toDrain = Math.Min(Count, destination.Length);
        for (int i = 0; i < toDrain; i++)
        {
            destination[i] = requests[head];
            requests[head] = default;
            head = (head + 1) % requests.Length;
            Count--;
        }

        return toDrain;
    }
}

/// <summary>
/// Port of Singularity's BlockWriter responsible for synchronous or asynchronous dirty-block flushing,
/// enhanced with LBA-sorted batch coalescing for bulk sequential writes.
/// </summary>
internal sealed class BlockWriter : IDisposable
{
    private const int MinimumSleepSecs = 5;
    private const int MaximumSleepSecs = 15;
    private const int MaxCoalescedWriteBytes = 1024 * 1024; // 1 MiB max per coalesced disk write

    private readonly Lock queueLock = new();
    private readonly AutoResetEvent wakeEvent = new(false);
    private readonly Disk disk;
    private readonly RequestQueue requestQueue;
    private readonly bool writesAllowed;

    private volatile bool shutdown;
    private volatile bool strandedDirtyBlocks;
    private Thread? worker;
    private bool diskDirtied;
    private bool disposed;
    private long writebackErrors;

    // Port addition: number of drained batches currently being written by some thread. FlushQueue waits for this
    // to reach zero so FatVolume.Flush() cannot call FlushFileBuffers while another thread's batch is mid-write.
    private readonly object inFlightGate = new();
    private int inFlightBatches;

    internal long WritebackErrors => Interlocked.Read(ref writebackErrors);

    internal BlockWriter(Disk theDisk, uint maxQueueLength, bool areWritesAllowed)
    {
        disk = theDisk;
        writesAllowed = areWritesAllowed;
        requestQueue = new RequestQueue(maxQueueLength);

        if (requestQueue.MaxLength > 0)
        {
            worker = new Thread(WorkerMain) { IsBackground = true, Name = "SingFat.BlockWriter" };
            worker.Start();
        }
    }

    // Original bug (BlockWriter.sg, Shutdown): racy shutdown flag handling and no final drain in synchronous mode,
    // so the last writes (and the clean-shutdown bit) could be lost. The port sets the flag under queueLock, joins
    // the worker, then drains the queue before marking the volume clean.
    internal void Shutdown()
    {
        lock (queueLock)
        {
            shutdown = true;
        }

        if (worker is not null)
        {
            wakeEvent.Set();
            worker.Join();
            worker = null;
        }

        // Drain any writes that were still queued when the worker exited.
        _ = FlushQueue();

        if (diskDirtied)
        {
            Debug.Assert(!FatVolume.Fat.CleanShutdown);

            if (FatVolume.FatVersion == FatVersion.Fat32)
            {
                var fat32 = (Fat32)FatVolume.Fat;
                fat32.UpdateFsInfo32();
            }

            FatVolume.Fat.CleanShutdown = true;

            int done = FlushQueue();
            Debug.Assert(done >= 1 || requestQueue.MaxLength == 0 || FatVolume.FatVersion == FatVersion.Fat12);
            disk.Flush();
        }
    }

    private void WorkerMain()
    {
        while (!shutdown)
        {
            int secs = RandomNumberGenerator.GetInt32(MinimumSleepSecs, MaximumSleepSecs);
            _ = wakeEvent.WaitOne(TimeSpan.FromSeconds(secs));
            FatTrace.Log(FatTraceLevel.Debug, "BlockWriter worker flushing.");

            try
            {
                if (diskDirtied && FatVolume.FatVersion == FatVersion.Fat32)
                {
                    var fat32 = (Fat32)FatVolume.Fat;
                    fat32.UpdateFsInfo32();
                }

                // Port addition: blocks that failed to write and could not be re-queued (queue full) stay Dirty but
                // off the queue; put them back so they are not stranded until the next explicit Flush/Unmount.
                if (strandedDirtyBlocks)
                {
                    strandedDirtyBlocks = false;
                    FatVolume.NonClusterCache.RequeueUnqueuedDirtyBlocks();
                    FatVolume.ClusterCache.RequeueUnqueuedDirtyBlocks();
                }

                _ = FlushQueue();
            }
            catch (IOException ex)
            {
                FatTrace.Log(FatTraceLevel.Error, $"BlockWriter worker flush failed (will retry): {ex.Message}");
            }
        }
    }

    internal int FlushQueue()
    {
        int totalDone = 0;
        for (; ; )
        {
            BlockWriteRequest[] batch;
            int drained;

            lock (queueLock)
            {
                if (requestQueue.Empty)
                {
                    break;
                }

                batch = new BlockWriteRequest[requestQueue.Count];
                drained = requestQueue.Drain(batch);
            }

            if (drained > 0)
            {
                WriteBatchTracked(batch, drained);
                totalDone += drained;
            }
        }

        lock (inFlightGate)
        {
            while (inFlightBatches > 0)
            {
                _ = Monitor.Wait(inFlightGate);
            }
        }

        return totalDone;
    }

    private void WriteBatchTracked(BlockWriteRequest[] batch, int count)
    {
        lock (inFlightGate)
        {
            inFlightBatches++;
        }

        try
        {
            WriteBatch(batch, count);
        }
        finally
        {
            lock (inFlightGate)
            {
                inFlightBatches--;
                Monitor.PulseAll(inFlightGate);
            }
        }
    }

    private void EnsureDiskMarkedDirty()
    {
        if (diskDirtied)
        {
            return;
        }

        bool shouldClearCleanBit = false;
        lock (queueLock)
        {
            if (!diskDirtied)
            {
                diskDirtied = true;
                shouldClearCleanBit = true;
            }
        }

        if (shouldClearCleanBit)
        {
            FatVolume.Fat.CleanShutdown = false;
        }
    }

    private void WriteSingleBlock(IBlockWriterUser user, ulong sectorId, int cookie)
    {
        Debug.Assert(writesAllowed);
        EnsureDiskMarkedDirty();

        byte[] data = user.GetDataForWrite(sectorId, cookie);
        if (FatTrace.IsEnabled(FatTraceLevel.Debug))
        {
            FatTrace.Log(FatTraceLevel.Debug, $"BlockWriter: writing sector {sectorId} ({data.Length} bytes).");
        }

        byte[]? doneData;
        try
        {
            doneData = disk.Write(sectorId, data);
        }
        catch
        {
            RollbackSingleFailedWrite(user, sectorId, data, cookie);
            throw;
        }

        if (doneData is null)
        {
            RollbackSingleFailedWrite(user, sectorId, data, cookie);
            throw new IOException($"Failed to write sector {sectorId}.");
        }

        user.WriteComplete(sectorId, doneData, cookie);
    }

    private void RollbackSingleFailedWrite(IBlockWriterUser user, ulong sectorId, byte[] data, int cookie)
    {
        bool canRequeue = requestQueue.MaxLength > 0;

        // Restore the slot to Dirty BEFORE re-enqueuing so another thread cannot call GetDataForWrite
        // while the slot is still in WritePending.
        user.WriteFailed(sectorId, data, cookie, keepEnqueued: canRequeue);

        if (!canRequeue)
        {
            return;
        }

        bool reEnqueued = false;
        lock (queueLock)
        {
            if (!requestQueue.Full)
            {
                requestQueue.Enqueue(user, sectorId, cookie);
                reEnqueued = true;
            }
        }

        if (!reEnqueued)
        {
            user.ClearEnqueuedForWrite(sectorId, cookie);
            strandedDirtyBlocks = true;
        }
    }

    private void RollbackFailedBatchRun(BlockWriteRequest[] batch, int runStart, List<byte[]> runBuffers, int batchCount)
    {
        bool canRequeue = requestQueue.MaxLength > 0;

        // Restore all WritePending slots in the failed run back to Dirty BEFORE re-enqueuing any of them.
        for (int k = 0; k < runBuffers.Count; k++)
        {
            BlockWriteRequest req = batch[runStart + k];
            req.User.WriteFailed(req.SectorId, runBuffers[k], req.UserCookie, keepEnqueued: canRequeue);
        }

        int remainingStart = runStart + runBuffers.Count;
        int remainingCount = batchCount - remainingStart;

        if (!canRequeue)
        {
            for (int j = 0; j < remainingCount; j++)
            {
                BlockWriteRequest req = batch[remainingStart + j];
                req.User.ClearEnqueuedForWrite(req.SectorId, req.UserCookie);
            }

            return;
        }

        bool[] runReEnqueued = new bool[runBuffers.Count];
        bool[] remainingReEnqueued = remainingCount > 0 ? new bool[remainingCount] : [];

        lock (queueLock)
        {
            for (int k = 0; k < runBuffers.Count; k++)
            {
                if (!requestQueue.Full)
                {
                    BlockWriteRequest req = batch[runStart + k];
                    requestQueue.Enqueue(req.User, req.SectorId, req.UserCookie);
                    runReEnqueued[k] = true;
                }
            }

            for (int j = 0; j < remainingCount; j++)
            {
                if (!requestQueue.Full)
                {
                    BlockWriteRequest req = batch[remainingStart + j];
                    requestQueue.Enqueue(req.User, req.SectorId, req.UserCookie);
                    remainingReEnqueued[j] = true;
                }
            }
        }

        for (int k = 0; k < runBuffers.Count; k++)
        {
            if (!runReEnqueued[k])
            {
                BlockWriteRequest req = batch[runStart + k];
                req.User.ClearEnqueuedForWrite(req.SectorId, req.UserCookie);
                strandedDirtyBlocks = true;
            }
        }

        for (int j = 0; j < remainingCount; j++)
        {
            if (!remainingReEnqueued[j])
            {
                BlockWriteRequest req = batch[remainingStart + j];
                req.User.ClearEnqueuedForWrite(req.SectorId, req.UserCookie);
                strandedDirtyBlocks = true;
            }
        }
    }

    // Port extension: answers the TODO in BlockWriter.sg:244-251. Batches are sorted by LBA and contiguous blocks are
    // merged into single writes of up to MaxCoalescedWriteBytes (the original wrote one block per request).
    private void WriteBatch(BlockWriteRequest[] batch, int count)
    {
        Debug.Assert(writesAllowed);
        EnsureDiskMarkedDirty();

        if (count == 1)
        {
            BlockWriteRequest only = batch[0];
            WriteSingleBlock(only.User, only.SectorId, only.UserCookie);
            return;
        }

        // Sort ascending by LBA so FAT/metadata and contiguous file clusters coalesce into bulk sequential writes.
        batch.AsSpan(0, count).Sort(static (a, b) => a.SectorId.CompareTo(b.SectorId));

        List<byte[]> runBuffers = [];
        int index = 0;

        while (index < count)
        {
            BlockWriteRequest first = batch[index];
            byte[] firstData = first.User.GetDataForWrite(first.SectorId, first.UserCookie);

            runBuffers.Clear();
            runBuffers.Add(firstData);

            int runStart = index;
            int runEnd = index + 1;
            int runBytes = firstData.Length;
            int blockSize = firstData.Length;
            ulong nextExpectedSector = first.SectorId + (ulong)(blockSize / Disk.BytesPerSector);

            while (runEnd < count && runBytes + blockSize <= MaxCoalescedWriteBytes)
            {
                BlockWriteRequest candidate = batch[runEnd];
                if (!ReferenceEquals(candidate.User, first.User) ||
                    candidate.SectorId != nextExpectedSector)
                {
                    break;
                }

                // Non-blocking acquisition while holding earlier WritePending blocks prevents AB-BA deadlocks.
                if (!candidate.User.TryGetDataForWrite(candidate.SectorId, candidate.UserCookie, out byte[]? candidateData))
                {
                    break;
                }

                runBuffers.Add(candidateData!);
                runBytes += candidateData!.Length;
                nextExpectedSector += (ulong)(candidateData.Length / Disk.BytesPerSector);
                runEnd++;
            }

            if (runBuffers.Count == 1)
            {
                if (FatTrace.IsEnabled(FatTraceLevel.Debug))
                {
                    FatTrace.Log(FatTraceLevel.Debug, $"BlockWriter: writing sector {first.SectorId} ({firstData.Length} bytes).");
                }

                byte[]? doneData;
                try
                {
                    doneData = disk.Write(first.SectorId, firstData);
                }
                catch
                {
                    RollbackFailedBatchRun(batch, runStart, runBuffers, count);
                    throw;
                }

                if (doneData is null)
                {
                    RollbackFailedBatchRun(batch, runStart, runBuffers, count);
                    throw new IOException($"Failed to write sector {first.SectorId}.");
                }

                first.User.WriteComplete(first.SectorId, doneData, first.UserCookie);
            }
            else
            {
                if (FatTrace.IsEnabled(FatTraceLevel.Debug))
                {
                    FatTrace.Log(
                        FatTraceLevel.Debug,
                        $"BlockWriter: writing coalesced {runBuffers.Count} blocks at sector {first.SectorId} ({runBytes} bytes).");
                }

                byte[]? doneData;
                byte[] merged = ArrayPool<byte>.Shared.Rent(runBytes);
                try
                {
                    int offset = 0;
                    for (int k = 0; k < runBuffers.Count; k++)
                    {
                        byte[] chunk = runBuffers[k];
                        Buffer.BlockCopy(chunk, 0, merged, offset, chunk.Length);
                        offset += chunk.Length;
                    }

                    doneData = disk.Write(first.SectorId, merged, 0, (uint)runBytes);
                }
                catch
                {
                    RollbackFailedBatchRun(batch, runStart, runBuffers, count);
                    throw;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(merged);
                }

                if (doneData is null)
                {
                    RollbackFailedBatchRun(batch, runStart, runBuffers, count);
                    throw new IOException($"Failed to write coalesced {runBuffers.Count} blocks at sector {first.SectorId}.");
                }

                for (int k = 0; k < runBuffers.Count; k++)
                {
                    BlockWriteRequest req = batch[runStart + k];
                    req.User.WriteComplete(req.SectorId, runBuffers[k], req.UserCookie);
                }
            }

            index = runEnd;
        }
    }

    internal bool Enqueue(IBlockWriterUser user, ulong sectorId, int userCookie)
    {
        Debug.Assert(writesAllowed);

        if (requestQueue.MaxLength == 0)
        {
            WriteSingleBlock(user, sectorId, userCookie);
            return true;
        }

        BlockWriteRequest[]? overflowBatch = null;
        int drained = 0;

        lock (queueLock)
        {
            if (requestQueue.Full)
            {
                // Drain half the queue so sequential writes sort and coalesce into large contiguous transfers.
                int toDrain = Math.Max(1, requestQueue.Count / 2);
                overflowBatch = new BlockWriteRequest[toDrain];
                drained = requestQueue.Drain(overflowBatch);
            }

            requestQueue.Enqueue(user, sectorId, userCookie);
        }

        if (overflowBatch is not null && drained > 0)
        {
            if (FatTrace.IsEnabled(FatTraceLevel.Debug))
            {
                FatTrace.Log(
                    FatTraceLevel.Debug,
                    $"BlockWriter: queue full, flushing sorted batch of {drained} blocks synchronously.");
            }

            WriteBatchOnCallerThread(overflowBatch, drained);
        }

        return true;
    }

    private void WriteBatchOnCallerThread(BlockWriteRequest[] batch, int count)
    {
        // Original design issue: when the queue is full, the batch is written on the thread that is enqueuing a
        // block, i.e. in the middle of some unrelated FAT/directory/file update holding its locks. Throwing an
        // IOException from here (for other blocks) would abandon that update half-done (e.g. a half-linked chain).
        // The failed blocks are already rolled back to Dirty and re-queued, so log and let Flush/Unmount retry.
        try
        {
            WriteBatchTracked(batch, count);
        }
        catch (IOException ex)
        {
            _ = Interlocked.Increment(ref writebackErrors);
            FatTrace.Log(FatTraceLevel.Error, $"BlockWriter: background write-back failed (will retry on flush): {ex.Message}");
        }
    }

    internal int QueueCapacity => requestQueue.MaxLength;

    internal int QueuedCount
    {
        get
        {
            lock (queueLock)
            {
                return requestQueue.Count;
            }
        }
    }

    internal void WakeUp() => wakeEvent.Set();

    public void Dispose()
    {
        if (!disposed)
        {
            disposed = true;
            wakeEvent.Dispose();
        }
    }
}

using System.Diagnostics;
using System.Security.Cryptography;

namespace SingFat;

internal interface IBlockWriterUser
{
    byte[] GetDataForWrite(ulong sectorId, int cookie);

    void WriteComplete(ulong sectorId, byte[] buffer, int cookie);
}

internal sealed class RequestQueue(uint maxLength)
{
    private readonly record struct Request(IBlockWriterUser User, ulong SectorId, int UserCookie);

    private readonly Request[] requests = new Request[maxLength];
    private int head;
    private int length;

    internal int MaxLength => requests.Length;

    internal bool Full => length == requests.Length;

    internal bool Empty => length == 0;

    internal void Enqueue(IBlockWriterUser user, ulong theSectorId, int userCookie)
    {
        Debug.Assert(!Full);
        int index = (head + length) % requests.Length;
        requests[index] = new Request(user, theSectorId, userCookie);
        length++;
    }

    internal void Dequeue(out IBlockWriterUser user, out ulong sectorId, out int userCookie)
    {
        Debug.Assert(length != 0);
        Request req = requests[head];
        user = req.User;
        sectorId = req.SectorId;
        userCookie = req.UserCookie;
        head = (head + 1) % MaxLength;
        length--;
    }
}

/// <summary>
/// Port of Singularity's BlockWriter responsible for synchronous or asynchronous dirty-block flushing.
/// </summary>
internal sealed class BlockWriter : IDisposable
{
    private const int MinimumSleepSecs = 5;
    private const int MaximumSleepSecs = 15;

    private readonly Lock queueLock = new();
    private readonly AutoResetEvent wakeEvent = new(false);
    private readonly Disk disk;
    private readonly RequestQueue requestQueue;
    private readonly bool writesAllowed;

    private volatile bool shutdown;
    private Thread? worker;
    private bool diskDirtied;
    private bool disposed;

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
        FlushQueue();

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
            wakeEvent.WaitOne(TimeSpan.FromSeconds(secs));
            FatTrace.Log(FatTraceLevel.Debug, "BlockWriter worker flushing.");

            if (diskDirtied && FatVolume.FatVersion == FatVersion.Fat32)
            {
                var fat32 = (Fat32)FatVolume.Fat;
                fat32.UpdateFsInfo32();
            }

            FlushQueue();
        }
    }

    internal int FlushQueue()
    {
        int done = 0;
        for (; ; )
        {
            IBlockWriterUser? user;
            ulong sectorId;
            int userCookie;

            lock (queueLock)
            {
                if (requestQueue.Empty)
                {
                    break;
                }

                requestQueue.Dequeue(out user, out sectorId, out userCookie);
            }

            if (user is not null)
            {
                WriteBlock(user, sectorId, userCookie);
                done++;
            }
        }

        return done;
    }

    private void WriteBlock(IBlockWriterUser user, ulong sectorId, int cookie)
    {
        Debug.Assert(writesAllowed);

        if (!diskDirtied)
        {
            diskDirtied = true;
            FatVolume.Fat.CleanShutdown = false;
        }

        byte[] data = user.GetDataForWrite(sectorId, cookie);
        if (FatTrace.IsEnabled(FatTraceLevel.Debug))
        {
            FatTrace.Log(FatTraceLevel.Debug, $"BlockWriter: writing sector {sectorId} ({data.Length} bytes).");
        }

        byte[]? doneData = disk.Write(sectorId, data);
        if (doneData is null)
        {
            throw new IOException($"Failed to write sector {sectorId}.");
        }

        user.WriteComplete(sectorId, doneData, cookie);
    }

    internal bool Enqueue(IBlockWriterUser user, ulong sectorId, int userCookie)
    {
        Debug.Assert(writesAllowed);

        IBlockWriterUser? pushUser = null;
        ulong pushSectorId = 0;
        int pushUserCookie = 0;

        if (requestQueue.MaxLength == 0)
        {
            pushUser = user;
            pushSectorId = sectorId;
            pushUserCookie = userCookie;
        }
        else
        {
            lock (queueLock)
            {
                if (requestQueue.Full)
                {
                    requestQueue.Dequeue(out pushUser, out pushSectorId, out pushUserCookie);
                }

                requestQueue.Enqueue(user, sectorId, userCookie);
            }
        }

        if (pushUser is not null)
        {
            if (requestQueue.MaxLength > 0)
            {
                FatTrace.Log(FatTraceLevel.Debug, $"BlockWriter: queue full, pushing sector {pushSectorId} synchronously.");
            }

            WriteBlock(pushUser, pushSectorId, pushUserCookie);
        }

        return true;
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

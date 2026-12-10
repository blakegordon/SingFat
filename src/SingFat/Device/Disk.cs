// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Disk.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Diagnostics;
using SingFat.Diagnostics;
using SingFat.Device.Models;

namespace SingFat.Device;

/// <summary>
/// Port of Singularity's Disk wrapper, backed by an <see cref="IBlockDevice"/>.
/// </summary>
internal sealed class Disk(IBlockDevice device)
{
    internal const int BytesPerSector = 512;

    private readonly Lock ioLock = new();
    private long readOperations;
    private long writeOperations;
    private long sectorsRead;
    private long sectorsWritten;

    internal string Name => device.Name;

    internal ulong StartSector => (ulong)device.StartSector;

    internal ulong TotalSectors => (ulong)device.TotalSectors;

    internal DiskAttributes DiskAttributes => device.Attributes;

    internal long ReadOperations => Interlocked.Read(ref readOperations);

    internal long WriteOperations => Interlocked.Read(ref writeOperations);

    internal long SectorsRead => Interlocked.Read(ref sectorsRead);

    internal long SectorsWritten => Interlocked.Read(ref sectorsWritten);

    internal byte[]? Read(ulong sectorId, ulong length)
    {
        Debug.Assert(sectorId < TotalSectors);
        byte[] data = new byte[length];
        return Read(sectorId, data);
    }

    internal byte[]? Read(ulong sectorId, byte[] data)
    {
        Debug.Assert(sectorId < TotalSectors);
        Debug.Assert(data.Length % BytesPerSector == 0);

        bool ok;
        lock (ioLock)
        {
            ok = device.ReadSectors((long)sectorId, data);
        }

        if (ok)
        {
            _ = Interlocked.Increment(ref readOperations);
            _ = Interlocked.Add(ref sectorsRead, data.Length / BytesPerSector);
            return data;
        }

        FatTrace.Log(FatTraceLevel.Warning, $"Disk '{Name}' read failed at sector {sectorId} ({data.Length} bytes).");
        return null;
    }

    internal byte[]? Write(ulong sectorId, byte[] data) =>
        Write(sectorId, data, 0, (uint)data.Length);

    internal byte[]? Write(ulong sectorId, byte[] data, uint dataStart, uint dataBytesToWrite)
    {
        Debug.Assert(sectorId < TotalSectors);
        Debug.Assert(dataBytesToWrite % BytesPerSector == 0);
        Debug.Assert(dataStart <= data.Length);
        Debug.Assert(dataStart + dataBytesToWrite <= data.Length);

        bool ok;
        lock (ioLock)
        {
            ok = device.WriteSectors((long)sectorId, data.AsSpan((int)dataStart, (int)dataBytesToWrite));
        }

        if (ok)
        {
            _ = Interlocked.Increment(ref writeOperations);
            _ = Interlocked.Add(ref sectorsWritten, dataBytesToWrite / BytesPerSector);
            return data;
        }

        FatTrace.Log(FatTraceLevel.Warning, $"Disk '{Name}' write failed at sector {sectorId} ({dataBytesToWrite} bytes).");
        return null;
    }

    internal void Flush()
    {
        lock (ioLock)
        {
            device.Flush();
        }
    }
}

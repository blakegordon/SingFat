# SingFat Architecture & Porting Notes

This document maps the .NET port back to the original Singularity RDK 2.0 sources
(`base/Services/Fat/Fs/*.sg`) and records every place where the port **fixes an original bug** or
**adds new design**. In code these are marked with `// Original bug (...)` and `// Port extension` /
`// Port addition` / `// Port optimization` comments, so `git grep "Original bug"` gives you the full list.

## 1. Layers

```mermaid
flowchart TD
  subgraph Hosts["Hosts (port extensions)"]
    CLI["SingFat.Cli<br/>format / ls / cat / copy"]
    WFS["SingFat.WinFsp<br/>SingFatFileSystem (WinFsp callbacks)"]
  end
  FV["FatVolume (FatVolume.sg)<br/>static mount state + public API"]
  PO["PathOpen / PathUtils (PathOpen.sg, PathUtils.sg)"]
  DIR["FatDirectory (Directory.sg)<br/>OpenHash/DHashtable name index, entry Bitmap"]
  FILE["FatFile (File.sg)<br/>BlockIndex cluster map"]
  FAT["Fat12 / Fat16 / Fat32 (Fat*.sg)<br/>allocation Bitmap + FAT chains"]
  BC["BlockCache x2 (BlockCache.sg)<br/>'Sector' cache: reserved+FAT+FAT12/16 root<br/>'Cluster' cache: data region"]
  BW["BlockWriter (BlockWriter.sg)<br/>write-behind queue + worker thread"]
  DISK["Disk (Disk.sg)"]
  DEV["IBlockDevice (replaces DiskDeviceContract)<br/>Memory / File / WindowsVolume"]

  CLI --> FV
  WFS --> FV
  FV --> PO --> DIR
  DIR --> FILE
  DIR --> BC
  FILE --> FAT
  FILE --> BC
  FAT --> BC
  BC --> BW --> DISK
  BC --> DISK --> DEV
```

* **FatVolume** stays a static singleton, as in the original (one mounted volume per process).
* **FsObject** is the refcounted base class for `FatDirectory` and `FatFile`. Open objects are tracked in
  their parent's `openFsObjects`. Closed objects go into `DirectoryCache`/`FileCache` (`FsObjectCache`, an
  LRU keyed by first cluster), so reopening them is cheap.
* **BlockCache** is an n-way set-associative LRU cache. Slot states:

```mermaid
stateDiagram-v2
  [*] --> Unused
  Unused --> ReadPending: miss (BeginQuickBlockOperation)
  ReadPending --> CleanBorrowed: disk read ok
  ReadPending --> Unused: disk read failed (port extension)
  Clean --> CleanBorrowed: hit
  CleanBorrowed --> Clean: release unmodified
  CleanBorrowed --> Dirty: release modified (enqueue)
  Dirty --> DirtyBorrowed: hit
  DirtyBorrowed --> Dirty: release
  Dirty --> WritePending: BlockWriter takes buffer
  WritePending --> Clean: disk write ok
  WritePending --> Dirty: disk write failed (port extension)
  Clean --> Unused: evicted (LRU)
```

* **Cookie**: the `int cookie` passed between `BlockCache` and `BlockWriter` is the slot's index within its
  cache line (same as the original).

## 2. Lock order

Take locks top to bottom; never take a higher lock while holding a lower one.

1. Parent `FatDirectory.dirLock` → child `FatDirectory.dirLock`
2. `FatFile.fileLock` (a file read or write may then take its parent's `dirLock` to update the entry)
3. `Fat*.fatLock`
4. `BlockCache` line monitor (`Monitor.Enter(cacheLine)`)
5. `BlockWriter.queueLock` / `inFlightGate`
6. `Disk.ioLock` → device `ioLock`

An open child holds a reference on its parent (port fix, below). That reference is released *after* the
child's `dirLock` is dropped, which keeps the release consistent with this order.

The WinFsp host mounts with `Synchronized = true`, so WinFsp serializes all callbacks behind one lock. The
BlockWriter worker and the interactive hotkey thread run outside that lock.

## 3. Original bugs fixed by the port

| Original (`.sg`) | Bug | Port fix |
|---|---|---|
| `BlockCache.sg:200` | `BytesPerSector` getter returned `sectorsPerBlock` | `BlockCache.BytesPerSector` |
| `BlockCache.sg:898` | `ValidateAllClean` condition could never fire | `BlockCache.ValidateAllClean` |
| `BlockCache.sg:456,488,493` | Block enqueued while still `DirtyBorrowed`, which deadlocked the sync writer | Enqueue deferred to `EndQuickBlockOperation` via `EnqueuedForWrite` |
| `BlockCache.sg:643-659` | `Pulse` instead of `PulseAll`, plus no pulse on the enqueue path (lost wakeups) | `PulseAll` on every release |
| `BlockWriter.sg` `Shutdown` | Racy shutdown flag; no final drain in sync mode | Flag set under lock; join, then drain before marking clean |
| `Directory.sg` | Static root directory not reset on unmount | `FatDirectory.ResetRootDirectory` |
| `Directory.sg` `LockedGetName` | Modulo vs. absolute entry offset comparison | `FatDirectory.LockedGetName` |
| `Directory.sg:296-311` | Grown directory clusters not zeroed (CHKDSK "trailing folder entries") | `LockedProvisionDirectory` zeroes new clusters |
| `Directory.sg:1826-1857, 2192-2255` | An open child didn't pin its parent, so the parent could be evicted and re-created, letting an open file be deleted (cross-link) or opened twice | `LockedAddOpenFsObject` / `CloseOpenFsObject` pin the parent |
| `DirectoryEntry.sg` `MutableAttributes` | Setter cleared the Directory/Archive bits | `DirectoryEntry.MutableAttributes` |
| `DirectoryEntry.sg` / `LongDirectoryEntry.sg:412-424` | Non-ASCII chars kept in 8.3 names, then `(byte)`-cast (U+4E00 → `0x00` hides the rest of the directory; U+05E5 → `0xE5` marks the entry deleted); `\|` accepted | Short names restricted to printable ASCII; `0xE5` stored as `0x05` |
| `Format.sg` `GetSanitizedVolumeLabel` | Tested the output buffer instead of the input label | `FatFormatter.GetSanitizedVolumeLabel` |
| `LongDirectoryEntry.sg` `GetExtensionStart` | Ignored the `start` offset | `LongDirectoryEntry.GetExtensionStart` |
| `Bpb.sg` | FAT type partly decided by layout (`FatSize16 != 0`); no FAT-size check; FSInfo bound off by one | Type by cluster count only; layout mismatch and undersized FATs rejected |
| `Fat32.sg` `TruncateChain` | Freed the tail before writing EOC on the new tail (outside `fatLock`) | EOC written first (matches Fat12/16) |
| `Fat*.sg` chain walks | No guard against corrupt links (0/1, out of range) or cycles, so it could free FAT[0], write past the table, or loop forever | Bounded walks that stop with an error trace |
| `Fat32.sg` `UpdateFsInfo32` | Rescanned the bitmap and re-dirtied FSInfo on every writer tick (idle writes); wrote `0` instead of `0xFFFFFFFF` for "no hint" | Skipped when the free count is unchanged; only dirtied when a value changes |

## 4. Port extensions (new design, no `.sg` counterpart)

| Area | What | Where |
|---|---|---|
| Device seam | `IBlockDevice` replaces the `DiskDeviceContract` channel; `MemoryBlockDevice`, `FileBlockDevice`, `WindowsVolumeBlockDevice` | `IBlockDevice.cs`, `*BlockDevice.cs` |
| Raw USB | Removable/USB safety guards, volume lock/dismount, aligned unbuffered I/O, MBR type update, Win32 error logging, verified reopen after sleep/hibernate | `WindowsVolumeBlockDevice.cs` |
| Write coalescing | LBA-sorted batches merged into writes of up to 1 MiB (answers the TODO at `BlockWriter.sg:244-251`) | `BlockWriter.WriteBatch` |
| Failure rollback | `ReadPending→Unused`, `WritePending→Dirty`, re-queue, stranded-block recovery, no exceptions thrown into unrelated metadata updates | `BlockCache`, `BlockWriter` |
| Flush durability | In-flight batch tracking, so `Flush()` can't call `FlushFileBuffers` while another thread's batch is mid-write | `BlockWriter.FlushQueue` |
| Mount safety | Sector-size check (512 B only) and full teardown on a failed mount | `FatVolume.Mount` |
| Files | `Preallocate`, `SetLength` | `FatFile.cs` |
| Last-access | Directory entry touched at most once per file instance per day | `FatFile.Read` |
| Diagnostics | `FatTrace` (replaces `DebugStub`/`Tracing`), cache/IO statistics, `GetCacheSummary`, IL-woven method-entry tracing | `FatTrace.cs`, `FatCacheSummary.cs`, `tools/SingFat.MethodTracer` |
| Hosts | Command-line tool and WinFsp drive-letter host | `src/SingFat.Cli`, `src/SingFat.WinFsp` |

## 5. Sing# constructs and their .NET equivalents

| Sing# | Port |
|---|---|
| `ExHeap` vectors, `[Claims]` ownership transfer | Plain `byte[]`/`char[]`. Ownership is by convention: a buffer returned by `BeginQuickBlockOperation` must go back via `EndQuickBlockOperation`. |
| Channels/contracts (`DiskDeviceContract`, `DirectoryServiceContract`) | Direct method calls (`IBlockDevice`, `FatVolume` static API) |
| `ref` struct overlays on sector buffers | `MemoryMarshal.AsRef<T>` over `Span<byte>` with explicit-layout structs |
| `DiskEndpointPool` (concurrent I/O) | A single `Disk.ioLock`. This is simpler but serializes all I/O; it's the main perf limitation left. |

## 6. Known limitations

* Only 512-byte sectors are supported (4Kn devices and 4K-BPB images are refused at mount).
* WinFsp host: no rename, timestamps and attributes aren't settable, and callbacks are serialized.
* Reads go one cluster per disk I/O, with no read-ahead.
* The IL method tracer is woven into Release builds too, which blocks inlining of tiny helpers.

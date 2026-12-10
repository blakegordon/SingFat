# SingFat Architecture & Porting Notes

This document maps the .NET port back to the original [Singularity RDK 2.0](https://github.com/TeddyAlbina/Singularity-RDK) sources
([`base/Services/Fat/Fs/*.sg`](https://github.com/TeddyAlbina/Singularity-RDK/tree/master/base/Services/Fat/Fs)) and records every place where the port **fixes an original bug** or
**adds new design**. In code these are marked with `// Original bug (...)` and `// Port extension` /
`// Port addition` / `// Port optimization` comments, so `git grep "Original bug"` gives you the full list.

## 1. Layers

Source files under `src/SingFat/` follow these layers, and each folder is its own namespace (`SingFat.Device`, `SingFat.Cache`, `SingFat.Allocation`, `SingFat.OnDisk`, `SingFat.Directories`, `SingFat.Files`, `SingFat.Volume`, `SingFat.Diagnostics`). The folders `Directories` and `Files` are plural on purpose: namespaces named `SingFat.Directory` / `SingFat.File` would shadow `System.IO.Directory` / `File` for every `SingFat.*` namespace (the method tracer also finds its marker types by their namespaced names, in `SingFat.Diagnostics`). The `Volume`, `Files`, `Directories` and `Device` folders each have a `Models/` subfolder (e.g. `SingFat.Volume.Models`) for the plain data types (settings, results, statistics, error codes and enums), to keep them out of the way when reading the logic.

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
| [`BlockCache.sg:200`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/BlockCache.sg#L200) | `BytesPerSector` getter returned `sectorsPerBlock` | [`BlockCache.cs#L125`](../src/SingFat/Cache/BlockCache.cs#L125) (`BytesPerSector`) |
| [`BlockCache.sg:891-905`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/BlockCache.sg#L891-L905) | `ValidateAllClean` condition could never fire | [`BlockCache.cs#L908`](../src/SingFat/Cache/BlockCache.cs#L908) (`ValidateAllClean`) |
| [`BlockCache.sg:456-494`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/BlockCache.sg#L456-L494) | Block enqueued while still `DirtyBorrowed`, which deadlocked the sync writer | Enqueue deferred to [`EndQuickBlockOperation`](../src/SingFat/Cache/BlockCache.cs#L580) via [`EnqueuedForWrite`](../src/SingFat/Cache/BlockCache.cs#L40) |
| [`BlockCache.sg:643-659`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/BlockCache.sg#L643-L659) | `Pulse` instead of `PulseAll`, plus no pulse on the enqueue path (lost wakeups) | [`BlockCache.cs#L634`](../src/SingFat/Cache/BlockCache.cs#L634) (`PulseAll` on every release) |
| [`BlockWriter.sg:180`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/BlockWriter.sg#L180) | Racy shutdown flag; no final drain in sync mode | [`BlockWriter.cs#L113`](../src/SingFat/Cache/BlockWriter.cs#L113) (`Shutdown`: flag under lock, join, then drain before marking clean) |
| [`Directory.sg:2349-2360`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Directory.sg#L2349-L2360) | Static root directory not reset on unmount | [`FatDirectory.cs#L2105`](../src/SingFat/Directories/FatDirectory.cs#L2105) (`ResetRootDirectory`) |
| [`Directory.sg:1955`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Directory.sg#L1955) | `LockedGetName` modulo vs. absolute entry offset comparison | [`FatDirectory.cs#L1577`](../src/SingFat/Directories/FatDirectory.cs#L1577) (`LockedGetName`) |
| [`Directory.sg:296-311`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Directory.sg#L296-L311) | Grown directory clusters not zeroed (CHKDSK "trailing folder entries") | [`FatDirectory.cs#L231`](../src/SingFat/Directories/FatDirectory.cs#L231) (`LockedProvisionDirectory` zeroes new clusters) |
| [`Directory.sg:1850`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Directory.sg#L1850), [`2239`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Directory.sg#L2239) | An open child didn't pin its parent, so the parent could be evicted and re-created, letting an open file be deleted (cross-link) or opened twice | [`LockedAddOpenFsObject`](../src/SingFat/Directories/FatDirectory.cs#L1439) / [`CloseOpenFsObject`](../src/SingFat/Directories/FatDirectory.cs#L1479) pin the parent |
| [`DirectoryEntry.sg:363`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/DirectoryEntry.sg#L363) | `MutableAttributes` setter cleared the Directory/Archive bits | [`DirectoryEntry.cs#L208`](../src/SingFat/Directories/DirectoryEntry.cs#L208) (`MutableAttributes`) |
| [`DirectoryEntry.sg:485`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/DirectoryEntry.sg#L485) / [`LongDirectoryEntry.sg:412-424`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/LongDirectoryEntry.sg#L412-L424) | Non-ASCII chars kept in 8.3 names, then `(byte)`-cast (U+4E00 → `0x00` hides the rest of the directory; U+05E5 → `0xE5` marks the entry deleted); `\|` accepted | [`DirectoryEntry.cs#L382`](../src/SingFat/Directories/DirectoryEntry.cs#L382) (ASCII-only short names), [`#L497`](../src/SingFat/Directories/DirectoryEntry.cs#L497) (`0xE5` → `0x05`) |
| [`Format.sg:461`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Format.sg#L461) | `GetSanitizedVolumeLabel` tested the output buffer instead of the input label | [`FatFormatter.cs#L389`](../src/SingFat/Volume/FatFormatter.cs#L389) (`GetSanitizedVolumeLabel`) |
| [`LongDirectoryEntry.sg:375`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/LongDirectoryEntry.sg#L375) | `GetExtensionStart` ignored the `start` offset | [`LongDirectoryEntry.cs#L447`](../src/SingFat/Directories/LongDirectoryEntry.cs#L447) (`GetExtensionStart`) |
| [`BPB.sg:607-635`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/BPB.sg#L607-L635) | FAT type partly decided by layout (`FatSize16 != 0`); no FAT-size check; FSInfo bound off by one | [`Bpb.cs#L584-L625`](../src/SingFat/OnDisk/Bpb.cs#L584-L625) (type by cluster count, layout mismatch & undersized FAT rejected) |
| [`Fat32.sg:484`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Fat32.sg#L484) | `TruncateChain` freed the tail before writing EOC on the new tail (outside `fatLock`) | [`Fat32.cs#L365`](../src/SingFat/Allocation/Fat32.cs#L365) (EOC written first, matching Fat12/16) |
| [`Fat32.sg:531`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Fat32.sg#L531) (`Fat*.sg` chain walks) | No guard against corrupt links (0/1, out of range) or cycles, so it could free FAT[0], write past the table, or loop forever | Bounded walks in [`Fat32.cs#L449`](../src/SingFat/Allocation/Fat32.cs#L449), [`Fat16.cs#L437`](../src/SingFat/Allocation/Fat16.cs#L437), [`Fat12.cs#L272`](../src/SingFat/Allocation/Fat12.cs#L272) |
| [`Fat32.sg:717`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Fat32.sg#L717) | `UpdateFsInfo32` rescanned the bitmap and re-dirtied FSInfo on every writer tick (idle writes); wrote `0` instead of `0xFFFFFFFF` for "no hint" | [`Fat32.cs#L586`](../src/SingFat/Allocation/Fat32.cs#L586) (skipped when free count unchanged; dirtied only on change) |

## 4. Port extensions (new design, no `.sg` counterpart)

| Area | What | Where |
|---|---|---|
| Device seam | `IBlockDevice` replaces the `DiskDeviceContract` channel; `MemoryBlockDevice`, `FileBlockDevice`, `WindowsVolumeBlockDevice` | [`IBlockDevice.cs`](../src/SingFat/Device/IBlockDevice.cs), [`MemoryBlockDevice.cs`](../src/SingFat/Device/MemoryBlockDevice.cs), [`FileBlockDevice.cs`](../src/SingFat/Device/FileBlockDevice.cs) |
| Raw USB | Removable/USB safety guards, volume lock/dismount, aligned unbuffered I/O, MBR type update, Win32 error logging, verified reopen after sleep/hibernate | [`WindowsVolumeBlockDevice.cs`](../src/SingFat/Device/WindowsVolumeBlockDevice.cs) ([`TryReopenAfterReset`](../src/SingFat/Device/WindowsVolumeBlockDevice.cs#L589)) |
| Write coalescing | LBA-sorted batches merged into writes of up to 1 MiB (answers the TODO at [`BlockWriter.sg:244-251`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/BlockWriter.sg#L244-L251)) | [`BlockWriter.cs#L398`](../src/SingFat/Cache/BlockWriter.cs#L398) (`WriteBatch`) |
| Failure rollback | `ReadPending→Unused`, `WritePending→Dirty`, re-queue, stranded-block recovery, no exceptions thrown into unrelated metadata updates | [`BlockCache.cs#L564`](../src/SingFat/Cache/BlockCache.cs#L564), [`#L828`](../src/SingFat/Cache/BlockCache.cs#L828), [`#L872`](../src/SingFat/Cache/BlockCache.cs#L872); [`BlockWriter.cs#L568`](../src/SingFat/Cache/BlockWriter.cs#L568) |
| Flush durability | In-flight batch tracking, so `Flush()` can't call `FlushFileBuffers` while another thread's batch is mid-write | [`BlockWriter.cs#L182-L214`](../src/SingFat/Cache/BlockWriter.cs#L182-L214) (`FlushQueue`) |
| Mount safety | Sector-size check (512 B only) and full teardown on a failed mount | [`FatVolume.cs#L462-L488`](../src/SingFat/Volume/FatVolume.cs#L462-L488) (`Mount`) |
| Files | `Preallocate`, `SetLength` | [`FatFile.cs#L99`](../src/SingFat/Files/FatFile.cs#L99), [`#L158`](../src/SingFat/Files/FatFile.cs#L158) |
| Last-access | Directory entry touched at most once per file instance per day | [`FatFile.cs#L303`](../src/SingFat/Files/FatFile.cs#L303) (`Read`) |
| Diagnostics | `FatTrace` (replaces `DebugStub`/`Tracing`), cache/IO statistics, `GetCacheSummary`, IL-woven method-entry tracing | [`FatTrace.cs`](../src/SingFat/Diagnostics/FatTrace.cs), [`FatVolume.cs#L126`](../src/SingFat/Volume/FatVolume.cs#L126), [`tools/SingFat.MethodTracer`](../tools/SingFat.MethodTracer/Program.cs) |
| Hosts | Command-line tool and WinFsp drive-letter host | [`src/SingFat.Cli`](../src/SingFat.Cli/Program.cs), [`src/SingFat.WinFsp`](../src/SingFat.WinFsp/SingFatFileSystem.cs) |

## 5. Sing# constructs and their .NET equivalents

| Sing# | Port |
|---|---|
| `ExHeap` vectors, `[Claims]` ownership transfer | Plain `byte[]`/`char[]`. Ownership is by convention: a buffer returned by `BeginQuickBlockOperation` must go back via `EndQuickBlockOperation`. |
| Channels/contracts (`DiskDeviceContract`, `DirectoryServiceContract`) | Direct method calls ([`IBlockDevice.cs`](../src/SingFat/Device/IBlockDevice.cs), [`FatVolume.cs`](../src/SingFat/Volume/FatVolume.cs)) |
| `ref` struct overlays on sector buffers | `MemoryMarshal.AsRef<T>` over `Span<byte>` with explicit-layout structs |
| [`DiskEndpointPool`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Disk.sg#L92-L170) (concurrent I/O) | A single [`Disk.ioLock`](../src/SingFat/Device/Disk.cs#L21). This is simpler but serializes all I/O; it's the main perf limitation left. |

## 6. Known limitations

* Only 512-byte sectors are supported (4Kn devices and 4K-BPB images are refused at mount).
* WinFsp host: no rename, timestamps and attributes aren't settable, and callbacks are serialized.
* Reads go one cluster per disk I/O, with no read-ahead.
* The IL method tracer is woven into Release builds too, which blocks inlining of tiny helpers.

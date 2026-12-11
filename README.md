# SingFat

A learning-oriented .NET 11 / C# 15 port of Microsoft Research's [Singularity RDK 2.0](https://github.com/TeddyAlbina/Singularity-RDK) **FAT12 / FAT16 / FAT32** filesystem service ([`Services/Fat/Fs`](https://github.com/TeddyAlbina/Singularity-RDK/tree/master/base/Services/Fat/Fs) and [`Services/Fat/Contracts`](https://github.com/TeddyAlbina/Singularity-RDK/tree/master/base/Services/Fat/Contracts)).

It began as a minimal, structure-preserving port: every `.sg` class still has a C# counterpart with the same name and algorithm (and every ported `.cs` file links directly to its original `.sg` source in its header). It has since grown raw USB volume support, write coalescing, I/O failure recovery, diagnostics, and a WinFsp drive-letter host.

**Start with [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).** It has the layer diagram, the cache slot state machine, the lock order, and tables of every **original Singularity bug fixed by the port** and every **port extension**. In code, these are marked with `// Original bug (...)` and `// Port extension` / `// Port addition` / `// Port optimization` comments (`git grep "Original bug"`).

## Projects

- `src/SingFat`: Core FAT12/FAT16/FAT32 engine, formatter, LRU set-associative block cache, async/sync block writer, bitmap allocator, multi-level `BlockIndex`, open-addressing directory hash table, VFAT long-filename support, and pluggable `IBlockDevice` (`MemoryBlockDevice`, `FileBlockDevice`, and `WindowsVolumeBlockDevice` for raw USB/removable volumes). Sources are grouped into `Device`, `Cache`, `Allocation`, `OnDisk`, `Directories`, `Files`, `Volume`, and `Diagnostics`; each folder is its own namespace (`SingFat.Device`, `SingFat.Volume`, ...). The `Volume`, `Files`, `Directories`, and `Device` folders each have a `Models/` subfolder (namespace `SingFat.<Folder>.Models`) holding the plain data types - settings, results, statistics, and error/enum types - so the files with the actual logic are easy to find.
- `src/SingFat.Cli`: Command-line utility (builds `SingFat.exe`) for creating, formatting, inspecting, and manipulating FAT12/16/32 `.img` disk images and raw USB volumes. The core library assembly is `SingFat.Core.dll`; namespaces are still `SingFat.*`.
- `src/SingFat.WinFsp`: Windows user-mode filesystem host (powered by [WinFsp](https://github.com/winfsp/winfsp)) that mounts any `SingFat` `.img` or removable USB drive as a live Windows drive letter (`S:\`) for File Explorer, PowerShell, `mpv`, and any other Windows app.
- `tests/SingFat.Tests`: xUnit test suite porting Singularity's [`Bitmap.sg`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Bitmap.sg), [`BlockIndex.sg`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/BlockIndex.sg), [`PathUtils.sg`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/PathUtils.sg), and [`ComponentTest.sg`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/ComponentTest.sg) scenarios alongside FAT12/FAT16/FAT32 persistence and I/O recovery tests.
- `tools/SingFat.MethodTracer`: Build-time `Mono.Cecil` IL weaver wired into `SingFat.csproj` (`AfterTargets="CoreCompile"`) to emit zero-clutter `FatMethodTrace` entry hooks with no runtime dependency on `Mono.Cecil`. It runs for **Debug builds only** (so Release builds have no tracing overhead); pass `-p:WeaveMethodTracing=true` to weave another configuration.

## Quick Start

```powershell
dotnet build
dotnet test
```

### CLI Usage

Pass `-v` / `--verbose` for format/mount/unmount traces and cache/I/O stats on `stderr`, `-vv` / `--debug` to also trace every sector write and FAT cluster allocation/free, or `-m` / `--trace-methods` (independent of `-v`/`-vv`) to print `ClassName.MethodName` on every `SingFat` method entry (Debug builds only; Release builds warn and ignore it).

```powershell
# Create and format a 40 MB FAT32 image (with verbose output)
dotnet run --project src/SingFat.Cli -- -v format demo.img --size-mb 40 --fat 32 --label SINGFAT --overwrite

# Inspect volume metadata
dotnet run --project src/SingFat.Cli -- info demo.img

# Print ClassName.MethodName on every SingFat method entry (with other traces off)
dotnet run --project src/SingFat.Cli -- -m mkdir demo.img /docs

# Create directories, write files, list, read, stat, and delete
dotnet run --project src/SingFat.Cli -- -vv mkdir demo.img /docs
dotnet run --project src/SingFat.Cli -- -v write demo.img "/docs/Hello Singularity.txt" "Hello from FAT32 on .NET 11!"
dotnet run --project src/SingFat.Cli -- ls demo.img /docs
dotnet run --project src/SingFat.Cli -- stat demo.img "/docs/Hello Singularity.txt"
dotnet run --project src/SingFat.Cli -- cat demo.img "/docs/Hello Singularity.txt"
```

### Formatting a Real USB Flash Drive (Windows, Administrator Terminal)

`SingFat` also includes `WindowsVolumeBlockDevice`, which targets a removable/USB drive-letter volume (e.g. `E:` or `\\.\E:`) directly using Win32 raw-volume I/O (`FSCTL_LOCK_VOLUME`, `FSCTL_DISMOUNT_VOLUME`, sector-aligned unbuffered writes, and MBR partition type updates). System drives and non-removable/non-USB disks are refused automatically.

```powershell
# 1. Inspect the flash drive read-only first to verify drive letter, model, and size
dotnet run --project src/SingFat.Cli -- probe E:

# 2. Format the USB drive directly with SingFat (prompts for 'FORMAT E:' confirmation)
dotnet run --project src/SingFat.Cli -- -v format E: --label SINGUSB

# 3. Copy files or whole folders from Windows onto the raw USB volume via SingFat (then browse E:\ in Explorer!)
dotnet run --project src/SingFat.Cli -- -v copy E: "C:\path\to\file.bin" /
dotnet run --project src/SingFat.Cli -- -v copy E: "C:\path\to\*.txt" /docs --overwrite
dotnet run --project src/SingFat.Cli -- -v copy E: "C:\path\to\myfolder" / -r
dotnet run --project src/SingFat.Cli -- info E:
dotnet run --project src/SingFat.Cli -- ls E: /
```

### Mounting as a Live Windows Drive Letter (`S:\`) via WinFsp

This needs the [WinFsp](https://github.com/winfsp/winfsp) runtime (driver + native library) installed on the machine where you *run* it: `winget install --id WinFsp.WinFsp --exact --override "ADDLOCAL=ALL /qb"`. If it's missing, `SingFat.WinFsp` exits with code 3 and prints this command. You do **not** need WinFsp to *build* the solution (the managed binding comes from the [`winfsp.net`](https://www.nuget.org/packages/winfsp.net) NuGet package), nor to use `SingFat.Cli` on a raw USB stick. With WinFsp installed, you can mount any `.img` file or raw USB stick as a live Windows drive letter backed 100% by `SingFat` in user mode:

```powershell
# Mount a raw USB drive (or demo.img) read-only as S: (press Ctrl+C to unmount)
dotnet run --project src/SingFat.WinFsp -- -v D: S:

# In another terminal, play videos directly from SingFat in mpv or browse S:\ in Explorer!
mpv.exe "S:\sample.mp4"

# Mount an .img file read-write as S:
dotnet run --project src/SingFat.WinFsp -- demo.img S: --rw
```

While `SingFat.WinFsp` is running in an interactive terminal, press single hotkeys to inspect or control the live mount: `c` (cache & I/O summary), `d` (detailed cache contents by region/file/cluster runs), `f` (flush dirty blocks), `m` (toggle `-m` method tracing live), `v` (cycle `-v`/`-vv` trace verbosity), `h` (help), or `q` / `Ctrl+C` (clean unmount).

## Porting Notes

- Preserves Singularity's static [`FatVolume.sg`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/FatVolume.sg) architecture and internal algorithms (`Bitmap`, `OpenHash`, `DHashtable`, `BlockIndex`, `BlockCache`, `BlockWriter`, `Bpb`, `FsInfo32`, `Fat12`, `Fat16`, `Fat32`, `FatFormatter`, `DirectoryEntry`, `LongDirectoryEntry`, `FatFile`, `FatDirectory`, `PathUtils`, `PathOpen`).
- Replaces Singularity's `DiskDeviceContract` IPC seam in [`Disk.sg`](https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Disk.sg) with `IBlockDevice`, and Sing#'s `ExHeap`/`[Claims]` linear types and `ref` overlays with standard .NET `byte[]`/`char[]`, `MemoryMarshal`, and `BinaryPrimitives`.
- Built with `net11.0`, nullable reference types, `EnforceCodeStyleInBuild`, `AnalysisModeDesign=All`, `AnalysisModeMaintainability=All`, and strict `.editorconfig` code-style rules at **zero warnings**.
- See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the full list of original bugs fixed, port extensions, and Sing# → .NET construct mappings (with direct deep-links to the original `.sg` code in [TeddyAlbina/Singularity-RDK](https://github.com/TeddyAlbina/Singularity-RDK)).

## Known Limitations

- Only 512-byte sectors are supported (4Kn devices / 4K-sector images are refused at mount).
- Volumes must be at least 2,880 sectors (the 1.44 MB floppy size); `format --size-mb 1` is refused, `--size-mb 2` is the smallest that works.
- WinFsp host: no rename/move, timestamps and attributes can't be set, and callbacks are serialized (`Synchronized = true`).
- Reads issue one disk I/O per cluster with no read-ahead (cold sequential reads from a USB 2.0 stick run at ~6 MB/s).

## License & Attribution

- **SingFat** is a derivative work of Microsoft Research's [Singularity RDK 2.0](https://github.com/TeddyAlbina/Singularity-RDK) (`Copyright (c) Microsoft Corporation. All rights reserved.`) and is distributed under the **Microsoft Research License Agreement (MSR-LA — Non-Commercial Academic Use Only)**; see [LICENSE](LICENSE).
- **SingFat.WinFsp** uses **WinFsp - Windows File System Proxy**, Copyright (C) Bill Zissimopoulos ([github.com/winfsp/winfsp](https://github.com/winfsp/winfsp)). WinFsp is licensed under GPLv3 and is used here under the special GPLv3 license exception granted to the SingFat project by Bill Zissimopoulos in [WINFSP-LICENSE-EXCEPTION.txt](WINFSP-LICENSE-EXCEPTION.txt) (allowing SingFat under MSR-LA to link against WinFsp without requiring GPLv3, provided SingFat remains under MSR-LA, retains the WinFsp notice/link, and is not combined with other proprietary software). The managed binding is restored from NuGet at build time (`winfsp.net`) and the WinFsp runtime is installed separately; no WinFsp binaries are checked into or redistributed from this repository.

# SingFat

Minimal .NET 11 / C# 15 port of Microsoft Research's Singularity RDK 2.0 **FAT12 / FAT16 / FAT32** filesystem service (`Services/Fat/Fs` and `Services/Fat/Contracts`).

## Projects

- `src/SingFat`: Core FAT12/FAT16/FAT32 engine, formatter, LRU set-associative block cache, async/sync block writer, bitmap allocator, multi-level `BlockIndex`, open-addressing directory hash table, VFAT long-filename support, and pluggable `IBlockDevice` (`MemoryBlockDevice` and `FileBlockDevice`).
- `src/SingFat.Cli`: Command-line utility for creating, formatting, inspecting, and manipulating FAT12/16/32 `.img` disk images.
- `tests/SingFat.Tests`: xUnit test suite porting Singularity's `BitmapTest`, `BlockIndex` tests, `PathUtils` self-tests, and `ComponentTest` scenarios alongside FAT12/FAT16/FAT32 persistence tests.
- `tools/SingFat.MethodTracer`: Build-time `Mono.Cecil` IL weaver wired into `SingFat.csproj` (`AfterTargets="CoreCompile"`) to emit zero-clutter `FatMethodTrace` entry hooks with no runtime dependency on `Mono.Cecil`.

## Quick Start

```powershell
dotnet build
dotnet test
```

### CLI Usage

Pass `-v` / `--verbose` for format/mount/unmount traces and cache/I/O stats on `stderr`, `-vv` / `--debug` to also trace every sector write and FAT cluster allocation/free, or `-m` / `--trace-methods` (independent of `-v`/`-vv`) to print `ClassName.MethodName` on every `SingFat` method entry.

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

## Porting Notes

- Preserves Singularity's static `FatVolume` architecture and internal algorithms (`Bitmap`, `OpenHash`, `DHashtable`, `BlockIndex`, `BlockCache`, `BlockWriter`, `Bpb`, `FsInfo32`, `Fat12`, `Fat16`, `Fat32`, `FatFormatter`, `DirectoryEntry`, `LongDirectoryEntry`, `FatFile`, `FatDirectory`, `PathUtils`, `PathOpen`).
- Replaces Singularity's `DiskDeviceContract` IPC seam in `Disk.sg` with `IBlockDevice`, and Sing#'s `ExHeap`/`[Claims]` linear types and `ref` overlays with standard .NET `byte[]`/`char[]`, `MemoryMarshal`, and `BinaryPrimitives`.
- Built with `net11.0`, nullable reference types, `EnforceCodeStyleInBuild`, `AnalysisModeDesign=All`, `AnalysisModeMaintainability=All`, and the `.editorconfig` rules from `Template` at **zero warnings**.

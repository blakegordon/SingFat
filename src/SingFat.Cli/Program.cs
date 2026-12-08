using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace SingFat.Cli;

internal static class Program
{
    private readonly record struct GlobalOptions(FatTraceLevel TraceLevel, bool TraceMethods);

    public static int Main(string[] args)
    {
        GlobalOptions options = ExtractGlobalOptions(args, out string[] remaining);
        if (remaining.Length == 0 || IsHelpArg(remaining[0]))
        {
            PrintUsage();
            return 0;
        }

        if (options.TraceLevel != FatTraceLevel.None)
        {
            FatTrace.MinimumLevel = options.TraceLevel;
            FatTrace.Sink = static (level, message) =>
                Console.Error.WriteLine($"[{level.ToString().ToUpperInvariant()}] {message}");
        }

        if (options.TraceMethods)
        {
            FatMethodTrace.Sink = static (typeName, methodName) =>
                Console.Error.WriteLine($"{typeName}.{methodName}");
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            int exitCode = remaining[0].ToUpperInvariant() switch
            {
                "FORMAT" => RunFormat(remaining[1..]),
                "INFO" => RunInfo(remaining[1..]),
                "LS" => RunList(remaining[1..]),
                "STAT" => RunStat(remaining[1..]),
                "MKDIR" => RunMkdir(remaining[1..]),
                "RMDIR" => RunRmdir(remaining[1..]),
                "WRITE" => RunWriteText(remaining[1..]),
                "CAT" => RunCat(remaining[1..]),
                "PUT" => RunPut(remaining[1..]),
                "GET" => RunGet(remaining[1..]),
                "RM" => RunRm(remaining[1..]),
                _ => UnknownCommand(remaining[0]),
            };

            if (options.TraceLevel != FatTraceLevel.None)
            {
                stopwatch.Stop();
                Console.Error.WriteLine($"[CLI] Completed '{remaining[0]}' (exit={exitCode}) in {stopwatch.Elapsed.TotalMilliseconds:F1} ms.");
            }

            return exitCode;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
        finally
        {
            FatTrace.Sink = null;
            FatTrace.MinimumLevel = FatTraceLevel.Debug;
            FatMethodTrace.Sink = null;
        }
    }

    private static GlobalOptions ExtractGlobalOptions(string[] args, out string[] remaining)
    {
        var level = FatTraceLevel.None;
        bool traceMethods = false;
        List<string> kept = [];
        bool isWriteText = false;
        int writePositionalCount = 0;

        foreach (string arg in args)
        {
            // For `write <image> <fat-path> <text...>`, stop extracting flags once <text> starts.
            if (isWriteText && writePositionalCount >= 2)
            {
                kept.Add(arg);
                continue;
            }

            if (arg is "-v" or "--verbose")
            {
                if (level < FatTraceLevel.Info)
                {
                    level = FatTraceLevel.Info;
                }

                continue;
            }

            if (arg is "-vv" or "--debug")
            {
                level = FatTraceLevel.Debug;
                continue;
            }

            if (arg is "-m" or "--trace-methods")
            {
                traceMethods = true;
                continue;
            }

            if (kept.Count == 0 && arg.Equals("WRITE", StringComparison.OrdinalIgnoreCase))
            {
                isWriteText = true;
            }
            else if (isWriteText)
            {
                writePositionalCount++;
            }

            kept.Add(arg);
        }

        remaining = [.. kept];
        return new GlobalOptions(level, traceMethods);
    }

    private static bool IsHelpArg(string arg) =>
        arg is "-h" or "--help" or "-?" or "/?" or "help";

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown command '{command}'.");
        PrintUsage();
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("SingFat - Microsoft Research Singularity FAT12/16/32 tool (.NET 11 port)");
        Console.WriteLine();
        Console.WriteLine("Global options (may appear before or after the command):");
        Console.WriteLine("  -v, --verbose        Trace format/mount/unmount geometry, cache & I/O stats, and CLI actions (to stderr)");
        Console.WriteLine("  -vv, --debug         Include per-sector writes, FAT chain alloc/free, and cache allocations (to stderr)");
        Console.WriteLine("  -m, --trace-methods  Print ClassName.MethodName on every SingFat method entry (independent of -v/-vv, to stderr)");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  singfat format <image> [--sectors <N> | --size-mb <MB>] [--fat <auto|12|16|32>] [--label <LABEL>] [--overwrite]");
        Console.WriteLine("  singfat info <image>");
        Console.WriteLine("  singfat ls <image> [path]");
        Console.WriteLine("  singfat stat <image> <path>");
        Console.WriteLine("  singfat mkdir <image> <path>");
        Console.WriteLine("  singfat rmdir <image> <path>");
        Console.WriteLine("  singfat write <image> <fat-path> <text>");
        Console.WriteLine("  singfat cat <image> <fat-path>");
        Console.WriteLine("  singfat put <image> <host-file> <fat-path>");
        Console.WriteLine("  singfat get <image> <fat-path> <host-file>");
        Console.WriteLine("  singfat rm <image> <fat-path>");
    }

    private static void TraceCli(string message)
    {
        if (FatTrace.Sink is not null)
        {
            Console.Error.WriteLine($"[CLI] {message}");
        }
    }

    private static int WithMountedImage(string imagePath, bool readOnly, Func<int> action)
    {
        using FileBlockDevice device = FileBlockDevice.Open(imagePath, readOnly: readOnly);
        var settings = new FatMountSettings(ReadOnly: readOnly);
        FatContractErrorCode error = FatVolume.Mount(device, settings);
        if (error != FatContractErrorCode.NoError)
        {
            Console.Error.WriteLine($"Mount failed: {error}");
            return 1;
        }

        try
        {
            return action();
        }
        finally
        {
            FatVolume.Unmount();
        }
    }

    private static int RunFormat(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: singfat format <image> [--sectors <N> | --size-mb <MB>] [--fat <auto|12|16|32>] [--label <LABEL>] [--overwrite]");
            return 2;
        }

        string imagePath = args[0];
        long sectors = 0;
        var formatType = FatFormatType.Automatic;
        string label = "SINGFAT";
        bool overwrite = false;

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--sectors" when i + 1 < args.Length:
                    sectors = long.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--size-mb" when i + 1 < args.Length:
                    long sizeMb = long.Parse(args[++i], CultureInfo.InvariantCulture);
                    sectors = checked(sizeMb * 1024L * 1024L / FileBlockDevice.DefaultBytesPerSector);
                    break;
                case "--fat" when i + 1 < args.Length:
                    formatType = ParseFatType(args[++i]);
                    break;
                case "--label" when i + 1 < args.Length:
                    label = args[++i];
                    break;
                case "--overwrite":
                    overwrite = true;
                    break;
                default:
                    Console.Error.WriteLine($"Unrecognized or incomplete option '{args[i]}'.");
                    return 2;
            }
        }

        using FileBlockDevice device = sectors > 0
            ? FileBlockDevice.Create(imagePath, sectors, overwrite: overwrite)
            : FileBlockDevice.Open(imagePath, readOnly: false);

        var settings = new FatFormatSettings(formatType, device.TotalSectors, device.BytesPerSector);
        FatContractErrorCode error = FatFormatter.Format(device, label, settings);
        if (error != FatContractErrorCode.NoError)
        {
            Console.Error.WriteLine($"Format failed: {error}");
            return 1;
        }

        FatVersion version = FatFormatter.GetFatVersion(formatType, device.TotalSectors);
        Console.WriteLine($"Formatted '{imagePath}' as {version} ({device.TotalSectors} sectors, label '{label.ToUpperInvariant()}').");
        return 0;
    }

    private static FatFormatType ParseFatType(string value) =>
        value.ToUpperInvariant() switch
        {
            "AUTO" => FatFormatType.Automatic,
            "12" or "FAT12" => FatFormatType.Fat12,
            "16" or "FAT16" => FatFormatType.Fat16,
            "32" or "FAT32" => FatFormatType.Fat32,
            _ => throw new ArgumentException($"Invalid FAT type '{value}'. Expected auto, 12, 16, or 32.", nameof(value)),
        };

    private static int RunInfo(string[] args)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine("Usage: singfat info <image>");
            return 2;
        }

        return WithMountedImage(args[0], readOnly: true, static () =>
        {
            FatVolumeInfo info = FatVolume.Info;
            Console.WriteLine($"Disk:                 {info.DiskName}");
            Console.WriteLine($"FAT Version:          {info.Version}");
            Console.WriteLine($"Read-Only:            {info.IsReadOnly}");
            Console.WriteLine($"Bytes / Sector:       {info.BytesPerSector}");
            Console.WriteLine($"Sectors / Cluster:    {info.SectorsPerCluster}");
            Console.WriteLine($"Bytes / Cluster:      {info.BytesPerCluster}");
            Console.WriteLine($"Total Sectors:        {info.TotalSectors}");
            Console.WriteLine($"Cluster Count:        {info.ClusterCount}");
            Console.WriteLine($"Number of FATs:       {info.NumberOfFats}");
            Console.WriteLine($"Sectors / FAT:        {info.SectorsPerFat}");
            Console.WriteLine($"First FAT Sector:     {info.FirstFatSector}");
            Console.WriteLine($"First Cluster Sector: {info.FirstClusterSector}");
            if (info.Version == FatVersion.Fat32)
            {
                Console.WriteLine($"Root Cluster:         {info.RootCluster}");
            }
            else
            {
                Console.WriteLine($"Root Entry Count:     {info.RootEntryCount}");
                Console.WriteLine($"Root Dir Sectors:     {info.RootDirectorySectors}");
            }

            return 0;
        });
    }

    private static int RunList(string[] args)
    {
        if (args.Length is < 1 or > 2)
        {
            Console.Error.WriteLine("Usage: singfat ls <image> [path]");
            return 2;
        }

        string path = args.Length == 2 ? args[1] : "/";
        return WithMountedImage(args[0], readOnly: true, () =>
        {
            FatResult<FatDirectory> opened = FatVolume.OpenDirectory(path);
            if (!opened.IsSuccess)
            {
                Console.Error.WriteLine($"Failed to open directory '{path}': {opened.Error}");
                return 1;
            }

            try
            {
                IReadOnlyList<FatEnumerationRecord> entries = opened.Value!.Enumerate();
                foreach (FatEnumerationRecord entry in entries)
                {
                    string suffix = entry.Type == FatNodeType.Directory ? "/" : string.Empty;
                    Console.WriteLine($"{entry.Path}{suffix}");
                }

                TraceCli($"Listed {entries.Count} entries in '{path}'.");
            }
            finally
            {
                opened.Value!.Close();
            }

            return 0;
        });
    }

    private static int RunStat(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: singfat stat <image> <path>");
            return 2;
        }

        return WithMountedImage(args[0], readOnly: true, () =>
        {
            FatResult<FatFileAttributes> result = FatVolume.GetAttributes(args[1]);
            if (!result.IsSuccess)
            {
                Console.Error.WriteLine($"Failed to stat '{args[1]}': {result.Error}");
                return 1;
            }

            FatFileAttributes attrs = result.Value;
            Console.WriteLine($"Path:          {args[1]}");
            Console.WriteLine($"Type:          {attrs.Type}");
            Console.WriteLine($"Size:          {attrs.FileSize}");
            Console.WriteLine($"Created:       {attrs.CreationTime:O}");
            Console.WriteLine($"Last Modified: {attrs.LastWriteTime:O}");
            Console.WriteLine($"Last Accessed: {attrs.LastAccessTime:yyyy-MM-dd}");
            return 0;
        });
    }

    private static int RunMkdir(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: singfat mkdir <image> <path>");
            return 2;
        }

        return WithMountedImage(args[0], readOnly: false, () =>
        {
            FatErrorCode error = FatVolume.CreateDirectory(args[1]);
            if (error != FatErrorCode.NoError)
            {
                Console.Error.WriteLine($"mkdir failed for '{args[1]}': {error}");
                return 1;
            }

            TraceCli($"Created directory '{args[1]}'.");
            return 0;
        });
    }

    private static int RunRmdir(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: singfat rmdir <image> <path>");
            return 2;
        }

        return WithMountedImage(args[0], readOnly: false, () =>
        {
            FatErrorCode error = FatVolume.DeleteDirectory(args[1]);
            if (error != FatErrorCode.NoError)
            {
                Console.Error.WriteLine($"rmdir failed for '{args[1]}': {error}");
                return 1;
            }

            TraceCli($"Removed directory '{args[1]}'.");
            return 0;
        });
    }

    private static int RunWriteText(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage: singfat write <image> <fat-path> <text>");
            return 2;
        }

        string text = string.Join(' ', args[2..]);
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        return WriteBytesToImage(args[0], args[1], bytes);
    }

    private static int RunPut(string[] args)
    {
        if (args.Length != 3)
        {
            Console.Error.WriteLine("Usage: singfat put <image> <host-file> <fat-path>");
            return 2;
        }

        byte[] bytes = File.ReadAllBytes(args[1]);
        TraceCli($"Read {bytes.Length} bytes from host file '{args[1]}'.");
        return WriteBytesToImage(args[0], args[2], bytes);
    }

    private static int WriteBytesToImage(string imagePath, string fatPath, byte[] data) =>
        WithMountedImage(imagePath, readOnly: false, () =>
        {
            FatResult<FatFile> opened = FatVolume.CreateAndOpenFile(fatPath);
            if (!opened.IsSuccess)
            {
                Console.Error.WriteLine($"Failed to create '{fatPath}': {opened.Error}");
                return 1;
            }

            try
            {
                FatIoResult writeResult = opened.Value!.Write(data, 0, 0, data.Length);
                if (!writeResult.IsSuccess)
                {
                    Console.Error.WriteLine($"Write failed for '{fatPath}': {writeResult.Error}");
                    return 1;
                }

                TraceCli($"Wrote {writeResult.BytesTransferred} bytes to '{fatPath}'.");
            }
            finally
            {
                opened.Value!.Close();
            }

            return 0;
        });

    private static int RunCat(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: singfat cat <image> <fat-path>");
            return 2;
        }

        byte[]? data = ReadBytesFromImage(args[0], args[1]);
        if (data is null)
        {
            return 1;
        }

        Console.Write(Encoding.UTF8.GetString(data));
        return 0;
    }

    private static int RunGet(string[] args)
    {
        if (args.Length != 3)
        {
            Console.Error.WriteLine("Usage: singfat get <image> <fat-path> <host-file>");
            return 2;
        }

        byte[]? data = ReadBytesFromImage(args[0], args[1]);
        if (data is null)
        {
            return 1;
        }

        File.WriteAllBytes(args[2], data);
        TraceCli($"Extracted {data.Length} bytes from '{args[1]}' to '{args[2]}'.");
        return 0;
    }

    private static byte[]? ReadBytesFromImage(string imagePath, string fatPath)
    {
        byte[]? result = null;
        int rc = WithMountedImage(imagePath, readOnly: true, () =>
        {
            FatResult<FatFile> opened = FatVolume.OpenFile(fatPath);
            if (!opened.IsSuccess)
            {
                Console.Error.WriteLine($"Failed to open '{fatPath}': {opened.Error}");
                return 1;
            }

            try
            {
                FatFile file = opened.Value!;
                byte[] buffer = new byte[file.Length];
                long offset = 0;
                while (offset < buffer.Length)
                {
                    int chunk = (int)Math.Min(65536, buffer.Length - offset);
                    FatIoResult read = file.Read(buffer, (int)offset, offset, chunk);
                    if (!read.IsSuccess || read.BytesTransferred == 0)
                    {
                        Console.Error.WriteLine($"Read failed for '{fatPath}': {read.Error}");
                        return 1;
                    }

                    offset += read.BytesTransferred;
                }

                TraceCli($"Read {buffer.Length} bytes from '{fatPath}'.");
                result = buffer;
                return 0;
            }
            finally
            {
                opened.Value!.Close();
            }
        });

        return rc == 0 ? result : null;
    }

    private static int RunRm(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: singfat rm <image> <fat-path>");
            return 2;
        }

        return WithMountedImage(args[0], readOnly: false, () =>
        {
            FatErrorCode error = FatVolume.DeleteFile(args[1]);
            if (error != FatErrorCode.NoError)
            {
                Console.Error.WriteLine($"rm failed for '{args[1]}': {error}");
                return 1;
            }

            TraceCli($"Removed file '{args[1]}'.");
            return 0;
        });
    }
}

using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using SingFat.Device;
using SingFat.Diagnostics;
using SingFat.Directories;
using SingFat.Files;
using SingFat.OnDisk;
using SingFat.Volume;
using SingFat.Device.Models;
using SingFat.Directories.Models;
using SingFat.Files.Models;
using SingFat.Volume.Models;

namespace SingFat.Cli;

internal static class Program
{
    private readonly record struct GlobalOptions(
        FatTraceLevel TraceLevel,
        bool TraceMethods,
        int CacheMegabytes,
        int WriteQueueSize);

    private static int mountCacheMb = FatMountSettings.DefaultCacheMegabytes;
    private static int mountWriteQueue = FatMountSettings.DefaultWriteQueueSize;

    public static int Main(string[] args)
    {
        GlobalOptions options;
        string[] remaining;
        try
        {
            options = ExtractGlobalOptions(args, out remaining);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 2;
        }

        if (remaining.Length == 0 || IsHelpArg(remaining[0]))
        {
            PrintUsage();
            return 0;
        }

        mountCacheMb = options.CacheMegabytes;
        mountWriteQueue = options.WriteQueueSize;

        if (options.TraceLevel != FatTraceLevel.None)
        {
            FatTrace.MinimumLevel = options.TraceLevel;
            FatTrace.Sink = static (level, message) =>
                Console.Error.WriteLine($"[{level.ToString().ToUpperInvariant()}] {message}");
        }

        if (options.TraceMethods && !FatMethodTrace.IsInstrumented)
        {
            Console.Error.WriteLine("Warning: -m/--trace-methods ignored: method tracing is only compiled into Debug builds of SingFat.");
        }
        else if (options.TraceMethods)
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
                "PROBE" => RunProbe(remaining[1..]),
                "INFO" => RunInfo(remaining[1..]),
                "LS" => RunList(remaining[1..]),
                "STAT" => RunStat(remaining[1..]),
                "MKDIR" => RunMkdir(remaining[1..]),
                "RMDIR" => RunRmdir(remaining[1..]),
                "WRITE" => RunWriteText(remaining[1..]),
                "CAT" => RunCat(remaining[1..]),
                "PUT" or "COPY" or "CP" => RunPut(remaining[1..]),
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
            mountCacheMb = FatMountSettings.DefaultCacheMegabytes;
            mountWriteQueue = FatMountSettings.DefaultWriteQueueSize;
        }
    }

    private static GlobalOptions ExtractGlobalOptions(string[] args, out string[] remaining)
    {
        var level = FatTraceLevel.None;
        bool traceMethods = false;
        int cacheMb = FatMountSettings.DefaultCacheMegabytes;
        int writeQueue = FatMountSettings.DefaultWriteQueueSize;
        List<string> kept = [];
        bool isWriteText = false;
        int writePositionalCount = 0;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];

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

            if (arg == "--cache-mb")
            {
                if (i + 1 >= args.Length ||
                    !int.TryParse(args[++i], CultureInfo.InvariantCulture, out cacheMb) ||
                    cacheMb <= 0)
                {
                    throw new ArgumentException("Option '--cache-mb' requires a positive integer value.", nameof(args));
                }

                continue;
            }

            if (arg == "--write-queue")
            {
                if (i + 1 >= args.Length ||
                    !int.TryParse(args[++i], CultureInfo.InvariantCulture, out writeQueue) ||
                    writeQueue < 0)
                {
                    throw new ArgumentException("Option '--write-queue' requires a non-negative integer value.", nameof(args));
                }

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
        return new GlobalOptions(level, traceMethods, cacheMb, writeQueue);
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
        Console.WriteLine("  -m, --trace-methods  Print ClassName.MethodName on every SingFat method entry (independent of -v/-vv, to stderr; Debug builds only)");
        Console.WriteLine($"  --cache-mb <MB>      Block cache size in MiB (default: {FatMountSettings.DefaultCacheMegabytes}, max: {FatMountSettings.MaxCacheMegabytes})");
        Console.WriteLine($"  --write-queue <N>    Async write-behind queue depth (default: {FatMountSettings.DefaultWriteQueueSize}, 0 = sync)");
        Console.WriteLine();
        Console.WriteLine("Usage (use an .img file path OR a Windows removable/USB drive such as E: or \\\\.\\E:):");
        Console.WriteLine("  singfat probe <drive>");
        Console.WriteLine("  singfat format <target> [--sectors <N> | --size-mb <MB>] [--fat <auto|12|16|32>] [--label <LABEL>] [--overwrite] [--yes]");
        Console.WriteLine("                       (images must be at least 2880 sectors, i.e. --size-mb 2 or larger)");        Console.WriteLine("  singfat info <target>");
        Console.WriteLine("  singfat ls <target> [path]");
        Console.WriteLine("  singfat stat <target> <path>");
        Console.WriteLine("  singfat mkdir <target> <path>");
        Console.WriteLine("  singfat rmdir <target> <path>");
        Console.WriteLine("  singfat write <target> <fat-path> <text>");
        Console.WriteLine("  singfat cat <target> <fat-path>");
        Console.WriteLine("  singfat put <target> <host-source...> <fat-dest> [-r | --recursive] [--overwrite]   (aliases: copy, cp)");
        Console.WriteLine("  singfat get <target> <fat-path> <host-file>");
        Console.WriteLine("  singfat rm <target> <fat-path>");
    }

    private static void TraceCli(string message)
    {
        if (FatTrace.Sink is not null)
        {
            Console.Error.WriteLine($"[CLI] {message}");
        }
    }

    private static IBlockDevice OpenExistingDevice(string targetPath, bool readOnly) =>
        OperatingSystem.IsWindows() &&
        WindowsVolumeBlockDevice.TryNormalizeDriveVolumePath(targetPath, out _, out _, out _)
            ? WindowsVolumeBlockDevice.Open(targetPath, readOnly: readOnly)
            : FileBlockDevice.Open(targetPath, readOnly: readOnly);

    private static int WithMountedImage(string imagePath, bool readOnly, Func<int> action)
    {
        using IBlockDevice device = OpenExistingDevice(imagePath, readOnly: readOnly);
        var settings = new FatMountSettings(
            ReadOnly: readOnly,
            CacheMegabytes: mountCacheMb,
            WriteQueueSize: mountWriteQueue);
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

    private static int RunProbe(string[] args)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine("Usage: singfat probe <drive>   (e.g. E: or \\\\.\\E:)");
            return 2;
        }

        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("Raw volume probing is only supported on Windows.");
            return 1;
        }

        WindowsVolumeDetails details = WindowsVolumeBlockDevice.Inspect(args[0], requireRemovableOrUsb: false);
        PrintVolumeDetails(details);

        bool eligible = details.IsRemovableMedia || details.IsUsbOrCardBus;
        Console.WriteLine($"Write-Eligible:   {(eligible ? "Yes (removable/USB)" : "NO (refused: non-removable, non-USB)")}");
        if (details.BytesPerSector == FileBlockDevice.DefaultBytesPerSector && details.TotalSectors >= FatFormatter.MinimumSectors)
        {
            FatVersion autoVersion = FatFormatter.GetFatVersion(FatFormatType.Automatic, details.TotalSectors);
            Console.WriteLine($"Auto Format Type: {autoVersion}");
        }

        return 0;
    }

    [SupportedOSPlatform("windows")]
    private static void PrintVolumeDetails(WindowsVolumeDetails details)
    {
        double sizeMiB = details.TotalBytes / (1024.0 * 1024.0);
        Console.WriteLine($"Volume:           {details.DevicePath} ({details.RootPath})");
        Console.WriteLine($"Device Model:     {details.DeviceModel}");
        Console.WriteLine($"Drive / Bus:      {details.DriveType} / {details.BusType}");
        Console.WriteLine($"Current Volume:   '{details.CurrentVolumeLabel}' ({details.CurrentFileSystem})");
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Size:             {sizeMiB:F1} MiB ({details.TotalSectors:N0} sectors x {details.BytesPerSector} bytes)"));
        string mbrInfo = details.PartitionStyle == WindowsPartitionStyle.Mbr
            ? string.Create(CultureInfo.InvariantCulture, $", mbrType=0x{details.MbrPartitionType:X2}")
            : string.Empty;
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Partition:        {details.PartitionStyle} (startSector={details.StartSector}{mbrInfo})"));
    }

    [SupportedOSPlatform("windows")]
    private static int RunFormatRawWindowsVolume(
        string volumePath,
        long requestedSectors,
        FatFormatType formatType,
        string label,
        bool assumeYes)
    {
        WindowsVolumeDetails details = WindowsVolumeBlockDevice.Inspect(volumePath, requireRemovableOrUsb: true);

        if (details.BytesPerSector != FileBlockDevice.DefaultBytesPerSector)
        {
            Console.Error.WriteLine(
                $"Volume '{details.DevicePath}' uses {details.BytesPerSector}-byte logical sectors; SingFat currently requires {FileBlockDevice.DefaultBytesPerSector}-byte sectors.");
            return 1;
        }

        long targetSectors = requestedSectors > 0 ? requestedSectors : details.TotalSectors;
        if (targetSectors > details.TotalSectors)
        {
            Console.Error.WriteLine(
                $"Requested sector count ({targetSectors}) exceeds volume size ({details.TotalSectors} sectors).");
            return 1;
        }

        FatVersion plannedVersion = FatFormatter.GetFatVersion(formatType, targetSectors);
        string upperLabel = label.ToUpperInvariant();

        Console.WriteLine("Target raw Windows volume:");
        PrintVolumeDetails(details);
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Planned Format:   {plannedVersion}, label '{upperLabel}' ({targetSectors:N0} sectors)"));

        if (!assumeYes)
        {
            string expectedConfirmation = $"FORMAT {details.DriveLetter}:";
            Console.WriteLine();
            Console.WriteLine($"WARNING: ALL DATA ON {details.RootPath} WILL BE PERMANENTLY ERASED!");
            Console.Write($"Type '{expectedConfirmation}' to proceed: ");
            string? response = Console.ReadLine()?.Trim();
            if (!string.Equals(response, expectedConfirmation, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Format cancelled.");
                return 1;
            }
        }

        using WindowsVolumeBlockDevice device = WindowsVolumeBlockDevice.Open(volumePath, readOnly: false);
        var settings = new FatFormatSettings(formatType, targetSectors, device.BytesPerSector);
        FatContractErrorCode error = FatFormatter.Format(device, label, settings);
        if (error != FatContractErrorCode.NoError)
        {
            Console.Error.WriteLine($"Format failed: {error}");
            return 1;
        }

        if (device.TryUpdateMbrPartitionType(plannedVersion, out byte updatedType))
        {
            Console.WriteLine($"Updated MBR partition type to 0x{updatedType:X2} ({plannedVersion}).");
        }

        device.Flush();
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Formatted raw volume '{device.Name}' as {plannedVersion} ({targetSectors:N0} sectors, label '{upperLabel}')."));
        Console.WriteLine($"Windows will automatically remount '{details.RootPath}' on next access.");
        return 0;
    }

    private static int RunFormat(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: singfat format <target> [--sectors <N> | --size-mb <MB>] [--fat <auto|12|16|32>] [--label <LABEL>] [--overwrite] [--yes]  (minimum size: 2880 sectors / --size-mb 2)");
            return 2;
        }

        string imagePath = args[0];
        long sectors = 0;
        var formatType = FatFormatType.Automatic;
        string label = "SINGFAT";
        bool overwrite = false;
        bool assumeYes = false;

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
                case "--yes":
                    assumeYes = true;
                    break;
                default:
                    Console.Error.WriteLine($"Unrecognized or incomplete option '{args[i]}'.");
                    return 2;
            }
        }

        if (OperatingSystem.IsWindows() &&
            WindowsVolumeBlockDevice.TryNormalizeDriveVolumePath(imagePath, out _, out _, out _))
        {
            return RunFormatRawWindowsVolume(imagePath, sectors, formatType, label, assumeYes);
        }

        if (sectors is > 0 and < FatFormatter.MinimumSectors)
        {
            Console.Error.WriteLine(DescribeTooSmall(sectors));
            return 2;
        }

        // If this run creates the image file and the format then fails, remove the half-made file so a retry
        // doesn't trip over it. A file that already existed is never deleted.
        bool createdByThisRun = sectors > 0 && !File.Exists(imagePath);
        int exitCode = 1;
        try
        {
            exitCode = FormatImageFile(imagePath, sectors, formatType, label, overwrite);
        }
        finally
        {
            if (exitCode != 0 && createdByThisRun)
            {
                TryDeleteFile(imagePath);
            }
        }

        return exitCode;
    }

    private static int FormatImageFile(string imagePath, long sectors, FatFormatType formatType, string label, bool overwrite)
    {
        using FileBlockDevice device = sectors > 0
            ? FileBlockDevice.Create(imagePath, sectors, overwrite: overwrite)
            : FileBlockDevice.Open(imagePath, readOnly: false);

        var settings = new FatFormatSettings(formatType, device.TotalSectors, device.BytesPerSector);
        FatContractErrorCode error = FatFormatter.Format(device, label, settings);
        if (error == FatContractErrorCode.InvalidSectorCount)
        {
            Console.Error.WriteLine(DescribeTooSmall(device.TotalSectors));
            return 1;
        }

        if (error != FatContractErrorCode.NoError)
        {
            Console.Error.WriteLine($"Format failed: {error}");
            return 1;
        }

        FatVersion version = FatFormatter.GetFatVersion(formatType, device.TotalSectors);
        Console.WriteLine($"Formatted '{imagePath}' as {version} ({device.TotalSectors} sectors, label '{label.ToUpperInvariant()}').");
        return 0;
    }

    private static string DescribeTooSmall(long sectors) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"Format failed: {sectors:N0} sectors is too small. The minimum is {FatFormatter.MinimumSectors:N0} sectors (1.44 MB); use --size-mb 2 or larger.");

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Warning: could not remove '{path}': {ex.Message}");
        }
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
            Console.WriteLine($"Bytes / Sector:       {info.BytesPerSector}");
            Console.WriteLine($"Sectors / Cluster:    {info.SectorsPerCluster}");
            Console.WriteLine($"Bytes / Cluster:      {info.BytesPerCluster}");
            Console.WriteLine($"Total Sectors:        {info.TotalSectors}");
            Console.WriteLine($"Cluster Count:        {info.ClusterCount}");
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Free Clusters:        {FatVolume.FreeSpaceBytes / info.BytesPerCluster:N0}"));
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Free Space:           {FatVolume.FreeSpaceBytes:N0} bytes of {FatVolume.TotalSpaceBytes:N0} ({FatVolume.FreeSpaceBytes / (1024.0 * 1024.0):N1} MiB free)"));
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
            Console.WriteLine($"Created:       {FormatTimestamp(attrs.CreationTime, "O")}");
            Console.WriteLine($"Last Modified: {FormatTimestamp(attrs.LastWriteTime, "O")}");
            Console.WriteLine($"Last Accessed: {FormatTimestamp(attrs.LastAccessTime, "yyyy-MM-dd")}");
            return 0;
        });
    }

    // FAT stores no timestamps for the root directory (it has no directory entry), and a zero or invalid date
    // field decodes to DateTime.MinValue; show that as "(none)" rather than 0001-01-01.
    private static string FormatTimestamp(DateTime value, string format) =>
        value == DateTime.MinValue ? "(none)" : value.ToString(format, CultureInfo.InvariantCulture);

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
        bool recursive = false;
        bool overwrite = false;
        List<string> positionals = [];

        foreach (string arg in args)
        {
            if (arg is "-r" or "--recursive")
            {
                recursive = true;
                continue;
            }

            if (arg is "--overwrite")
            {
                overwrite = true;
                continue;
            }

            positionals.Add(arg);
        }

        if (positionals.Count < 3)
        {
            Console.Error.WriteLine("Usage: singfat copy <target> <host-source...> <fat-dest> [-r | --recursive] [--overwrite]");
            return 2;
        }

        string target = positionals[0];
        string fatDest = positionals[^1];
        string[] hostSources = [.. positionals.GetRange(1, positionals.Count - 2)];

        // Fail fast before opening/locking the target image or raw USB volume.
        HostCopy.ValidateHostSources(hostSources, recursive);

        return WithMountedImage(target, readOnly: false, () =>
        {
            HostCopySummary summary = HostCopy.CopyToMountedVolume(
                hostSources,
                fatDest,
                recursive,
                overwrite,
                onItemCopied: TraceCli);

            double seconds = summary.Elapsed.TotalSeconds;
            double mibPerSec = seconds > 0.0 ? summary.BytesCopied / (1024.0 * 1024.0) / seconds : 0.0;
            string dirNote = summary.DirectoriesCreated > 0
                ? string.Create(CultureInfo.InvariantCulture, $", {summary.DirectoriesCreated} {(summary.DirectoriesCreated == 1 ? "directory" : "directories")} created")
                : string.Empty;

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Copied {summary.FilesCopied} {(summary.FilesCopied == 1 ? "file" : "files")} ({summary.BytesCopied:N0} bytes{dirNote}) to '{fatDest}' in {summary.Elapsed.TotalMilliseconds:F1} ms ({mibPerSec:F2} MiB/s)."));
            return 0;
        });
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

        // Write raw bytes (the old UTF-8 decode corrupted binary files).
        using Stream stdout = Console.OpenStandardOutput();
        return StreamFileFromImage(args[0], args[1], stdout, out _);
    }

    private static int RunGet(string[] args)
    {
        if (args.Length != 3)
        {
            Console.Error.WriteLine("Usage: singfat get <image> <fat-path> <host-file>");
            return 2;
        }

        int rc;
        long copied;
        using (FileStream output = File.Create(args[2]))
        {
            rc = StreamFileFromImage(args[0], args[1], output, out copied);
        }

        if (rc != 0)
        {
            File.Delete(args[2]);
            return rc;
        }

        TraceCli($"Extracted {copied} bytes from '{args[1]}' to '{args[2]}'.");
        return 0;
    }

    // Streams in 1 MiB chunks so files up to the FAT 4 GiB limit work (the old version allocated
    // new byte[file.Length], which fails above 2 GiB).
    private static int StreamFileFromImage(string imagePath, string fatPath, Stream destination, out long bytesCopied)
    {
        long total = 0;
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
                byte[] buffer = new byte[1024 * 1024];
                while (total < file.Length)
                {
                    int chunk = (int)Math.Min(buffer.Length, file.Length - total);
                    FatIoResult read = file.Read(buffer, 0, total, chunk);
                    if (!read.IsSuccess || read.BytesTransferred == 0)
                    {
                        Console.Error.WriteLine($"Read failed for '{fatPath}': {read.Error}");
                        return 1;
                    }

                    destination.Write(buffer, 0, read.BytesTransferred);
                    total += read.BytesTransferred;
                }

                TraceCli($"Read {total} bytes from '{fatPath}'.");
                return 0;
            }
            finally
            {
                opened.Value!.Close();
            }
        });

        bytesCopied = total;
        return rc;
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

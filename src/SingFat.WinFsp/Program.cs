using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Fsp;
using SingFat.Device;
using SingFat.Diagnostics;
using SingFat.Volume;
using SingFat.Volume.Models;

namespace SingFat.WinFsp;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "-?" or "/?")
        {
            PrintUsage();
            return 0;
        }

        bool readOnly = true;
        var traceLevel = FatTraceLevel.None;
        bool traceMethods = false;
        bool winfspDebug = false;
        int cacheMb = FatMountSettings.DefaultCacheMegabytes;
        int writeQueue = FatMountSettings.DefaultWriteQueueSize;
        List<string> positionals = [];

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--rw":
                case "--read-write":
                    readOnly = false;
                    break;
                case "--ro":
                case "--read-only":
                    readOnly = true;
                    break;
                case "-v":
                case "--verbose":
                    if (traceLevel < FatTraceLevel.Info)
                    {
                        traceLevel = FatTraceLevel.Info;
                    }

                    break;
                case "-vv":
                case "--debug":
                    traceLevel = FatTraceLevel.Debug;
                    break;
                case "-m":
                case "--trace-methods":
                    traceMethods = true;
                    break;
                case "--winfsp-debug":
                    winfspDebug = true;
                    break;
                case "--cache-mb" when i + 1 < args.Length:
                    cacheMb = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--write-queue" when i + 1 < args.Length:
                    writeQueue = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                default:
                    positionals.Add(arg);
                    break;
            }
        }

        if (positionals.Count != 2)
        {
            PrintUsage();
            return 2;
        }

        string targetPath = positionals[0];
        string mountPoint = positionals[1];

        // Fail fast (before touching the device) with install guidance if the WinFsp runtime is absent.
        if (!WinFspInstallation.TryFindNativeLibrary(out _))
        {
            Console.Error.WriteLine(WinFspInstallation.MissingMessage);
            return 3;
        }

        ApplyTraceLevel(traceLevel);

        try
        {
            return MountAndServe(targetPath, mountPoint, readOnly, cacheMb, writeQueue, traceLevel, traceMethods, winfspDebug);
        }
        catch (Exception ex) when (ex is DllNotFoundException or (TypeInitializationException { InnerException: DllNotFoundException or FileNotFoundException }))
        {
            // Backstop in case the registry probe passed but the binding still could not load the native library.
            Console.Error.WriteLine($"Error: {(ex.InnerException ?? ex).Message}");
            Console.Error.WriteLine(WinFspInstallation.MissingMessage);
            return 3;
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

    private static int MountAndServe(
        string targetPath,
        string mountPoint,
        bool readOnly,
        int cacheMb,
        int writeQueue,
        FatTraceLevel traceLevel,
        bool traceMethods,
        bool winfspDebug)
    {
        using IBlockDevice device = WindowsVolumeBlockDevice.TryNormalizeDriveVolumePath(targetPath, out _, out _, out _)
            ? WindowsVolumeBlockDevice.Open(targetPath, readOnly: readOnly)
            : FileBlockDevice.Open(targetPath, readOnly: readOnly);

        var mountSettings = new FatMountSettings(
            ReadOnly: readOnly,
            CacheMegabytes: cacheMb,
            WriteQueueSize: writeQueue);

        FatContractErrorCode mountError = FatVolume.Mount(device, mountSettings);
        if (mountError != FatContractErrorCode.NoError)
        {
            Console.Error.WriteLine($"SingFat mount failed: {mountError}");
            return 1;
        }

        traceMethods = ApplyMethodTracing(traceMethods);

        try
        {
            if (winfspDebug)
            {
                _ = FileSystemHost.SetDebugLogFile("-");
            }

            var fs = new SingFatFileSystem(readOnly);
            using var host = new FileSystemHost(fs);

            uint debugFlags = winfspDebug ? uint.MaxValue : 0u;
            int status = host.Mount(mountPoint, null, true, debugFlags);
            if (status < 0)
            {
                Console.Error.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"WinFsp mount failed on '{mountPoint}' (NTSTATUS 0x{(uint)status:X8}). Make sure the drive letter is free and WinFsp is installed."));
                return 1;
            }

            string actualMount = host.MountPoint() ?? mountPoint;
            FatVolumeInfo info = FatVolume.Info;
            string modeLabel = readOnly ? "read-only" : "read-write";

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Mounted '{device.Name}' ({info.Version}, label '{FatVolume.VolumeLabel}', {modeLabel}) on {actualMount}"));
            Console.WriteLine("Powered by WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos (https://github.com/winfsp/winfsp)");

            if (Console.IsInputRedirected)
            {
                Console.WriteLine("Press Ctrl+C to unmount cleanly.");
            }
            else
            {
                PrintHotkeys();
            }

            using var stopEvent = new ManualResetEventSlim(false);
            using var cleanupDone = new ManualResetEventSlim(false);
            void OnCancel(object? sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                stopEvent.Set();
            }

            // Closing the console window (SIGHUP), logoff, or shutdown (SIGTERM) would otherwise kill the process
            // without flushing queued writes or setting the FAT clean-shutdown bit. Windows allows a few seconds.
            void OnTerminate(PosixSignalContext context)
            {
                context.Cancel = true;
                stopEvent.Set();
                _ = cleanupDone.Wait(TimeSpan.FromSeconds(4.5));
            }

            using PosixSignalRegistration sigHup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, OnTerminate);
            using PosixSignalRegistration sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnTerminate);

            Console.CancelKeyPress += OnCancel;
            try
            {
                if (Console.IsInputRedirected)
                {
                    stopEvent.Wait();
                }
                else
                {
                    RunInteractiveLoop(stopEvent, readOnly, ref traceLevel, ref traceMethods);
                }
            }
            finally
            {
                Console.CancelKeyPress -= OnCancel;
                Console.WriteLine($"Unmounting {actualMount}...");
                host.Unmount();
                FatVolume.Unmount();
                cleanupDone.Set();
            }

            return 0;
        }
        finally
        {
            FatVolume.Unmount();
        }
    }

    private static void RunInteractiveLoop(
        ManualResetEventSlim stopEvent,
        bool readOnly,
        ref FatTraceLevel traceLevel,
        ref bool traceMethods)
    {
        while (!stopEvent.Wait(75))
        {
            while (Console.KeyAvailable && !stopEvent.IsSet)
            {
                ConsoleKeyInfo key = Console.ReadKey(intercept: true);
                switch (key.Key)
                {
                    case ConsoleKey.C:
                        DumpCacheSummary(detailed: false, traceMethods);
                        break;
                    case ConsoleKey.D:
                        DumpCacheSummary(detailed: true, traceMethods);
                        break;
                    case ConsoleKey.F:
                        FlushVolume(readOnly);
                        break;
                    case ConsoleKey.M:
                        traceMethods = ApplyMethodTracing(!traceMethods);
                        Console.WriteLine($"[Interactive] Method tracing: {(traceMethods ? "ON" : "OFF")}");
                        break;
                    case ConsoleKey.V:
                        traceLevel = traceLevel switch
                        {
                            FatTraceLevel.None => FatTraceLevel.Info,
                            FatTraceLevel.Info => FatTraceLevel.Debug,
                            _ => FatTraceLevel.None,
                        };
                        ApplyTraceLevel(traceLevel);
                        Console.WriteLine($"[Interactive] Trace level: {traceLevel}");
                        break;
                    case ConsoleKey.H:
                        PrintHotkeys();
                        break;
                    case ConsoleKey.Q:
                        stopEvent.Set();
                        return;
                    default:
                        if (key.KeyChar == '?')
                        {
                            PrintHotkeys();
                        }

                        break;
                }
            }
        }
    }

    private static void DumpCacheSummary(bool detailed, bool restoreMethodTrace)
    {
        if (restoreMethodTrace)
        {
            FatMethodTrace.Sink = null;
        }

        try
        {
            FatCacheSummary summary = FatVolume.GetCacheSummary(includeDetails: detailed);
            Console.Write(CacheSummaryFormatter.Format(summary, detailed));
        }
        finally
        {
            if (restoreMethodTrace)
            {
                ApplyMethodTracing(enabled: true);
            }
        }
    }

    private static void FlushVolume(bool readOnly)
    {
        if (readOnly || FatVolume.IsReadOnly)
        {
            Console.WriteLine("[Interactive] Volume is mounted read-only; nothing to flush.");
            return;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            FatVolume.Flush();
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"[Interactive] Flush failed: {ex.Message}");
            return;
        }

        sw.Stop();

        FatCacheSummary after = FatVolume.GetCacheSummary(includeDetails: false);
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"[Interactive] Flushed in {sw.ElapsedMilliseconds} ms (dirty slots: sector={after.SectorCache.TotalDirtySlots}, cluster={after.ClusterCache.TotalDirtySlots}, writeQueue={after.WriteQueueCount}/{after.WriteQueueCapacity})."));
    }

    private static void ApplyTraceLevel(FatTraceLevel traceLevel)
    {
        // Always surface Warning/Error diagnostics (such as Win32 I/O failures and USB resume reopens)
        // even when -v / -vv informational tracing is off.
        FatTrace.MinimumLevel = traceLevel == FatTraceLevel.None ? FatTraceLevel.Warning : traceLevel;
        FatTrace.Sink = static (level, message) =>
            Console.Error.WriteLine($"[{level.ToString().ToUpperInvariant()}] {message}");
    }

    private static bool ApplyMethodTracing(bool enabled)
    {
        if (enabled && !FatMethodTrace.IsInstrumented)
        {
            Console.Error.WriteLine("Warning: method tracing is only compiled into Debug builds of SingFat; ignoring -m.");
            FatMethodTrace.Sink = null;
            return false;
        }

        FatMethodTrace.Sink = enabled
            ? static (typeName, methodName) => Console.Error.WriteLine($"{typeName}.{methodName}")
            : null;
        return enabled;
    }

    private static void PrintHotkeys() =>
        Console.WriteLine("Hotkeys: [c] cache summary  [d] detailed cache contents  [f] flush  [m] toggle -m  [v] cycle -v/-vv  [h] help  [q/Ctrl+C] unmount");

    private static void PrintUsage()
    {
        Console.WriteLine("SingFat.WinFsp - Mount a SingFat volume (.img or USB drive) as a real Windows drive via WinFsp");
        Console.WriteLine("Uses WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos (https://github.com/winfsp/winfsp)");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  SingFat.WinFsp <target> <mountpoint> [options]");
        Console.WriteLine();
        Console.WriteLine("Arguments:");
        Console.WriteLine("  <target>            FAT .img file path OR Windows drive letter (e.g. D: or \\\\.\\D:)");
        Console.WriteLine("  <mountpoint>        Free Windows drive letter (e.g. S:) or '*' for auto-assigned drive");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --ro, --read-only   Mount read-only (default; safe alongside mounted USB drives)");
        Console.WriteLine("  --rw, --read-write  Mount read-write (locks & dismounts raw USB target while mounted)");
        Console.WriteLine($"  --cache-mb <MB>     Block cache size in MiB (default: {FatMountSettings.DefaultCacheMegabytes}, max: {FatMountSettings.MaxCacheMegabytes})");
        Console.WriteLine($"  --write-queue <N>   Async write-behind queue depth (default: {FatMountSettings.DefaultWriteQueueSize}, max: {FatMountSettings.MaxWriteQueueSize})");
        Console.WriteLine("  -v, --verbose       Trace SingFat mount/unmount & cache/I/O stats to stderr");
        Console.WriteLine("  -vv, --debug        Trace SingFat per-sector/FAT details to stderr");
        Console.WriteLine("  -m, --trace-methods Print ClassName.MethodName on every SingFat method entry (after mount; Debug builds only)");
        Console.WriteLine("  --winfsp-debug      Enable WinFsp native IRP debug log to stderr");
    }
}

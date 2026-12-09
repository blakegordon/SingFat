using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SingFat;

/// <summary>
/// Windows raw-volume <see cref="IBlockDevice"/> targeting a drive-letter partition (such as <c>\\.\E:</c>)
/// with removable/USB safety guards, <c>FSCTL_LOCK_VOLUME</c>/<c>FSCTL_DISMOUNT_VOLUME</c>, and sector-aligned I/O.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class WindowsVolumeBlockDevice : IBlockDevice
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileFlagNoBuffering = 0x20000000;
    private const uint FileBegin = 0;

    private const uint DriveRemovable = 2;
    private const uint DriveFixed = 3;

    private const uint IoctlDiskGetDriveGeometryEx = 0x000700A0;
    private const uint IoctlDiskGetLengthInfo = 0x0007405C;
    private const uint IoctlDiskGetPartitionInfoEx = 0x00070048;
    private const uint IoctlDiskSetPartitionInfoEx = 0x0007C04C;
    private const uint IoctlStorageQueryProperty = 0x002D1400;

    private const uint FsctlLockVolume = 0x00090018;
    private const uint FsctlUnlockVolume = 0x0009001C;
    private const uint FsctlDismountVolume = 0x00090020;

    private const int ErrorAccessDenied = 5;
    private const int BusTypeUsb = 7;
    private const int BusTypeSd = 12;
    private const int BusTypeMmc = 13;

    private readonly Lock ioLock = new();
    private readonly SafeFileHandle handle;
    private readonly bool lockedVolume;
    private void* alignedBuffer;
    private int alignedBufferCapacity;
    private bool disposed;

    private WindowsVolumeBlockDevice(
        SafeFileHandle handle,
        WindowsVolumeDetails details,
        DiskAttributes attributes,
        bool lockedVolume)
    {
        this.handle = handle;
        VolumeDetails = details;
        Attributes = attributes;
        this.lockedVolume = lockedVolume;

        int initialCapacity = Math.Max(details.BytesPerSector * 64, 4096);
        alignedBuffer = NativeMemory.AlignedAlloc((nuint)initialCapacity, (nuint)Math.Max(details.BytesPerSector, 4096));
        alignedBufferCapacity = initialCapacity;
    }

    public WindowsVolumeDetails VolumeDetails { get; }

    public string Name => VolumeDetails.DevicePath;

    public long StartSector => VolumeDetails.StartSector;

    public long TotalSectors => VolumeDetails.TotalSectors;

    public int BytesPerSector => VolumeDetails.BytesPerSector;

    public DiskAttributes Attributes { get; }

    /// <summary>
    /// Recognizes Windows drive-letter volume paths (<c>E:</c>, <c>E:\</c>, <c>\\.\E:</c>, <c>\\.\E:\</c>)
    /// and normalizes them into <c>\\.\E:</c> and <c>E:\</c>.
    /// </summary>
    public static bool TryNormalizeDriveVolumePath(
        string path,
        out string devicePath,
        out string rootPath,
        out char driveLetter)
    {
        ArgumentNullException.ThrowIfNull(path);

        string trimmed = path.Trim();
        ReadOnlySpan<char> span = trimmed.AsSpan();

        if (span.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            span.StartsWith(@"//./", StringComparison.Ordinal))
        {
            span = span[4..];
        }

        if ((span.Length == 2 && span[1] == ':') ||
            (span.Length == 3 && span[1] == ':' && span[2] is '\\' or '/'))
        {
            char letter = char.ToUpperInvariant(span[0]);
            if (letter is >= 'A' and <= 'Z')
            {
                driveLetter = letter;
                devicePath = $@"\\.\{letter}:";
                rootPath = $@"{letter}:\";
                return true;
            }
        }

        devicePath = string.Empty;
        rootPath = string.Empty;
        driveLetter = '\0';
        return false;
    }

    /// <summary>
    /// Inspects a Windows drive-letter volume read-only without locking or dismounting it,
    /// enforcing removable/USB safety rules when <paramref name="requireRemovableOrUsb"/> is <see langword="true"/>.
    /// </summary>
    public static WindowsVolumeDetails Inspect(string volumePath, bool requireRemovableOrUsb = true)
    {
        ArgumentNullException.ThrowIfNull(volumePath);

        if (!TryNormalizeDriveVolumePath(volumePath, out string devicePath, out string rootPath, out char driveLetter))
        {
            throw new ArgumentException(
                $"'{volumePath}' is not a valid Windows drive-letter volume path (expected e.g. 'E:' or '\\\\.\\E:').",
                nameof(volumePath));
        }

        ValidateDriveLetterNotSystem(driveLetter, rootPath);
        uint driveTypeCode = NativeMethods.GetDriveTypeW(rootPath);
        ValidateDriveTypePreOpen(driveTypeCode, rootPath, requireRemovableOrUsb);

        using SafeFileHandle handle = OpenHandle(devicePath, readOnly: true);
        WindowsVolumeDetails details = QueryVolumeDetails(handle, driveLetter, devicePath, rootPath, driveTypeCode);

        return requireRemovableOrUsb && !details.IsRemovableMedia && !details.IsUsbOrCardBus
            ? throw new InvalidOperationException(
                $"Refusing raw access to '{devicePath}' ({details.DeviceModel}): drive is '{details.DriveType}' on bus '{details.BusType}', not a removable or USB/SD drive.")
            : details;
    }

    /// <summary>
    /// Opens a Windows drive-letter volume (<c>E:</c> or <c>\\.\E:</c>) for raw sector I/O.
    /// When <paramref name="readOnly"/> is <see langword="false"/>, enforces removable/USB safety checks,
    /// locks the volume (<c>FSCTL_LOCK_VOLUME</c>), and dismounts Windows' filesystem (<c>FSCTL_DISMOUNT_VOLUME</c>).
    /// </summary>
    public static WindowsVolumeBlockDevice Open(string volumePath, bool readOnly = false)
    {
        ArgumentNullException.ThrowIfNull(volumePath);

        if (!TryNormalizeDriveVolumePath(volumePath, out string devicePath, out string rootPath, out char driveLetter))
        {
            throw new ArgumentException(
                $"'{volumePath}' is not a valid Windows drive-letter volume path (expected e.g. 'E:' or '\\\\.\\E:').",
                nameof(volumePath));
        }

        bool enforceSafety = !readOnly;
        if (enforceSafety)
        {
            ValidateDriveLetterNotSystem(driveLetter, rootPath);
        }

        uint driveTypeCode = NativeMethods.GetDriveTypeW(rootPath);
        ValidateDriveTypePreOpen(driveTypeCode, rootPath, enforceSafety);

        SafeFileHandle handle = OpenHandle(devicePath, readOnly);
        bool locked = false;
        try
        {
            WindowsVolumeDetails details = QueryVolumeDetails(handle, driveLetter, devicePath, rootPath, driveTypeCode);

            if (enforceSafety && !details.IsRemovableMedia && !details.IsUsbOrCardBus)
            {
                throw new InvalidOperationException(
                    $"Refusing raw write access to '{devicePath}' ({details.DeviceModel}): drive is '{details.DriveType}' on bus '{details.BusType}', not a removable or USB/SD drive.");
            }

            if (details.TotalSectors <= 0)
            {
                throw new InvalidDataException($"Volume '{devicePath}' reported zero sectors.");
            }

            if (!readOnly)
            {
                LockAndDismountVolume(handle, devicePath, rootPath);
                locked = true;
            }

            DiskAttributes attributes = readOnly
                ? DiskAttributes.ReadOnly
                : details.StartSector == 0 && details.IsRemovableMedia
                    ? DiskAttributes.Removable
                    : DiskAttributes.None;

            return new WindowsVolumeBlockDevice(handle, details, attributes, locked);
        }
        catch
        {
            if (locked)
            {
                _ = TryUnlockVolume(handle);
            }

            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Updates the MBR partition type byte (e.g. <c>0x0C</c> for FAT32 LBA, <c>0x0E</c> for FAT16 LBA,
    /// <c>0x01</c> for FAT12) if this volume resides on an MBR partition whose current type differs.
    /// </summary>
    public bool TryUpdateMbrPartitionType(FatVersion version, out byte updatedType)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        updatedType = GetMbrPartitionType(version);
        if (VolumeDetails.PartitionStyle != WindowsPartitionStyle.Mbr ||
            VolumeDetails.MbrPartitionType == updatedType)
        {
            return false;
        }

        // SET_PARTITION_INFORMATION_EX: PartitionStyle (int32 @ 0) + union (8-byte aligned @ 8, total 120 bytes).
        Span<byte> request = stackalloc byte[120];
        request.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(request[..4], 0); // PARTITION_STYLE_MBR
        request[8] = updatedType;

        lock (ioLock)
        {
            fixed (byte* reqPtr = request)
            {
                bool ok = NativeMethods.DeviceIoControl(
                    handle,
                    IoctlDiskSetPartitionInfoEx,
                    reqPtr,
                    (uint)request.Length,
                    null,
                    0,
                    out _,
                    null);

                if (!ok)
                {
                    int err = Marshal.GetLastPInvokeError();
                    FatTrace.Log(
                        FatTraceLevel.Warning,
                        $"WindowsVolumeBlockDevice: IOCTL_DISK_SET_PARTITION_INFO_EX(0x{updatedType:X2}) failed on '{Name}' (Win32 error {err}).");
                    return false;
                }

                FatTrace.Log(
                    FatTraceLevel.Info,
                    $"WindowsVolumeBlockDevice: updated MBR partition type on '{Name}' from 0x{VolumeDetails.MbrPartitionType:X2} to 0x{updatedType:X2}.");
                return true;
            }
        }
    }

    public bool ReadSectors(long sectorId, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (sectorId < 0 || destination.Length == 0 || destination.Length % BytesPerSector != 0)
        {
            return false;
        }

        long sectorCount = destination.Length / BytesPerSector;
        if (sectorId + sectorCount > TotalSectors)
        {
            return false;
        }

        lock (ioLock)
        {
            EnsureAlignedBuffer(destination.Length);
            long byteOffset = checked(sectorId * BytesPerSector);
            if (!NativeMethods.SetFilePointerEx(handle, byteOffset, out _, FileBegin))
            {
                return false;
            }

            int totalRead = 0;
            while (totalRead < destination.Length)
            {
                uint remaining = (uint)(destination.Length - totalRead);
                if (!NativeMethods.ReadFile(handle, (byte*)alignedBuffer + totalRead, remaining, out uint readNow, null) ||
                    readNow == 0)
                {
                    return false;
                }

                totalRead += (int)readNow;
            }

            new ReadOnlySpan<byte>(alignedBuffer, destination.Length).CopyTo(destination);
            return true;
        }
    }

    public bool WriteSectors(long sectorId, ReadOnlySpan<byte> source)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if ((Attributes & DiskAttributes.ReadOnly) != 0)
        {
            return false;
        }

        if (sectorId < 0 || source.Length == 0 || source.Length % BytesPerSector != 0)
        {
            return false;
        }

        long sectorCount = source.Length / BytesPerSector;
        if (sectorId + sectorCount > TotalSectors)
        {
            return false;
        }

        lock (ioLock)
        {
            EnsureAlignedBuffer(source.Length);
            source.CopyTo(new Span<byte>(alignedBuffer, source.Length));

            long byteOffset = checked(sectorId * BytesPerSector);
            if (!NativeMethods.SetFilePointerEx(handle, byteOffset, out _, FileBegin))
            {
                return false;
            }

            int totalWritten = 0;
            while (totalWritten < source.Length)
            {
                uint remaining = (uint)(source.Length - totalWritten);
                if (!NativeMethods.WriteFile(handle, (byte*)alignedBuffer + totalWritten, remaining, out uint writtenNow, null) ||
                    writtenNow == 0)
                {
                    return false;
                }

                totalWritten += (int)writtenNow;
            }

            return true;
        }
    }

    public void Flush()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        lock (ioLock)
        {
            _ = NativeMethods.FlushFileBuffers(handle);
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        lock (ioLock)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;

            if ((Attributes & DiskAttributes.ReadOnly) == 0 && !handle.IsInvalid && !handle.IsClosed)
            {
                _ = NativeMethods.FlushFileBuffers(handle);
            }

            if (lockedVolume && !handle.IsInvalid && !handle.IsClosed)
            {
                _ = TryUnlockVolume(handle);
            }

            handle.Dispose();

            if (alignedBuffer is not null)
            {
                NativeMemory.AlignedFree(alignedBuffer);
                alignedBuffer = null;
                alignedBufferCapacity = 0;
            }
        }
    }

    private void EnsureAlignedBuffer(int requiredBytes)
    {
        if (requiredBytes <= alignedBufferCapacity)
        {
            return;
        }

        nuint alignment = (nuint)Math.Max(BytesPerSector, 4096);
        void* next = NativeMemory.AlignedAlloc((nuint)requiredBytes, alignment);
        if (alignedBuffer is not null)
        {
            NativeMemory.AlignedFree(alignedBuffer);
        }

        alignedBuffer = next;
        alignedBufferCapacity = requiredBytes;
    }

    private static byte GetMbrPartitionType(FatVersion version) =>
        version switch
        {
            FatVersion.Fat12 => 0x01,
            FatVersion.Fat16 => 0x0E,
            _ => 0x0C,
        };

    private static void ValidateDriveLetterNotSystem(char driveLetter, string rootPath)
    {
        string systemDir = Environment.SystemDirectory;
        if (systemDir.Length >= 2 &&
            systemDir[1] == ':' &&
            char.ToUpperInvariant(systemDir[0]) == driveLetter)
        {
            throw new InvalidOperationException(
                $"Refusing raw volume access to system drive '{rootPath}'.");
        }
    }

    private static void ValidateDriveTypePreOpen(uint driveTypeCode, string rootPath, bool requireRemovableOrUsb)
    {
        if (driveTypeCode is 0 or 1)
        {
            throw new IOException($"Drive '{rootPath}' does not exist or has no mounted volume.");
        }

        if (requireRemovableOrUsb && driveTypeCode is not DriveRemovable and not DriveFixed)
        {
            throw new InvalidOperationException(
                $"Refusing raw access to '{rootPath}' (drive type: {FormatDriveType(driveTypeCode)}).");
        }
    }

    private static SafeFileHandle OpenHandle(string devicePath, bool readOnly)
    {
        uint access = readOnly ? GenericRead : GenericRead | GenericWrite;

        // Keep FILE_FLAG_NO_BUFFERING for direct sector-aligned I/O, without FILE_FLAG_WRITE_THROUGH
        // so sequential bulk writes aren't stalled per-command; Flush() / Dispose() call FlushFileBuffers.
        SafeFileHandle handle = NativeMethods.CreateFileW(
            devicePath,
            access,
            FileShareRead | FileShareWrite,
            null,
            OpenExisting,
            FileFlagNoBuffering,
            IntPtr.Zero);

        if (!handle.IsInvalid)
        {
            return handle;
        }

        int err = Marshal.GetLastPInvokeError();
        handle.Dispose();

        if (err == ErrorAccessDenied)
        {
            throw new UnauthorizedAccessException(
                $"Access denied opening raw volume '{devicePath}'. Run this command from an elevated Administrator terminal.");
        }

        throw new IOException(
            $"Failed to open raw volume '{devicePath}': {new Win32Exception(err).Message} (Win32 error {err}).");
    }

    private static void LockAndDismountVolume(SafeFileHandle handle, string devicePath, string rootPath)
    {
        if (!NativeMethods.DeviceIoControl(handle, FsctlLockVolume, null, 0, null, 0, out _, null))
        {
            int err = Marshal.GetLastPInvokeError();
            throw new IOException(
                $"Could not lock volume '{devicePath}' (Win32 error {err}: {new Win32Exception(err).Message}). Close any Explorer windows or programs using '{rootPath}' and try again.");
        }

        if (!NativeMethods.DeviceIoControl(handle, FsctlDismountVolume, null, 0, null, 0, out _, null))
        {
            int err = Marshal.GetLastPInvokeError();
            throw new IOException(
                $"Could not dismount volume '{devicePath}' (Win32 error {err}: {new Win32Exception(err).Message}).");
        }

        FatTrace.Log(FatTraceLevel.Info, $"WindowsVolumeBlockDevice: locked and dismounted '{devicePath}'.");
    }

    private static bool TryUnlockVolume(SafeFileHandle handle) =>
        NativeMethods.DeviceIoControl(handle, FsctlUnlockVolume, null, 0, null, 0, out _, null);

    private static WindowsVolumeDetails QueryVolumeDetails(
        SafeFileHandle handle,
        char driveLetter,
        string devicePath,
        string rootPath,
        uint driveTypeCode)
    {
        int bytesPerSector = QueryBytesPerSector(handle, devicePath);
        long totalBytes = QueryLengthBytes(handle, devicePath);
        long totalSectors = totalBytes / bytesPerSector;

        QueryPartitionInfo(
            handle,
            bytesPerSector,
            out WindowsPartitionStyle partitionStyle,
            out byte mbrPartitionType,
            out long startSector);

        QueryStorageDeviceDescriptor(
            handle,
            out bool removableByDescriptor,
            out int busTypeCode,
            out string deviceModel);

        QueryCurrentVolumeInfo(rootPath, out string currentLabel, out string currentFileSystem);

        bool isRemovable = driveTypeCode == DriveRemovable || removableByDescriptor;
        bool isUsbOrCard = busTypeCode is BusTypeUsb or BusTypeSd or BusTypeMmc;

        return new WindowsVolumeDetails(
            driveLetter,
            devicePath,
            rootPath,
            FormatDriveType(driveTypeCode),
            FormatBusType(busTypeCode),
            deviceModel,
            currentLabel,
            currentFileSystem,
            partitionStyle,
            mbrPartitionType,
            startSector,
            bytesPerSector,
            totalSectors,
            isRemovable,
            isUsbOrCard);
    }

    private static int QueryBytesPerSector(SafeFileHandle handle, string devicePath)
    {
        Span<byte> buffer = stackalloc byte[256];
        fixed (byte* ptr = buffer)
        {
            if (!NativeMethods.DeviceIoControl(
                    handle,
                    IoctlDiskGetDriveGeometryEx,
                    null,
                    0,
                    ptr,
                    (uint)buffer.Length,
                    out uint returned,
                    null) || returned < 24)
            {
                int err = Marshal.GetLastPInvokeError();
                throw new IOException(
                    $"Failed to query geometry for '{devicePath}': {new Win32Exception(err).Message} (Win32 error {err}).");
            }
        }

        int bytesPerSector = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(20, 4));
        return bytesPerSector <= 0
            ? throw new InvalidDataException($"Volume '{devicePath}' reported invalid sector size {bytesPerSector}.")
            : bytesPerSector;
    }

    private static long QueryLengthBytes(SafeFileHandle handle, string devicePath)
    {
        long length = 0;
        if (!NativeMethods.DeviceIoControl(
                handle,
                IoctlDiskGetLengthInfo,
                null,
                0,
                &length,
                sizeof(long),
                out uint returned,
                null) || returned < sizeof(long))
        {
            int err = Marshal.GetLastPInvokeError();
            throw new IOException(
                $"Failed to query length for '{devicePath}': {new Win32Exception(err).Message} (Win32 error {err}).");
        }

        return length <= 0
            ? throw new InvalidDataException($"Volume '{devicePath}' reported invalid length {length}.")
            : length;
    }

    private static void QueryPartitionInfo(
        SafeFileHandle handle,
        int bytesPerSector,
        out WindowsPartitionStyle style,
        out byte mbrPartitionType,
        out long startSector)
    {
        Span<byte> buffer = stackalloc byte[256];
        bool ok;
        uint returned;
        fixed (byte* ptr = buffer)
        {
            ok = NativeMethods.DeviceIoControl(
                handle,
                IoctlDiskGetPartitionInfoEx,
                null,
                0,
                ptr,
                (uint)buffer.Length,
                out returned,
                null);
        }

        if (!ok || returned < 33)
        {
            style = WindowsPartitionStyle.Raw;
            mbrPartitionType = 0;
            startSector = 0;
            return;
        }

        int rawStyle = BinaryPrimitives.ReadInt32LittleEndian(buffer[..4]);
        long startingOffset = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(8, 8));
        startSector = startingOffset > 0 ? startingOffset / bytesPerSector : 0;

        style = rawStyle switch
        {
            0 => WindowsPartitionStyle.Mbr,
            1 => WindowsPartitionStyle.Gpt,
            2 => WindowsPartitionStyle.Raw,
            _ => WindowsPartitionStyle.Unknown,
        };

        mbrPartitionType = style == WindowsPartitionStyle.Mbr ? buffer[32] : (byte)0;
    }

    private static void QueryStorageDeviceDescriptor(
        SafeFileHandle handle,
        out bool removableMedia,
        out int busType,
        out string model)
    {
        Span<byte> query = stackalloc byte[12];
        query.Clear(); // PropertyId = StorageDeviceProperty (0), QueryType = PropertyStandardQuery (0)

        Span<byte> output = stackalloc byte[1024];
        bool ok;
        uint returned;
        fixed (byte* qPtr = query)
        fixed (byte* outPtr = output)
        {
            ok = NativeMethods.DeviceIoControl(
                handle,
                IoctlStorageQueryProperty,
                qPtr,
                (uint)query.Length,
                outPtr,
                (uint)output.Length,
                out returned,
                null);
        }

        if (!ok || returned < 32)
        {
            removableMedia = false;
            busType = 0;
            model = "(unknown device)";
            return;
        }

        removableMedia = output[10] != 0;
        uint vendorOffset = BinaryPrimitives.ReadUInt32LittleEndian(output.Slice(12, 4));
        uint productOffset = BinaryPrimitives.ReadUInt32LittleEndian(output.Slice(16, 4));
        busType = BinaryPrimitives.ReadInt32LittleEndian(output.Slice(28, 4));

        string vendor = ReadAsciiZ(output[..(int)returned], vendorOffset);
        string product = ReadAsciiZ(output[..(int)returned], productOffset);
        model = (vendor.Length, product.Length) switch
        {
            (> 0, > 0) => $"{vendor} {product}",
            (> 0, 0) => vendor,
            (0, > 0) => product,
            _ => "(unknown device)",
        };
    }

    private static void QueryCurrentVolumeInfo(string rootPath, out string volumeLabel, out string fileSystemName)
    {
        Span<char> labelBuffer = stackalloc char[261];
        Span<char> fsBuffer = stackalloc char[261];

        bool ok;
        fixed (char* labelPtr = labelBuffer)
        fixed (char* fsPtr = fsBuffer)
        {
            ok = NativeMethods.GetVolumeInformationW(
                rootPath,
                labelPtr,
                (uint)labelBuffer.Length,
                null,
                null,
                null,
                fsPtr,
                (uint)fsBuffer.Length);
        }

        if (!ok)
        {
            volumeLabel = string.Empty;
            fileSystemName = "(unformatted/raw)";
            return;
        }

        volumeLabel = ReadNullTerminated(labelBuffer);
        fileSystemName = ReadNullTerminated(fsBuffer);
        if (fileSystemName.Length == 0)
        {
            fileSystemName = "(unknown)";
        }
    }

    private static string ReadAsciiZ(ReadOnlySpan<byte> buffer, uint offset)
    {
        if (offset == 0 || offset >= (uint)buffer.Length)
        {
            return string.Empty;
        }

        ReadOnlySpan<byte> slice = buffer[(int)offset..];
        int terminator = slice.IndexOf((byte)0);
        if (terminator >= 0)
        {
            slice = slice[..terminator];
        }

        return Encoding.ASCII.GetString(slice).Trim();
    }

    private static string ReadNullTerminated(ReadOnlySpan<char> buffer)
    {
        int terminator = buffer.IndexOf('\0');
        return terminator >= 0 ? new string(buffer[..terminator]) : new string(buffer);
    }

    private static string FormatDriveType(uint driveTypeCode) =>
        driveTypeCode switch
        {
            0 => "Unknown",
            1 => "NoRootDirectory",
            2 => "Removable",
            3 => "Fixed",
            4 => "Remote",
            5 => "CdRom",
            6 => "RamDisk",
            _ => $"Other({driveTypeCode})",
        };

    private static string FormatBusType(int busTypeCode) =>
        busTypeCode switch
        {
            0 => "Unknown",
            1 => "Scsi",
            2 => "Atapi",
            3 => "Ata",
            4 => "1394",
            5 => "Ssa",
            6 => "Fibre",
            7 => "Usb",
            8 => "Raid",
            9 => "iScsi",
            10 => "Sas",
            11 => "Sata",
            12 => "Sd",
            13 => "Mmc",
            14 => "Virtual",
            15 => "FileBackedVirtual",
            16 => "Spaces",
            17 => "Nvme",
            _ => $"Other({busTypeCode})",
        };

    [ExcludeFromMethodTrace]
    private static partial class NativeMethods
    {
        [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static partial SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            void* lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            void* lpInBuffer,
            uint nInBufferSize,
            void* lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            void* lpOverlapped);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool SetFilePointerEx(
            SafeFileHandle hFile,
            long liDistanceToMove,
            out long lpNewFilePointer,
            uint dwMoveMethod);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool ReadFile(
            SafeFileHandle hFile,
            void* lpBuffer,
            uint nNumberOfBytesToRead,
            out uint lpNumberOfBytesRead,
            void* lpOverlapped);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool WriteFile(
            SafeFileHandle hFile,
            void* lpBuffer,
            uint nNumberOfBytesToWrite,
            out uint lpNumberOfBytesWritten,
            void* lpOverlapped);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool FlushFileBuffers(SafeFileHandle hFile);

        [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static partial uint GetDriveTypeW(string lpRootPathName);

        [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool GetVolumeInformationW(
            string lpRootPathName,
            char* lpVolumeNameBuffer,
            uint nVolumeNameSize,
            uint* lpVolumeSerialNumber,
            uint* lpMaximumComponentLength,
            uint* lpFileSystemFlags,
            char* lpFileSystemNameBuffer,
            uint nFileSystemNameSize);
    }
}

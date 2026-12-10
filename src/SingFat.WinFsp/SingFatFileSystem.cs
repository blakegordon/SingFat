using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Fsp;
using SingFat.Directories;
using SingFat.Files;
using SingFat.Volume;
using SingFat.Directories.Models;
using SingFat.Files.Models;
using SingFat.Volume.Models;
using FspFileInfo = Fsp.Interop.FileInfo;
using FspVolumeInfo = Fsp.Interop.VolumeInfo;

namespace SingFat.WinFsp;

/// <summary>
/// WinFsp user-mode filesystem host backed directly by Singularity's ported <see cref="FatVolume"/>.
/// </summary>
internal sealed class SingFatFileSystem : FileSystemBase
{
    private const string DefaultSddl = "O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;WD)";

    private static readonly long FatEpochFileTimeUtc =
        new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToFileTimeUtc();

    private readonly byte[] defaultSecurityDescriptor;
    private readonly bool readOnly;
    private readonly long mountFileTimeUtc = DateTime.UtcNow.ToFileTimeUtc();
    private readonly ConcurrentDictionary<string, bool> pendingDeletes = new(StringComparer.OrdinalIgnoreCase);

    internal SingFatFileSystem(bool readOnly)
    {
        this.readOnly = readOnly;
        var descriptor = new RawSecurityDescriptor(DefaultSddl);
        defaultSecurityDescriptor = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(defaultSecurityDescriptor, 0);
    }

    private sealed class OpenHandle : IDisposable
    {
        private int closed;

        internal OpenHandle(string fatPath, FatFile file)
        {
            FatPath = fatPath;
            File = file;
            IsDirectory = false;
        }

        internal OpenHandle(string fatPath, FatDirectory directory)
        {
            FatPath = fatPath;
            Directory = directory;
            IsDirectory = true;
        }

        internal string FatPath { get; }

        internal FatFile? File { get; }

        internal FatDirectory? Directory { get; }

        internal bool IsDirectory { get; }

        internal (string Name, FspFileInfo Info)[]? CachedDirectoryEntries { get; set; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0)
            {
                return;
            }

            File?.Close();
            Directory?.Close();
        }
    }

    public override int ExceptionHandler(Exception ex)
    {
        if (ex is IOException)
        {
            Console.Error.WriteLine($"[ERROR] SingFat.WinFsp I/O error: {ex.Message}");
            return STATUS_UNEXPECTED_IO_ERROR;
        }

        return base.ExceptionHandler(ex);
    }

    public override int Init(object Host0)
    {
        var host = (FileSystemHost)Host0;
        FatVolumeInfo info = FatVolume.Info;

        host.SectorSize = (ushort)info.BytesPerSector;
        host.SectorsPerAllocationUnit = (ushort)info.SectorsPerCluster;
        host.MaxComponentLength = 255;
        host.FileInfoTimeout = 1000;
        host.CaseSensitiveSearch = false;
        host.CasePreservedNames = true;
        host.UnicodeOnDisk = true;
        host.PersistentAcls = false;
        host.NamedStreams = false;
        host.PassQueryDirectoryPattern = false;
        host.PostCleanupWhenModifiedOnly = true;
        host.FlushAndPurgeOnCleanup = true;
        host.VolumeCreationTime = (ulong)mountFileTimeUtc;
        host.VolumeSerialNumber = FatVolume.VolumeSerialNumber;
        host.FileSystemName = $"SingFat-{info.Version}";

        return STATUS_SUCCESS;
    }

    public override int GetVolumeInfo(out FspVolumeInfo VolumeInfo)
    {
        VolumeInfo = default;
        VolumeInfo.TotalSize = (ulong)FatVolume.TotalSpaceBytes;
        VolumeInfo.FreeSize = (ulong)FatVolume.FreeSpaceBytes;

        string label = FatVolume.VolumeLabel;
        if (label.Length == 0)
        {
            label = "SINGFAT";
        }

        VolumeInfo.SetVolumeLabel(label);
        return STATUS_SUCCESS;
    }

    public override int GetSecurityByName(
        string FileName,
        out uint FileAttributes,
        ref byte[]? SecurityDescriptor)
    {
        if (IsUnsupportedStreamPath(FileName))
        {
            FileAttributes = 0;
            return STATUS_OBJECT_NAME_NOT_FOUND;
        }

        string fatPath = ToFatPath(FileName);
        if (string.Equals(fatPath, "/", StringComparison.Ordinal))
        {
            FileAttributes = BuildWindowsAttributes(isDirectory: true);
            if (SecurityDescriptor is not null)
            {
                SecurityDescriptor = defaultSecurityDescriptor;
            }

            return STATUS_SUCCESS;
        }

        FatResult<FatFileAttributes> attrs = FatVolume.GetAttributes(fatPath);
        if (!attrs.IsSuccess)
        {
            FileAttributes = 0;
            return MapNotFoundError(fatPath, attrs.Error);
        }

        FileAttributes = BuildWindowsAttributes(attrs.Value.Type == FatNodeType.Directory);
        if (SecurityDescriptor is not null)
        {
            SecurityDescriptor = defaultSecurityDescriptor;
        }

        return STATUS_SUCCESS;
    }

    public override int Open(
        string FileName,
        uint CreateOptions,
        uint GrantedAccess,
        out object? FileNode,
        out object? FileDesc,
        out FspFileInfo FileInfo,
        out string? NormalizedName)
    {
        FileNode = null;
        FileDesc = null;
        FileInfo = default;
        NormalizedName = null;

        if (IsUnsupportedStreamPath(FileName))
        {
            return STATUS_OBJECT_NAME_NOT_FOUND;
        }

        string fatPath = ToFatPath(FileName);
        FatResult<FsObject> opened = FatVolume.OpenObject(fatPath);
        if (!opened.IsSuccess)
        {
            return MapNotFoundError(fatPath, opened.Error);
        }

        FsObject fsObj = opened.Value!;
        bool isDir = fsObj is FatDirectory;

        if ((CreateOptions & FILE_DIRECTORY_FILE) != 0 && !isDir)
        {
            ((FatFile)fsObj).Close();
            return STATUS_NOT_A_DIRECTORY;
        }

        if ((CreateOptions & FILE_NON_DIRECTORY_FILE) != 0 && isDir)
        {
            ((FatDirectory)fsObj).Close();
            return STATUS_FILE_IS_A_DIRECTORY;
        }

        OpenHandle handle = isDir
            ? new OpenHandle(fatPath, (FatDirectory)fsObj)
            : new OpenHandle(fatPath, (FatFile)fsObj);

        FileDesc = handle;
        NormalizedName = FileName;
        FileInfo = BuildFileInfo(handle);
        return STATUS_SUCCESS;
    }

    public override int Create(
        string FileName,
        uint CreateOptions,
        uint GrantedAccess,
        uint FileAttributes,
        byte[]? SecurityDescriptor,
        ulong AllocationSize,
        out object? FileNode,
        out object? FileDesc,
        out FspFileInfo FileInfo,
        out string? NormalizedName)
    {
        FileNode = null;
        FileDesc = null;
        FileInfo = default;
        NormalizedName = null;

        if (readOnly || FatVolume.IsReadOnly)
        {
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        if (IsUnsupportedStreamPath(FileName))
        {
            return STATUS_OBJECT_NAME_INVALID;
        }

        string fatPath = ToFatPath(FileName);
        if ((CreateOptions & FILE_DIRECTORY_FILE) != 0)
        {
            FatErrorCode dirErr = FatVolume.CreateDirectory(fatPath);
            if (dirErr != FatErrorCode.NoError)
            {
                return MapFatError(dirErr);
            }

            FatResult<FatDirectory> openedDir = FatVolume.OpenDirectory(fatPath);
            if (!openedDir.IsSuccess)
            {
                return MapFatError(openedDir.Error);
            }

            var dirHandle = new OpenHandle(fatPath, openedDir.Value!);
            FileDesc = dirHandle;
            NormalizedName = FileName;
            FileInfo = BuildFileInfo(dirHandle);
            return STATUS_SUCCESS;
        }

        FatResult<FatFile> created = FatVolume.CreateAndOpenFile(fatPath);
        if (!created.IsSuccess)
        {
            return MapFatError(created.Error);
        }

        FatFile file = created.Value!;

        // Note: AllocationSize is only a hint. FatFile.Preallocate also sets the file *size*, which would leave a
        // writer that writes fewer bytes with a zero-filled (or stale) tail, so it is intentionally not used here.
        var fileHandle = new OpenHandle(fatPath, file);
        FileDesc = fileHandle;
        NormalizedName = FileName;
        FileInfo = BuildFileInfo(fileHandle);
        return STATUS_SUCCESS;
    }

    public override int Overwrite(
        object? FileNode,
        object FileDesc,
        uint FileAttributes,
        bool ReplaceFileAttributes,
        ulong AllocationSize,
        out FspFileInfo FileInfo)
    {
        FileInfo = default;
        if (readOnly || FatVolume.IsReadOnly)
        {
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        var handle = (OpenHandle)FileDesc;
        if (handle.IsDirectory || handle.File is null)
        {
            return STATUS_FILE_IS_A_DIRECTORY;
        }

        FatFileError err = handle.File.SetLength(0);
        if (err != FatFileError.NoError)
        {
            return MapFileError(err);
        }

        FileInfo = BuildFileInfo(handle);
        return STATUS_SUCCESS;
    }

    public override int Read(
        object? FileNode,
        object FileDesc,
        IntPtr Buffer,
        ulong Offset,
        uint Length,
        out uint BytesTransferred)
    {
        BytesTransferred = 0;

        var handle = (OpenHandle)FileDesc;
        if (handle.IsDirectory || handle.File is null)
        {
            return STATUS_INVALID_DEVICE_REQUEST;
        }

        FatFile file = handle.File;
        long fileLength = file.Length;
        if (Offset >= (ulong)fileLength)
        {
            return STATUS_END_OF_FILE;
        }

        if (Length == 0)
        {
            return STATUS_SUCCESS;
        }

        long available = fileLength - (long)Offset;
        int toRead = (int)Math.Min(Length, available);

        byte[] rented = ArrayPool<byte>.Shared.Rent(toRead);
        try
        {
            int totalRead = 0;
            while (totalRead < toRead)
            {
                FatIoResult result = file.Read(rented, totalRead, (long)Offset + totalRead, toRead - totalRead);
                if (!result.IsSuccess)
                {
                    return MapFileError(result.Error);
                }

                if (result.BytesTransferred == 0)
                {
                    break;
                }

                totalRead += result.BytesTransferred;
            }

            if (totalRead > 0)
            {
                Marshal.Copy(rented, 0, Buffer, totalRead);
            }

            BytesTransferred = (uint)totalRead;
            return totalRead > 0 ? STATUS_SUCCESS : STATUS_END_OF_FILE;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public override int Write(
        object? FileNode,
        object FileDesc,
        IntPtr Buffer,
        ulong Offset,
        uint Length,
        bool WriteToEndOfFile,
        bool ConstrainedIo,
        out uint BytesTransferred,
        out FspFileInfo FileInfo)
    {
        BytesTransferred = 0;
        FileInfo = default;

        if (readOnly || FatVolume.IsReadOnly)
        {
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        var handle = (OpenHandle)FileDesc;
        if (handle.IsDirectory || handle.File is null)
        {
            return STATUS_INVALID_DEVICE_REQUEST;
        }

        FatFile file = handle.File;
        long writeOffset = WriteToEndOfFile ? file.Length : (long)Offset;
        long bytesToWrite = Length;

        if (ConstrainedIo)
        {
            if (writeOffset >= file.Length)
            {
                FileInfo = BuildFileInfo(handle);
                return STATUS_SUCCESS;
            }

            bytesToWrite = Math.Min(bytesToWrite, file.Length - writeOffset);
        }

        if (bytesToWrite <= 0)
        {
            FileInfo = BuildFileInfo(handle);
            return STATUS_SUCCESS;
        }

        int count = (int)bytesToWrite;
        byte[] rented = ArrayPool<byte>.Shared.Rent(count);
        try
        {
            Marshal.Copy(Buffer, rented, 0, count);
            FatIoResult result = file.Write(rented, 0, writeOffset, count);
            if (!result.IsSuccess)
            {
                return MapFileError(result.Error);
            }

            BytesTransferred = (uint)result.BytesTransferred;
            FileInfo = BuildFileInfo(handle);
            return STATUS_SUCCESS;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public override int Flush(object? FileNode, object? FileDesc, out FspFileInfo FileInfo)
    {
        FileInfo = default;
        if (!readOnly && !FatVolume.IsReadOnly)
        {
            FatVolume.Flush();
        }

        if (FileDesc is OpenHandle handle)
        {
            FileInfo = BuildFileInfo(handle);
        }

        return STATUS_SUCCESS;
    }

    public override int GetFileInfo(object? FileNode, object FileDesc, out FspFileInfo FileInfo)
    {
        var handle = (OpenHandle)FileDesc;
        FileInfo = BuildFileInfo(handle);
        return STATUS_SUCCESS;
    }

    public override int SetBasicInfo(
        object? FileNode,
        object FileDesc,
        uint FileAttributes,
        ulong CreationTime,
        ulong LastAccessTime,
        ulong LastWriteTime,
        ulong ChangeTime,
        out FspFileInfo FileInfo)
    {
        var handle = (OpenHandle)FileDesc;
        if (readOnly || FatVolume.IsReadOnly)
        {
            FileInfo = default;
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        FileInfo = BuildFileInfo(handle);
        return STATUS_SUCCESS;
    }

    public override int SetFileSize(
        object? FileNode,
        object FileDesc,
        ulong NewSize,
        bool SetAllocationSize,
        out FspFileInfo FileInfo)
    {
        FileInfo = default;
        if (readOnly || FatVolume.IsReadOnly)
        {
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        var handle = (OpenHandle)FileDesc;
        if (handle.IsDirectory || handle.File is null)
        {
            return STATUS_FILE_IS_A_DIRECTORY;
        }

        if (!SetAllocationSize || NewSize < (ulong)handle.File.Length)
        {
            if (NewSize > uint.MaxValue)
            {
                return STATUS_DISK_FULL;
            }

            FatFileError err = handle.File.SetLength((long)NewSize);
            if (err != FatFileError.NoError)
            {
                return MapFileError(err);
            }
        }

        FileInfo = BuildFileInfo(handle);
        return STATUS_SUCCESS;
    }

    public override int CanDelete(object? FileNode, object FileDesc, string FileName)
    {
        if (readOnly || FatVolume.IsReadOnly)
        {
            return STATUS_MEDIA_WRITE_PROTECTED;
        }

        var handle = (OpenHandle)FileDesc;
        return string.Equals(handle.FatPath, "/", StringComparison.Ordinal)
            ? STATUS_CANNOT_DELETE
            : handle.IsDirectory && handle.Directory is not null && !handle.Directory.IsEmpty
                ? STATUS_DIRECTORY_NOT_EMPTY
                : STATUS_SUCCESS;
    }

    public override void Cleanup(object? FileNode, object FileDesc, string? FileName, uint Flags)
    {
        var handle = (OpenHandle)FileDesc;
        if ((Flags & CleanupDelete) == 0 || readOnly || FatVolume.IsReadOnly)
        {
            return;
        }

        string fatPath = handle.FatPath;
        bool isDirectory = handle.IsDirectory;

        // SingFat requires all open handles to be closed before deleting the entry.
        handle.Dispose();

        FatErrorCode err = isDirectory
            ? FatVolume.DeleteDirectory(fatPath)
            : FatVolume.DeleteFile(fatPath);

        if (err == FatErrorCode.IsOpen)
        {
            // Another handle (e.g., Windows Cache Manager) is still open; retry when it closes.
            pendingDeletes[fatPath] = isDirectory;
        }
        else
        {
            _ = pendingDeletes.TryRemove(fatPath, out _);
        }
    }

    public override void Close(object? FileNode, object FileDesc)
    {
        var handle = (OpenHandle)FileDesc;
        string fatPath = handle.FatPath;
        handle.Dispose();

        if (!readOnly && !FatVolume.IsReadOnly && pendingDeletes.TryGetValue(fatPath, out bool isDirectory))
        {
            FatErrorCode err = isDirectory
                ? FatVolume.DeleteDirectory(fatPath)
                : FatVolume.DeleteFile(fatPath);

            if (err != FatErrorCode.IsOpen)
            {
                _ = pendingDeletes.TryRemove(fatPath, out _);
            }
        }
    }

    public override int GetSecurity(object? FileNode, object FileDesc, ref byte[]? SecurityDescriptor)
    {
        SecurityDescriptor = defaultSecurityDescriptor;
        return STATUS_SUCCESS;
    }

    public override bool ReadDirectoryEntry(
        object? FileNode,
        object FileDesc,
        string? Pattern,
        string? Marker,
        ref object? Context,
        out string? FileName,
        out FspFileInfo FileInfo)
    {
        var handle = (OpenHandle)FileDesc;
        if (!handle.IsDirectory || handle.Directory is null)
        {
            FileName = null;
            FileInfo = default;
            return false;
        }

        handle.CachedDirectoryEntries ??= BuildSortedDirectoryEntries(handle);
        (string Name, FspFileInfo Info)[] entries = handle.CachedDirectoryEntries;

        int index = Context is null
            ? Marker is not null ? FindIndexAfterMarker(entries, Marker) : 0
            : (int)Context;

        if (index < entries.Length)
        {
            Context = index + 1;
            FileName = entries[index].Name;
            FileInfo = entries[index].Info;
            return true;
        }

        FileName = null;
        FileInfo = default;
        return false;
    }

    private (string Name, FspFileInfo Info)[] BuildSortedDirectoryEntries(OpenHandle handle)
    {
        FatDirectory dir = handle.Directory!;
        IReadOnlyList<FatEnumerationRecord> raw = dir.Enumerate();
        List<(string Name, FspFileInfo Info)> list = [];

        if (!string.Equals(handle.FatPath, "/", StringComparison.Ordinal))
        {
            FspFileInfo selfInfo = BuildFileInfo(handle);
            list.Add((".", selfInfo));
            list.Add(("..", selfInfo));
        }

        foreach (FatEnumerationRecord record in raw)
        {
            FatResult<FatFileAttributes> attrResult = dir.GetAttributes(record.Path);
            FspFileInfo entryInfo = attrResult.IsSuccess
                ? BuildFileInfoFromAttributes(attrResult.Value)
                : BuildMinimalFileInfo(record.Type == FatNodeType.Directory, 0);

            list.Add((record.Path, entryInfo));
        }

        list.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return [.. list];
    }

    private static int FindIndexAfterMarker((string Name, FspFileInfo Info)[] entries, string marker)
    {
        int lo = 0;
        int hi = entries.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(entries[mid].Name, marker);
            if (cmp == 0)
            {
                return mid + 1;
            }

            if (cmp < 0)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return lo;
    }

    private FspFileInfo BuildFileInfo(OpenHandle handle)
    {
        if (string.Equals(handle.FatPath, "/", StringComparison.Ordinal))
        {
            return BuildMinimalFileInfo(isDirectory: true, fileSize: 0);
        }

        if (handle.File is not null)
        {
            FatFileAttributes attrs = handle.File.GetAttributes();
            return BuildFileInfoFromAttributes(attrs with { FileSize = handle.File.Length });
        }

        return handle.Directory is not null
            ? BuildFileInfoFromAttributes(handle.Directory.GetAttributes())
            : BuildMinimalFileInfo(handle.IsDirectory, 0);
    }

    private FspFileInfo BuildFileInfoFromAttributes(FatFileAttributes attrs)
    {
        bool isDir = attrs.Type == FatNodeType.Directory;
        ulong fileSize = isDir ? 0UL : (ulong)Math.Max(0, attrs.FileSize);
        ulong clusterSize = (ulong)FatVolume.Info.BytesPerCluster;
        ulong allocSize = fileSize == 0 ? 0UL : (fileSize + clusterSize - 1) / clusterSize * clusterSize;

        ulong createTime = ToWindowsFileTime(attrs.CreationTime);
        ulong accessTime = ToWindowsFileTime(attrs.LastAccessTime);
        ulong writeTime = ToWindowsFileTime(attrs.LastWriteTime);

        return new FspFileInfo
        {
            FileAttributes = BuildWindowsAttributes(isDir),
            ReparseTag = 0,
            FileSize = fileSize,
            AllocationSize = allocSize,
            CreationTime = createTime,
            LastAccessTime = accessTime,
            LastWriteTime = writeTime,
            ChangeTime = writeTime,
            IndexNumber = 0,
            HardLinks = 0,
        };
    }

    private FspFileInfo BuildMinimalFileInfo(bool isDirectory, ulong fileSize)
    {
        ulong clusterSize = (ulong)FatVolume.Info.BytesPerCluster;
        ulong allocSize = fileSize == 0 ? 0UL : (fileSize + clusterSize - 1) / clusterSize * clusterSize;

        // FAT has no directory entry (and therefore no timestamps) for the root; report the mount time instead of
        // the 1980 epoch so Explorer doesn't show 12/31/1979.
        ulong epoch = (ulong)mountFileTimeUtc;

        return new FspFileInfo
        {
            FileAttributes = BuildWindowsAttributes(isDirectory),
            ReparseTag = 0,
            FileSize = fileSize,
            AllocationSize = allocSize,
            CreationTime = epoch,
            LastAccessTime = epoch,
            LastWriteTime = epoch,
            ChangeTime = epoch,
            IndexNumber = 0,
            HardLinks = 0,
        };
    }

    private uint BuildWindowsAttributes(bool isDirectory)
    {
        uint attrs = isDirectory
            ? (uint)System.IO.FileAttributes.Directory
            : (uint)System.IO.FileAttributes.Archive;

        if (readOnly || FatVolume.IsReadOnly)
        {
            attrs |= (uint)System.IO.FileAttributes.ReadOnly;
        }

        return attrs;
    }

    private static ulong ToWindowsFileTime(DateTime dateTime) =>
        dateTime.Year < 1601
            ? (ulong)FatEpochFileTimeUtc
            : (ulong)DateTime.SpecifyKind(dateTime, DateTimeKind.Local).ToUniversalTime().ToFileTimeUtc();

    private static bool IsUnsupportedStreamPath(string fileName) =>
        fileName.Contains(':', StringComparison.Ordinal);

    private static string ToFatPath(string windowsPath)
    {
        string converted = windowsPath.Replace('\\', '/');
        if (converted.Length == 0 || string.Equals(converted, "/", StringComparison.Ordinal))
        {
            return "/";
        }

        converted = converted.TrimEnd('/');
        return converted.StartsWith('/') ? converted : $"/{converted}";
    }

    private static int MapNotFoundError(string fatPath, FatErrorCode error)
    {
        if (error != FatErrorCode.NotFound)
        {
            return MapFatError(error);
        }

        int lastSlash = fatPath.LastIndexOf('/');
        if (lastSlash > 0)
        {
            string parentPath = fatPath[..lastSlash];
            FatResult<FatFileAttributes> parentAttrs = FatVolume.GetAttributes(parentPath);
            if (!parentAttrs.IsSuccess)
            {
                return STATUS_OBJECT_PATH_NOT_FOUND;
            }

            if (parentAttrs.Value.Type != FatNodeType.Directory)
            {
                return STATUS_NOT_A_DIRECTORY;
            }
        }

        return STATUS_OBJECT_NAME_NOT_FOUND;
    }

    private static int MapFatError(FatErrorCode error) =>
        error switch
        {
            FatErrorCode.NoError => STATUS_SUCCESS,
            FatErrorCode.NotFound => STATUS_OBJECT_NAME_NOT_FOUND,
            FatErrorCode.AlreadyExists => STATUS_OBJECT_NAME_COLLISION,
            FatErrorCode.NotDirectory => STATUS_NOT_A_DIRECTORY,
            FatErrorCode.NotFile => STATUS_FILE_IS_A_DIRECTORY,
            FatErrorCode.DirectoryNotEmpty => STATUS_DIRECTORY_NOT_EMPTY,
            FatErrorCode.DirectoryFull or FatErrorCode.CapacityReached => STATUS_DISK_FULL,
            FatErrorCode.AccessDenied => STATUS_ACCESS_DENIED,
            FatErrorCode.IsOpen => STATUS_SHARING_VIOLATION,
            FatErrorCode.BadArguments => STATUS_OBJECT_NAME_INVALID,
            _ => STATUS_UNEXPECTED_IO_ERROR,
        };

    private static int MapFileError(FatFileError error) =>
        error switch
        {
            FatFileError.NoError => STATUS_SUCCESS,
            FatFileError.NoSpace => STATUS_DISK_FULL,
            FatFileError.ReadOnly => STATUS_MEDIA_WRITE_PROTECTED,
            FatFileError.BadFileOffset or FatFileError.BadBufferOffset => STATUS_INVALID_PARAMETER,
            _ => STATUS_UNEXPECTED_IO_ERROR,
        };
}

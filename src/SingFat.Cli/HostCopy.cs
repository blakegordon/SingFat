using System.Diagnostics;
using SingFat.Files;
using SingFat.Volume;
using SingFat.Directories.Models;
using SingFat.Files.Models;
using SingFat.Volume.Models;

namespace SingFat.Cli;

internal readonly record struct HostCopySummary(
    int FilesCopied,
    int DirectoriesCreated,
    long BytesCopied,
    TimeSpan Elapsed);

internal static class HostCopy
{
    private const int StreamBufferSize = 1024 * 1024;

    private readonly record struct CopyEntry(
        string? HostFilePath,
        string RelativeFatPath,
        bool IsDirectory,
        bool IsRootFileRename);

    internal static void ValidateHostSources(IReadOnlyList<string> hostSources, bool recursive)
    {
        ArgumentNullException.ThrowIfNull(hostSources);
        if (hostSources.Count == 0)
        {
            throw new ArgumentException("At least one host source path is required.", nameof(hostSources));
        }

        foreach (string rawSource in hostSources)
        {
            if (ContainsWildcard(rawSource))
            {
                string? dirPart = Path.GetDirectoryName(rawSource);
                string searchDir = string.IsNullOrEmpty(dirPart) ? Directory.GetCurrentDirectory() : Path.GetFullPath(dirPart);
                if (!Directory.Exists(searchDir))
                {
                    throw new DirectoryNotFoundException($"Host directory not found: '{searchDir}'.");
                }

                SearchOption option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                if (Directory.GetFiles(searchDir, Path.GetFileName(rawSource), option).Length == 0)
                {
                    throw new FileNotFoundException($"No host files matched '{rawSource}'.", rawSource);
                }

                continue;
            }

            if (Directory.Exists(rawSource))
            {
                if (!recursive)
                {
                    throw new IOException($"Host path '{rawSource}' is a directory. Pass -r / --recursive to copy directories.");
                }

                continue;
            }

            if (!File.Exists(rawSource))
            {
                throw new FileNotFoundException($"Host source not found: '{rawSource}'.", rawSource);
            }
        }
    }

    internal static HostCopySummary CopyToMountedVolume(
        IReadOnlyList<string> hostSources,
        string fatDestination,
        bool recursive,
        bool overwrite,
        Action<string>? onItemCopied = null)
    {
        ArgumentNullException.ThrowIfNull(hostSources);
        ArgumentNullException.ThrowIfNull(fatDestination);

        if (hostSources.Count == 0)
        {
            throw new ArgumentException("At least one host source path is required.", nameof(hostSources));
        }

        string normalizedDest = NormalizeFatPath(fatDestination);
        bool destEndsWithSlash = fatDestination.EndsWith('/') || fatDestination.EndsWith('\\');
        bool destExistsAsDir = IsExistingFatDirectory(normalizedDest);
        bool destExistsAsFile = !destExistsAsDir && IsExistingFatFile(normalizedDest);

        List<CopyEntry> plan = BuildCopyPlan(
            hostSources,
            destEndsWithSlash,
            destExistsAsDir,
            recursive,
            out bool targetIsDirectory);

        if (targetIsDirectory && destExistsAsFile)
        {
            throw new IOException($"Destination '{normalizedDest}' already exists on the FAT volume as a file, not a directory.");
        }

        var stopwatch = Stopwatch.StartNew();
        int filesCopied = 0;
        int dirsCreated = 0;
        long bytesCopied = 0;
        byte[] buffer = new byte[StreamBufferSize];

        if (targetIsDirectory)
        {
            dirsCreated += EnsureFatDirectory(normalizedDest);
        }

        foreach (CopyEntry entry in plan)
        {
            string targetFatPath = entry.IsRootFileRename
                ? normalizedDest
                : CombineFatPath(normalizedDest, entry.RelativeFatPath);

            if (entry.IsDirectory)
            {
                dirsCreated += EnsureFatDirectory(targetFatPath);
                onItemCopied?.Invoke($"Created directory '{targetFatPath}'.");
                continue;
            }

            string hostPath = entry.HostFilePath!;
            string parentDir = GetParentFatDirectory(targetFatPath);
            dirsCreated += EnsureFatDirectory(parentDir);

            long written = StreamFileToFat(hostPath, targetFatPath, overwrite, buffer);
            filesCopied++;
            bytesCopied += written;
            onItemCopied?.Invoke($"Copied '{hostPath}' -> '{targetFatPath}' ({written} bytes).");
        }

        stopwatch.Stop();
        return new HostCopySummary(filesCopied, dirsCreated, bytesCopied, stopwatch.Elapsed);
    }

    private static List<CopyEntry> BuildCopyPlan(
        IReadOnlyList<string> hostSources,
        bool destEndsWithSlash,
        bool destExistsAsDir,
        bool recursive,
        out bool targetIsDirectory)
    {
        bool multipleSources = hostSources.Count > 1;
        bool hasWildcard = hostSources.Any(ContainsWildcard);
        bool singleDirectorySource =
            hostSources.Count == 1 &&
            !hasWildcard &&
            Directory.Exists(hostSources[0]);

        targetIsDirectory = multipleSources || hasWildcard || destEndsWithSlash || destExistsAsDir || singleDirectorySource;
        List<CopyEntry> entries = [];

        foreach (string rawSource in hostSources)
        {
            if (ContainsWildcard(rawSource))
            {
                AddWildcardEntries(rawSource, recursive, entries);
                continue;
            }

            if (Directory.Exists(rawSource))
            {
                if (!recursive)
                {
                    throw new IOException($"Host path '{rawSource}' is a directory. Pass -r / --recursive to copy directories.");
                }

                // Like `cp -r`: if copying a single directory to a new target path, place its contents directly in target;
                // if copying into an existing directory (like `/`) or alongside other sources, keep its folder name.
                bool includeTopFolderName = multipleSources || hasWildcard || destExistsAsDir || destEndsWithSlash;
                AddDirectoryEntries(rawSource, includeTopFolderName, entries);
                continue;
            }

            if (File.Exists(rawSource))
            {
                string fullPath = Path.GetFullPath(rawSource);
                if (targetIsDirectory)
                {
                    entries.Add(new CopyEntry(fullPath, Path.GetFileName(fullPath), IsDirectory: false, IsRootFileRename: false));
                }
                else
                {
                    entries.Add(new CopyEntry(fullPath, string.Empty, IsDirectory: false, IsRootFileRename: true));
                }

                continue;
            }

            throw new FileNotFoundException($"Host source not found: '{rawSource}'.", rawSource);
        }

        return entries;
    }

    private static void AddWildcardEntries(string patternPath, bool recursive, List<CopyEntry> entries)
    {
        string? dirPart = Path.GetDirectoryName(patternPath);
        string searchDir = string.IsNullOrEmpty(dirPart) ? Directory.GetCurrentDirectory() : Path.GetFullPath(dirPart);
        string pattern = Path.GetFileName(patternPath);

        if (!Directory.Exists(searchDir))
        {
            throw new DirectoryNotFoundException($"Host directory not found: '{searchDir}'.");
        }

        SearchOption option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        string[] matches = Directory.GetFiles(searchDir, pattern, option);
        Array.Sort(matches, StringComparer.OrdinalIgnoreCase);

        if (matches.Length == 0)
        {
            throw new FileNotFoundException($"No host files matched '{patternPath}'.", patternPath);
        }

        foreach (string match in matches)
        {
            string relative = Path.GetRelativePath(searchDir, match).Replace('\\', '/');
            entries.Add(new CopyEntry(match, relative, IsDirectory: false, IsRootFileRename: false));
        }
    }

    private static void AddDirectoryEntries(string sourceDir, bool includeTopFolderName, List<CopyEntry> entries)
    {
        string fullRoot = Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string topPrefix = includeTopFolderName ? Path.GetFileName(fullRoot) : string.Empty;

        if (topPrefix.Length > 0)
        {
            entries.Add(new CopyEntry(null, topPrefix, IsDirectory: true, IsRootFileRename: false));
        }

        string[] subDirs = Directory.GetDirectories(fullRoot, "*", SearchOption.AllDirectories);
        Array.Sort(subDirs, StringComparer.OrdinalIgnoreCase);
        foreach (string subDir in subDirs)
        {
            string rel = Path.GetRelativePath(fullRoot, subDir).Replace('\\', '/');
            string combined = topPrefix.Length > 0 ? $"{topPrefix}/{rel}" : rel;
            entries.Add(new CopyEntry(null, combined, IsDirectory: true, IsRootFileRename: false));
        }

        string[] files = Directory.GetFiles(fullRoot, "*", SearchOption.AllDirectories);
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        foreach (string file in files)
        {
            string rel = Path.GetRelativePath(fullRoot, file).Replace('\\', '/');
            string combined = topPrefix.Length > 0 ? $"{topPrefix}/{rel}" : rel;
            entries.Add(new CopyEntry(file, combined, IsDirectory: false, IsRootFileRename: false));
        }
    }

    private static long StreamFileToFat(string hostFilePath, string targetFatPath, bool overwrite, byte[] buffer)
    {
        using FileStream hostStream = File.OpenRead(hostFilePath);
        if (hostStream.Length > uint.MaxValue)
        {
            throw new IOException(
                $"Host file '{hostFilePath}' ({hostStream.Length} bytes) exceeds the FAT 4 GiB - 1 byte file size limit.");
        }

        FatResult<FatFileAttributes> existing = FatVolume.GetAttributes(targetFatPath);
        if (existing.IsSuccess)
        {
            if (existing.Value.Type == FatNodeType.Directory)
            {
                throw new IOException($"Destination '{targetFatPath}' already exists on the FAT volume as a directory.");
            }

            if (!overwrite)
            {
                throw new IOException($"Destination file '{targetFatPath}' already exists on the FAT volume (pass --overwrite to replace).");
            }

            FatErrorCode deleteError = FatVolume.DeleteFile(targetFatPath);
            if (deleteError != FatErrorCode.NoError)
            {
                throw new IOException($"Failed to replace existing FAT file '{targetFatPath}': {deleteError}");
            }
        }

        FatResult<FatFile> created = FatVolume.CreateAndOpenFile(targetFatPath);
        if (!created.IsSuccess)
        {
            throw new IOException($"Failed to create FAT file '{targetFatPath}': {created.Error}");
        }

        FatFile fatFile = created.Value!;
        bool succeeded = false;
        try
        {
            if (hostStream.Length > 0)
            {
                FatFileError preallocError = fatFile.Preallocate(hostStream.Length);
                if (preallocError != FatFileError.NoError)
                {
                    throw new IOException(
                        $"Failed to preallocate {hostStream.Length} bytes for '{targetFatPath}': {preallocError}");
                }
            }

            long offset = 0;
            int bytesRead;
            while ((bytesRead = hostStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                FatIoResult write = fatFile.Write(buffer, 0, offset, bytesRead);
                if (!write.IsSuccess || write.BytesTransferred != bytesRead)
                {
                    throw new IOException($"Write failed for '{targetFatPath}' at offset {offset}: {write.Error}");
                }

                offset += write.BytesTransferred;
            }

            succeeded = true;
            return offset;
        }
        finally
        {
            fatFile.Close();
            if (!succeeded)
            {
                _ = FatVolume.DeleteFile(targetFatPath);
            }
        }
    }

    private static int EnsureFatDirectory(string dirPath)
    {
        string normalized = NormalizeFatPath(dirPath);
        if (string.Equals(normalized, "/", StringComparison.Ordinal))
        {
            return 0;
        }

        int createdCount = 0;
        string current = string.Empty;
        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);

        foreach (string segment in segments)
        {
            current = $"{current}/{segment}";
            FatErrorCode error = FatVolume.CreateDirectory(current);
            if (error == FatErrorCode.NoError)
            {
                createdCount++;
                continue;
            }

            if (error == FatErrorCode.AlreadyExists)
            {
                if (!IsExistingFatDirectory(current))
                {
                    throw new IOException($"Path component '{current}' already exists on the FAT volume as a file.");
                }

                continue;
            }

            throw new IOException($"Failed to create FAT directory '{current}': {error}");
        }

        return createdCount;
    }

    private static bool IsExistingFatDirectory(string fatPath)
    {
        if (string.Equals(fatPath, "/", StringComparison.Ordinal))
        {
            return true;
        }

        FatResult<FatFileAttributes> attrs = FatVolume.GetAttributes(fatPath);
        return attrs.IsSuccess && attrs.Value.Type == FatNodeType.Directory;
    }

    private static bool IsExistingFatFile(string fatPath)
    {
        if (string.Equals(fatPath, "/", StringComparison.Ordinal))
        {
            return false;
        }

        FatResult<FatFileAttributes> attrs = FatVolume.GetAttributes(fatPath);
        return attrs.IsSuccess && attrs.Value.Type == FatNodeType.File;
    }

    private static bool ContainsWildcard(string path) =>
        path.Contains('*', StringComparison.Ordinal) || path.Contains('?', StringComparison.Ordinal);

    private static string NormalizeFatPath(string path)
    {
        string replaced = path.Replace('\\', '/').Trim();
        if (replaced.Length == 0 || string.Equals(replaced, "/", StringComparison.Ordinal))
        {
            return "/";
        }

        replaced = replaced.TrimEnd('/');
        return replaced.StartsWith('/') ? replaced : $"/{replaced}";
    }

    private static string CombineFatPath(string baseDir, string relativePath)
    {
        string cleanBase = NormalizeFatPath(baseDir);
        string cleanRel = relativePath.Replace('\\', '/').Trim('/');
        return cleanRel.Length == 0
            ? cleanBase
            : string.Equals(cleanBase, "/", StringComparison.Ordinal)
                ? $"/{cleanRel}"
                : $"{cleanBase}/{cleanRel}";
    }

    private static string GetParentFatDirectory(string fatPath)
    {
        string normalized = NormalizeFatPath(fatPath);
        int lastSlash = normalized.LastIndexOf('/');
        return lastSlash <= 0 ? "/" : normalized[..lastSlash];
    }
}

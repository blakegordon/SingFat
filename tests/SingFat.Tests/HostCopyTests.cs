using System.Text;
using SingFat.Cli;
using SingFat.Device;
using SingFat.Files;
using SingFat.Volume;
using SingFat.Directories.Models;
using SingFat.Files.Models;
using SingFat.Volume.Models;

namespace SingFat.Tests;

public sealed class HostCopyTests : IDisposable
{
    private readonly string tempDir;

    public HostCopyTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"singfat-hostcopy-{Guid.NewGuid():N}");
        _ = Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        if (FatVolume.IsMounted)
        {
            FatVolume.Unmount();
        }

        if (Directory.Exists(tempDir))
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CopySingleLargeFileStreamsAcrossMultipleChunksAndPersists()
    {
        string hostFile = Path.Combine(tempDir, "payload.bin");
        byte[] expected = new byte[200_000]; // > 3x the 64 KiB streaming buffer
        for (int i = 0; i < expected.Length; i++)
        {
            expected[i] = (byte)((i * 31 + 17) & 0xFF);
        }

        File.WriteAllBytes(hostFile, expected);

        using var device = new MemoryBlockDevice(70000, "copy-large-fat32");
        Assert.Equal(FatContractErrorCode.NoError, FatFormatter.Format(device, "COPYTEST", new FatFormatSettings(FatFormatType.Fat32, 70000)));
        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 2)));

        // Copy with rename and automatic nested parent directory creation.
        HostCopySummary summary1 = HostCopy.CopyToMountedVolume([hostFile], "/nested/dir/renamed.bin", recursive: false, overwrite: false);
        Assert.Equal(1, summary1.FilesCopied);
        Assert.Equal(2, summary1.DirectoriesCreated);
        Assert.Equal(expected.Length, summary1.BytesCopied);

        // Copy into existing root directory keeps original filename.
        HostCopySummary summary2 = HostCopy.CopyToMountedVolume([hostFile], "/", recursive: false, overwrite: false);
        Assert.Equal(1, summary2.FilesCopied);
        Assert.Equal(0, summary2.DirectoriesCreated);
        Assert.Equal(expected.Length, summary2.BytesCopied);

        FatVolume.Unmount();

        // Remount read-only and verify byte-for-byte persistence.
        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(ReadOnly: true, CacheMegabytes: 2)));
        Assert.Equal(expected, ReadAllFatBytes("/nested/dir/renamed.bin"));
        Assert.Equal(expected, ReadAllFatBytes("/payload.bin"));
        FatVolume.Unmount();
    }

    [Fact]
    public void CopyWildcardsAndMultipleSourcesCopiesMatchingFilesOnly()
    {
        File.WriteAllText(Path.Combine(tempDir, "alpha.txt"), "alpha content");
        File.WriteAllText(Path.Combine(tempDir, "beta.txt"), "beta content");
        File.WriteAllText(Path.Combine(tempDir, "ignore.log"), "should not match *.txt");
        string extraBin = Path.Combine(tempDir, "extra.bin");
        File.WriteAllBytes(extraBin, [1, 2, 3, 4, 5]);

        using var device = new MemoryBlockDevice(16384, "copy-wild-fat16");
        Assert.Equal(FatContractErrorCode.NoError, FatFormatter.Format(device, "WILD", new FatFormatSettings(FatFormatType.Fat16, 16384)));
        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 2)));

        string pattern = Path.Combine(tempDir, "*.txt");
        HostCopySummary summary = HostCopy.CopyToMountedVolume([pattern, extraBin], "/imports", recursive: false, overwrite: false);

        Assert.Equal(3, summary.FilesCopied);
        Assert.Equal(1, summary.DirectoriesCreated);

        Assert.Equal("alpha content", Encoding.UTF8.GetString(ReadAllFatBytes("/imports/alpha.txt")));
        Assert.Equal("beta content", Encoding.UTF8.GetString(ReadAllFatBytes("/imports/beta.txt")));
        Assert.Equal([1, 2, 3, 4, 5], ReadAllFatBytes("/imports/extra.bin"));
        Assert.False(FatVolume.GetAttributes("/imports/ignore.log").IsSuccess);

        FatVolume.Unmount();
    }

    [Fact]
    public void CopyRecursiveDirectoryPreservesHierarchyEmptyFilesAndEmptyFolders()
    {
        string treeRoot = Path.Combine(tempDir, "Project Folder");
        string subDir = Path.Combine(treeRoot, "Sub Folder");
        string emptyDir = Path.Combine(treeRoot, "EmptyDir");
        _ = Directory.CreateDirectory(subDir);
        _ = Directory.CreateDirectory(emptyDir);

        File.WriteAllText(Path.Combine(treeRoot, "Read Me.txt"), "root file");
        File.WriteAllText(Path.Combine(subDir, "Deep Long Filename.txt"), "deep file");
        File.WriteAllBytes(Path.Combine(subDir, "zero.bin"), []);

        using var device = new MemoryBlockDevice(70000, "copy-tree-fat32");
        Assert.Equal(FatContractErrorCode.NoError, FatFormatter.Format(device, "TREE", new FatFormatSettings(FatFormatType.Fat32, 70000)));
        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 2)));

        // Without -r, copying a directory fails.
        _ = Assert.Throws<IOException>(() => HostCopy.ValidateHostSources([treeRoot], recursive: false));

        // Copying into existing `/` preserves top-level folder name `/Project Folder/...`.
        HostCopySummary toRoot = HostCopy.CopyToMountedVolume([treeRoot], "/", recursive: true, overwrite: false);
        Assert.Equal(3, toRoot.FilesCopied);
        Assert.Equal(3, toRoot.DirectoriesCreated);
        Assert.Equal("root file", Encoding.UTF8.GetString(ReadAllFatBytes("/Project Folder/Read Me.txt")));
        Assert.Equal("deep file", Encoding.UTF8.GetString(ReadAllFatBytes("/Project Folder/Sub Folder/Deep Long Filename.txt")));
        Assert.Empty(ReadAllFatBytes("/Project Folder/Sub Folder/zero.bin"));
        Assert.Equal(FatNodeType.Directory, FatVolume.GetAttributes("/Project Folder/EmptyDir").Value.Type);

        // Copying a single directory to a new path `/snapshot` places contents directly under `/snapshot/...`.
        HostCopySummary toNew = HostCopy.CopyToMountedVolume([treeRoot], "/snapshot", recursive: true, overwrite: false);
        Assert.Equal(3, toNew.FilesCopied);
        Assert.Equal("deep file", Encoding.UTF8.GetString(ReadAllFatBytes("/snapshot/Sub Folder/Deep Long Filename.txt")));
        Assert.Equal(FatNodeType.Directory, FatVolume.GetAttributes("/snapshot/EmptyDir").Value.Type);

        FatVolume.Unmount();
    }

    [Fact]
    public void CopyRespectsOverwriteFlag()
    {
        string hostFile = Path.Combine(tempDir, "note.txt");
        File.WriteAllText(hostFile, "version 1");

        using var device = new MemoryBlockDevice(2880, "copy-overwrite-fat12");
        Assert.Equal(FatContractErrorCode.NoError, FatFormatter.Format(device, "OVERW", new FatFormatSettings(FatFormatType.Fat12, 2880)));
        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 2)));

        _ = HostCopy.CopyToMountedVolume([hostFile], "/note.txt", recursive: false, overwrite: false);
        Assert.Equal("version 1", Encoding.UTF8.GetString(ReadAllFatBytes("/note.txt")));

        File.WriteAllText(hostFile, "version 2 - updated payload!");
        _ = Assert.Throws<IOException>(() => HostCopy.CopyToMountedVolume([hostFile], "/note.txt", recursive: false, overwrite: false));

        HostCopySummary replaced = HostCopy.CopyToMountedVolume([hostFile], "/note.txt", recursive: false, overwrite: true);
        Assert.Equal(1, replaced.FilesCopied);
        Assert.Equal("version 2 - updated payload!", Encoding.UTF8.GetString(ReadAllFatBytes("/note.txt")));

        FatVolume.Unmount();
    }

    [Fact]
    public void ValidateHostSourcesRejectsMissingFilesAndUnmatchedWildcards()
    {
        _ = Assert.Throws<FileNotFoundException>(() =>
            HostCopy.ValidateHostSources([Path.Combine(tempDir, "missing.txt")], recursive: false));

        _ = Assert.Throws<FileNotFoundException>(() =>
            HostCopy.ValidateHostSources([Path.Combine(tempDir, "*.nope")], recursive: false));
    }

    private static byte[] ReadAllFatBytes(string fatPath)
    {
        FatResult<FatFile> opened = FatVolume.OpenFile(fatPath);
        Assert.True(opened.IsSuccess, $"Expected '{fatPath}' to open, got {opened.Error}");
        FatFile file = opened.Value!;
        try
        {
            byte[] data = new byte[file.Length];
            long offset = 0;
            while (offset < data.Length)
            {
                int chunk = (int)Math.Min(65536, data.Length - offset);
                FatIoResult read = file.Read(data, (int)offset, offset, chunk);
                Assert.True(read.IsSuccess);
                Assert.True(read.BytesTransferred > 0);
                offset += read.BytesTransferred;
            }

            return data;
        }
        finally
        {
            file.Close();
        }
    }
}

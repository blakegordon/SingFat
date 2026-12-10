
using SingFat.Device;
using SingFat.Directories;
using SingFat.Files;
using SingFat.Volume;
using SingFat.Volume.Models;

namespace SingFat.Tests;

/// <summary>
/// Regression tests for bugs found during the code audit (several inherited from the original Singularity code).
/// </summary>
public sealed class AuditRegressionTests : IDisposable
{
    public void Dispose()
    {
        if (FatVolume.IsMounted)
        {
            FatVolume.Unmount();
        }
    }

    [Fact]
    public void NonAsciiNamesDoNotCorruptShortNamesOrHideLaterEntries()
    {
        using var device = new MemoryBlockDevice(70000, "nonascii-fat32");
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "NONASCII", new FatFormatSettings(FatFormatType.Fat32, 70000)));

        // U+4E00 used to become short-name byte 0x00 (end of directory) and U+05E5 became 0xE5 (deleted).
        string[] names = ["\u4E00.txt", "\u05E5file.txt", "after.txt"];

        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 4)));
        try
        {
            foreach (string name in names)
            {
                Assert.Equal(FatErrorCode.NoError, FatVolume.CreateFile("/" + name));
            }

            // '|' is invalid in both short and long FAT names.
            Assert.NotEqual(FatErrorCode.NoError, FatVolume.CreateFile("/bad|name.txt"));
        }
        finally
        {
            FatVolume.Unmount();
        }

        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(ReadOnly: true, CacheMegabytes: 4)));
        try
        {
            foreach (string name in names)
            {
                FatResult<FatFile> opened = FatVolume.OpenFile("/" + name);
                Assert.True(opened.IsSuccess, $"'{name}' missing after remount: {opened.Error}");
                opened.Value!.Close();
            }

            Assert.False(FatVolume.OpenFile("/bad|name.txt").IsSuccess);
        }
        finally
        {
            FatVolume.Unmount();
        }
    }

    [Fact]
    public void OpenFileStaysProtectedAfterItsParentWouldHaveBeenEvictedFromDirectoryCache()
    {
        using var device = new MemoryBlockDevice(70000, "pin-fat32");
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "PIN", new FatFormatSettings(FatFormatType.Fat32, 70000)));

        // A tiny directory cache makes eviction easy to trigger.
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 4, DirectoryCacheSize: 2)));
        try
        {
            Assert.Equal(FatErrorCode.NoError, FatVolume.CreateDirectory("/a"));
            FatResult<FatFile> created = FatVolume.CreateAndOpenFile("/a/open.bin");
            Assert.True(created.IsSuccess);
            FatFile openFile = created.Value!;
            try
            {
                // Visit enough other directories to push /a out of the directory cache if it weren't pinned.
                for (int i = 0; i < 16; i++)
                {
                    Assert.Equal(FatErrorCode.NoError, FatVolume.CreateDirectory($"/d{i}"));
                    FatResult<FatDirectory> d = FatVolume.OpenDirectory($"/d{i}");
                    Assert.True(d.IsSuccess);
                    d.Value!.Close();
                }

                // Previously a fresh /a instance didn't know about the open file, so the delete succeeded and freed
                // clusters still in use.
                Assert.Equal(FatErrorCode.IsOpen, FatVolume.DeleteFile("/a/open.bin"));

                // Reopening must yield the same instance, not a second independent FatFile.
                FatResult<FatFile> reopened = FatVolume.OpenFile("/a/open.bin");
                Assert.True(reopened.IsSuccess);
                Assert.Same(openFile, reopened.Value);
                reopened.Value!.Close();
            }
            finally
            {
                openFile.Close();
            }

            Assert.Equal(FatErrorCode.NoError, FatVolume.DeleteFile("/a/open.bin"));
            Assert.Equal(FatErrorCode.NoError, FatVolume.DeleteDirectory("/a"));
        }
        finally
        {
            FatVolume.Unmount();
        }
    }
}

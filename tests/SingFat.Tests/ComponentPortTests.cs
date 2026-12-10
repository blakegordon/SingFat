// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/ComponentTest.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using System.Globalization;
using SingFat.Device;
using SingFat.Directories;
using SingFat.Files;
using SingFat.Volume;
using SingFat.Directories.Models;
using SingFat.Files.Models;
using SingFat.Volume.Models;

namespace SingFat.Tests;

/// <summary>
/// Port of Singularity's <c>ComponentTest.sg</c> integration tests.
/// </summary>
public sealed class ComponentPortTests : IDisposable
{
    public void Dispose()
    {
        if (FatVolume.IsMounted)
        {
            FatVolume.Unmount();
        }
    }

    [Fact]
    public void CreateSequentialAndSparseFilesMatchExpectedBytes()
    {
        using var device = new MemoryBlockDevice(16384, "component-files");
        Assert.Equal(FatContractErrorCode.NoError, FatFormatter.Format(device, "COMPTEST"));
        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device));

        FatDirectory root = FatVolume.OpenRootDirectory();
        CreateAndVerifySequentialFile(root, "testfile.txt");
        CreateAndVerifySparseFile(root, "testfile2.txt");

        FatVolume.Unmount();
    }

    [Fact]
    public void CreateAndDeleteManyLongSubdirectoriesAndCompareEnumerators()
    {
        using var device = new MemoryBlockDevice(70000, "component-dirs");
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "DIRTEST", new FatFormatSettings(FatFormatType.Fat32, 70000, 512)));
        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device));

        FatDirectory root = FatVolume.OpenRootDirectory();
        const int Count = 250;

        for (int i = 1; i <= Count; i++)
        {
            string name = string.Create(CultureInfo.InvariantCulture, $"The cat sat on the mat is long {i:D4}");
            Assert.Equal(FatErrorCode.NoError, root.CreateDirectory(name));
        }

        List<FatEnumerationRecord> enum1 = CollectAll(root.Enumerate);
        List<FatEnumerationRecord> enum2 = CollectAll(root.Enumerate2);
        Assert.Equal(Count, enum1.Count);
        Assert.Equal(enum1, enum2);

        foreach (FatEnumerationRecord entry in enum2)
        {
            Assert.True(root.Exists(entry.Path));
        }

        for (int i = 1; i <= Count; i++)
        {
            string name = string.Create(CultureInfo.InvariantCulture, $"The cat sat on the mat is long {i:D4}");
            Assert.Equal(FatErrorCode.NoError, root.DeleteDirectory(name));
        }

        Assert.Empty(CollectAll(root.Enumerate));
        Assert.Empty(CollectAll(root.Enumerate2));
        Assert.True(root.IsEmpty);

        FatVolume.Unmount();
    }

    [Fact]
    public void CreateAndDestroyRecursiveDirectoryTree()
    {
        using var device = new MemoryBlockDevice(16384, "component-tree");
        Assert.Equal(FatContractErrorCode.NoError, FatFormatter.Format(device, "TREETEST"));
        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device));

        FatDirectory root = FatVolume.OpenRootDirectory();
        CreateTree(root, fanout: 4, depth: 3);
        DeleteTree(root, fanout: 4, depth: 3);
        Assert.True(root.IsEmpty);

        FatVolume.Unmount();
    }

    private delegate FatEnumerationRecord[] EnumerateDelegate(uint whence, out uint nextWhence);

    private static List<FatEnumerationRecord> CollectAll(EnumerateDelegate enumerateDelegate)
    {
        List<FatEnumerationRecord> all = [];
        for (uint whence = 0; whence != FatDirectory.FinalWhence;)
        {
            FatEnumerationRecord[] chunk = enumerateDelegate(whence, out uint nextWhence);
            all.AddRange(chunk);
            whence = nextWhence;
        }

        return all;
    }

    private static void CreateAndVerifySequentialFile(FatDirectory directory, string filename)
    {
        FatResult<FatFile> created = directory.CreateAndOpenFile(filename);
        Assert.True(created.IsSuccess);
        FatFile file = created.Value!;

        const int Sections = 1000;
        byte[] buffer = new byte[32];
        for (int i = 0; i < Sections; i++)
        {
            byte b = (byte)('a' + (i % 26));
            Array.Fill(buffer, b);
            buffer[^2] = (byte)'\r';
            buffer[^1] = (byte)'\n';

            FatIoResult write = file.Write(buffer, 0, i * buffer.Length, buffer.Length);
            Assert.True(write.IsSuccess);
            Assert.Equal(buffer.Length, write.BytesTransferred);
        }

        file.Close();

        FatResult<FatFile> reopened = directory.OpenFile(filename);
        Assert.True(reopened.IsSuccess);
        try
        {
            byte[] all = new byte[Sections * buffer.Length];
            FatIoResult read = reopened.Value!.Read(all, 0, 0, all.Length);
            Assert.True(read.IsSuccess);
            Assert.Equal(all.Length, read.BytesTransferred);

            for (int i = 0; i < Sections; i++)
            {
                byte expected = (byte)('a' + (i % 26));
                int offset = i * buffer.Length;
                for (int j = 0; j < buffer.Length - 2; j++)
                {
                    Assert.Equal(expected, all[offset + j]);
                }

                Assert.Equal((byte)'\r', all[offset + buffer.Length - 2]);
                Assert.Equal((byte)'\n', all[offset + buffer.Length - 1]);
            }
        }
        finally
        {
            reopened.Value!.Close();
        }
    }

    private static void CreateAndVerifySparseFile(FatDirectory directory, string filename)
    {
        FatResult<FatFile> created = directory.CreateAndOpenFile(filename);
        Assert.True(created.IsSuccess);
        FatFile file = created.Value!;

        const int Sections = 500;
        byte[] buffer = new byte[32];
        for (int i = 0; i < Sections; i++)
        {
            byte b = (byte)('a' + (i % 26));
            Array.Fill(buffer, b);
            buffer[^2] = (byte)'\r';
            buffer[^1] = (byte)'\n';

            FatIoResult write = file.Write(buffer, 0, 2 * i * buffer.Length, buffer.Length);
            Assert.True(write.IsSuccess);
            Assert.Equal(buffer.Length, write.BytesTransferred);
        }

        file.Close();

        FatResult<FatFile> reopened = directory.OpenFile(filename);
        Assert.True(reopened.IsSuccess);
        try
        {
            long expectedLength = (((2 * (Sections - 1)) + 1) * buffer.Length);
            Assert.Equal(expectedLength, reopened.Value!.Length);

            byte[] all = new byte[expectedLength];
            FatIoResult read = reopened.Value!.Read(all, 0, 0, all.Length);
            Assert.True(read.IsSuccess);
            Assert.Equal(all.Length, read.BytesTransferred);

            for (int i = 0; i < Sections; i++)
            {
                byte expected = (byte)('a' + (i % 26));
                int dataOffset = 2 * i * buffer.Length;
                for (int j = 0; j < buffer.Length - 2; j++)
                {
                    Assert.Equal(expected, all[dataOffset + j]);
                }

                if (i < Sections - 1)
                {
                    int holeOffset = dataOffset + buffer.Length;
                    for (int j = 0; j < buffer.Length; j++)
                    {
                        Assert.Equal(0, all[holeOffset + j]);
                    }
                }
            }
        }
        finally
        {
            reopened.Value!.Close();
        }
    }

    private static string GetTreeNodeName(int count, int depth) =>
        string.Create(CultureInfo.InvariantCulture, $"d_{depth}_{count}");

    private static void CreateTree(FatDirectory treeRoot, int fanout, int depth)
    {
        if (depth <= 0)
        {
            return;
        }

        for (int i = 0; i < fanout; i++)
        {
            string nodeName = GetTreeNodeName(i, depth);
            Assert.Equal(FatErrorCode.NoError, treeRoot.CreateDirectory(nodeName));
            FatResult<FatDirectory> opened = treeRoot.OpenDirectory(nodeName);
            Assert.True(opened.IsSuccess);
            try
            {
                CreateTree(opened.Value!, fanout, depth - 1);
            }
            finally
            {
                opened.Value!.Close();
            }
        }
    }

    private static void DeleteTree(FatDirectory treeRoot, int fanout, int depth)
    {
        if (depth <= 0)
        {
            return;
        }

        for (int i = 0; i < fanout; i++)
        {
            string nodeName = GetTreeNodeName(i, depth);
            FatResult<FatDirectory> opened = treeRoot.OpenDirectory(nodeName);
            Assert.True(opened.IsSuccess);
            try
            {
                DeleteTree(opened.Value!, fanout, depth - 1);
            }
            finally
            {
                opened.Value!.Close();
            }

            Assert.Equal(FatErrorCode.NoError, treeRoot.DeleteDirectory(nodeName));
            Assert.Equal(FatErrorCode.NotFound, treeRoot.OpenDirectory(nodeName).Error);
        }
    }
}

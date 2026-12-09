using System.Runtime.Versioning;

namespace SingFat.Tests;

[SupportedOSPlatform("windows")]
public sealed class WindowsVolumeTests
{
    [Theory]
    [InlineData("e:", @"\\.\E:", @"E:\", 'E')]
    [InlineData("E:\\", @"\\.\E:", @"E:\", 'E')]
    [InlineData("e:/", @"\\.\E:", @"E:\", 'E')]
    [InlineData(@"\\.\f:", @"\\.\F:", @"F:\", 'F')]
    [InlineData(@"\\.\G:\", @"\\.\G:", @"G:\", 'G')]
    [InlineData("  z:  ", @"\\.\Z:", @"Z:\", 'Z')]
    public void TryNormalizeDriveVolumePathRecognizesValidDriveTargets(
        string input,
        string expectedDevicePath,
        string expectedRootPath,
        char expectedLetter)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        bool ok = WindowsVolumeBlockDevice.TryNormalizeDriveVolumePath(
            input,
            out string devicePath,
            out string rootPath,
            out char driveLetter);

        Assert.True(ok);
        Assert.Equal(expectedDevicePath, devicePath);
        Assert.Equal(expectedRootPath, rootPath);
        Assert.Equal(expectedLetter, driveLetter);
    }

    [Theory]
    [InlineData("")]
    [InlineData("demo.img")]
    [InlineData(@"E:\demo.img")]
    [InlineData(@"C:\Users\test\disk.img")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData("1:")]
    [InlineData("EE:")]
    public void TryNormalizeDriveVolumePathRejectsRegularFilesAndPhysicalDrives(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        bool ok = WindowsVolumeBlockDevice.TryNormalizeDriveVolumePath(
            input,
            out string devicePath,
            out string rootPath,
            out char driveLetter);

        Assert.False(ok);
        Assert.Equal(string.Empty, devicePath);
        Assert.Equal(string.Empty, rootPath);
        Assert.Equal('\0', driveLetter);
    }

    [Fact]
    public void SystemDriveIsAlwaysRefusedForInspectAndWriteOpen()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string systemDir = Environment.SystemDirectory;
        Assert.True(systemDir.Length >= 2 && systemDir[1] == ':');
        string systemDrive = systemDir[..2];

        InvalidOperationException inspectEx = Assert.Throws<InvalidOperationException>(
            () => WindowsVolumeBlockDevice.Inspect(systemDrive));
        Assert.Contains("system drive", inspectEx.Message, StringComparison.OrdinalIgnoreCase);

        InvalidOperationException openEx = Assert.Throws<InvalidOperationException>(
            () => WindowsVolumeBlockDevice.Open(systemDrive, readOnly: false));
        Assert.Contains("system drive", openEx.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void InvalidVolumePathThrowsArgumentException()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Throws<ArgumentException>(() => WindowsVolumeBlockDevice.Inspect("demo.img"));
        Assert.Throws<ArgumentException>(() => WindowsVolumeBlockDevice.Open(@"\\.\PhysicalDrive0", readOnly: true));
    }
}

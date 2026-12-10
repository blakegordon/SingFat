using System.Runtime.Versioning;
using SingFat.Device;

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

    [Theory]
    [InlineData(5, false)]   // ERROR_ACCESS_DENIED (real error; never unlock the volume for it)
    [InlineData(6, true)]    // ERROR_INVALID_HANDLE
    [InlineData(21, true)]   // ERROR_NOT_READY
    [InlineData(31, false)]  // ERROR_GEN_FAILURE (media error)
    [InlineData(995, false)] // ERROR_OPERATION_ABORTED
    [InlineData(1005, false)] // ERROR_UNRECOGNIZED_VOLUME
    [InlineData(1110, true)] // ERROR_MEDIA_CHANGED
    [InlineData(1112, true)] // ERROR_NO_MEDIA_IN_DRIVE
    [InlineData(1117, false)] // ERROR_IO_DEVICE (media error)
    [InlineData(1167, true)] // ERROR_DEVICE_NOT_CONNECTED
    [InlineData(0, false)]   // ERROR_SUCCESS / EOF
    [InlineData(34, false)]  // ERROR_WRONG_DISK
    [InlineData(87, false)]  // ERROR_INVALID_PARAMETER
    public void IsRecoverableHandleErrorClassifiesWin32Errors(int win32Error, bool expectedRecoverable)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(expectedRecoverable, WindowsVolumeBlockDevice.IsRecoverableHandleError(win32Error));
    }
}

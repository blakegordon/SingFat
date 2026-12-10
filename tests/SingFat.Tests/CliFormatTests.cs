using SingFat.Cli;

namespace SingFat.Tests;

public sealed class CliFormatTests : IDisposable
{
    private readonly string tempDir;

    public CliFormatTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"singfat-cliformat-{Guid.NewGuid():N}");
        _ = Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(tempDir))
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TooSmallImageIsRejectedUpFrontWithoutCreatingAFile()
    {
        string image = Path.Combine(tempDir, "tiny.img");

        (int exitCode, string stderr) = RunCapturingStderr("format", image, "--size-mb", "1");

        Assert.Equal(2, exitCode);
        Assert.Contains("minimum is 2,880 sectors", stderr, StringComparison.Ordinal);
        Assert.Contains("--size-mb 2", stderr, StringComparison.Ordinal);
        Assert.False(File.Exists(image));
    }

    [Fact]
    public void SmallestAllowedImageFormatsSuccessfully()
    {
        string image = Path.Combine(tempDir, "ok.img");

        (int exitCode, _) = RunCapturingStderr("format", image, "--size-mb", "2");

        Assert.Equal(0, exitCode);
        Assert.True(File.Exists(image));
    }

    [Fact]
    public void ExistingUndersizedFileGetsFriendlyErrorAndIsNotDeleted()
    {
        string image = Path.Combine(tempDir, "existing.img");
        File.WriteAllBytes(image, new byte[1024 * 1024]);

        (int exitCode, string stderr) = RunCapturingStderr("format", image);

        Assert.Equal(1, exitCode);
        Assert.Contains("too small", stderr, StringComparison.Ordinal);
        Assert.True(File.Exists(image));
    }

    [Fact]
    public void StatOfRootDirectoryShowsNoneInsteadOfYearOne()
    {
        string image = Path.Combine(tempDir, "root.img");
        Assert.Equal(0, RunCapturing("format", image, "--size-mb", "2").ExitCode);

        (int exitCode, string stdout, _) = RunCapturing("stat", image, "/");

        Assert.Equal(0, exitCode);
        Assert.Contains("Created:       (none)", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("0001-01-01", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void StatOfFileShowsRealTimestamps()
    {
        string image = Path.Combine(tempDir, "file.img");
        Assert.Equal(0, RunCapturing("format", image, "--size-mb", "2").ExitCode);
        Assert.Equal(0, RunCapturing("write", image, "/a.txt", "hello").ExitCode);

        (int exitCode, string stdout, _) = RunCapturing("stat", image, "/a.txt");

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("(none)", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("0001-01-01", stdout, StringComparison.Ordinal);
    }

    private static (int ExitCode, string Stderr) RunCapturingStderr(params string[] args)
    {
        (int exitCode, _, string stderr) = RunCapturing(args);
        return (exitCode, stderr);
    }

    private static (int ExitCode, string Stdout, string Stderr) RunCapturing(params string[] args)
    {
        TextWriter originalError = Console.Error;
        TextWriter originalOut = Console.Out;
        using var error = new StringWriter();
        using var output = new StringWriter();
        Console.SetError(error);
        Console.SetOut(output);
        try
        {
            int exitCode = Program.Main(args);
            return (exitCode, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetError(originalError);
            Console.SetOut(originalOut);
        }
    }
}

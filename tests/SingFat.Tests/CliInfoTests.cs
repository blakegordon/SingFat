using SingFat.Cli;

namespace SingFat.Tests;

public sealed class CliInfoTests : IDisposable
{
    private readonly string tempDir;

    public CliInfoTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"singfat-cliinfo-{Guid.NewGuid():N}");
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
    public void InfoReportsFreeSpaceThatShrinksAfterWritingAFile()
    {
        string image = Path.Combine(tempDir, "free.img");
        Assert.Equal(0, Run("format", image, "--size-mb", "2").ExitCode);

        long freeBefore = ParseFreeClusters(Run("info", image).Stdout);

        Assert.True(freeBefore > 0);
        Assert.Equal(0, Run("write", image, "/a.txt", new string('x', 5000)).ExitCode);

        string after = Run("info", image).Stdout;
        Assert.Contains("Free Space:", after, StringComparison.Ordinal);
        Assert.DoesNotContain("Read-Only", after, StringComparison.Ordinal);

        // 5000 bytes needs 5 clusters of 1024 bytes on a 2 MB FAT12 image.
        Assert.Equal(freeBefore - 5, ParseFreeClusters(after));
    }

    private static long ParseFreeClusters(string info)
    {
        foreach (string line in info.Split('\n'))
        {
            if (line.StartsWith("Free Clusters:", StringComparison.Ordinal))
            {
                return long.Parse(line["Free Clusters:".Length..].Trim().Replace(",", string.Empty, StringComparison.Ordinal), System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        throw new InvalidOperationException("Free Clusters line not found.");
    }

    private static (int ExitCode, string Stdout) Run(params string[] args)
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
            return (exitCode, output.ToString());
        }
        finally
        {
            Console.SetError(originalError);
            Console.SetOut(originalOut);
        }
    }
}

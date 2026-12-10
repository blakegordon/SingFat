// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/PathUtils.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

using SingFat.Directories;

namespace SingFat.Tests;

public sealed class PathUtilsTests
{
    [Theory]
    [InlineData("/", "/", null)]
    [InlineData("/abra/cadabra", "/abra", "cadabra")]
    [InlineData("/the///cat//sat/on//the/mat", "/the/cat/sat/on/the", "mat")]
    [InlineData("/a", "/", "a")]
    [InlineData("a//", null, "a")]
    [InlineData("a", null, "a")]
    [InlineData("////", "/", null)]
    [InlineData("////a", "/", "a")]
    [InlineData("////a/b///", "/a", "b")]
    public void SplitPathBottomUpMatchesSingularityBehavior(string input, string? expectedDir, string? expectedBase)
    {
        ArgumentNullException.ThrowIfNull(input);
        PathUtils.SplitPathBottomUp(input.ToCharArray(), out char[]? dirname, out char[]? basename);
        Assert.Equal(expectedDir, dirname is null ? null : new string(dirname));
        Assert.Equal(expectedBase, basename is null ? null : new string(basename));
    }

    [Theory]
    [InlineData("/abra/cadabra", "/", "abra/cadabra")]
    [InlineData("abra/cadabra", "abra", "cadabra")]
    [InlineData("/the///cat//sat/on//the/mat", "/", "the/cat/sat/on/the/mat")]
    [InlineData("the///cat//sat/on//the/mat", "the", "cat/sat/on/the/mat")]
    [InlineData("/a", "/", "a")]
    [InlineData("a", "a", null)]
    [InlineData("/", "/", null)]
    [InlineData("////", "/", null)]
    [InlineData("////a/b///", "/", "a/b")]
    public void SplitPathTopDownMatchesSingularityBehavior(string input, string expectedTop, string? expectedRemainder)
    {
        ArgumentNullException.ThrowIfNull(input);
        PathUtils.SplitPathTopDown(input.ToCharArray(), out char[] top, out char[]? remainder);
        Assert.Equal(expectedTop, new string(top));
        Assert.Equal(expectedRemainder, remainder is null ? null : new string(remainder));
    }
}

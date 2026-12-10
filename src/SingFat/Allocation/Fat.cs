// -----------------------------------------------------------------------------
// Derived from Microsoft Research Singularity RDK 2.0:
//   https://github.com/TeddyAlbina/Singularity-RDK/blob/master/base/Services/Fat/Fs/Fat.sg
// Original work: Copyright (c) Microsoft Corporation. All rights reserved.
// Modified and ported to .NET 11 / C# 15 (2026-12-09).
// Licensed under the Microsoft Research License Agreement (MSR-LA, Non-Commercial
// Academic Use Only); see LICENSE in the repository root for details.
// -----------------------------------------------------------------------------

namespace SingFat.Allocation;

/// <summary>
/// Port of Singularity's abstract FAT allocation table base class.
/// </summary>
internal abstract class Fat
{
    internal const int MaxAllocationLength = Bitmap.MaxAllocationLength;

    internal abstract bool AllocateChain(
        int hintClusterArea,
        int targetLength,
        out int allocStart,
        out int allocLength);

    internal abstract void FreeChain(int startCluster);

    internal abstract bool GrowChain(
        BlockIndex index,
        int requestedExtensionLength,
        out int actualExtensionLength);

    internal abstract void TruncateChain(BlockIndex index, int lengthInClusters);

    internal abstract void PopulateIndex(BlockIndex index, int firstCluster);

    internal abstract bool CleanShutdown { get; set; }

    internal abstract bool HardError { get; set; }

    internal abstract int TotalClusters { get; }

    internal abstract int FreeClusters { get; }

    internal abstract int EndOfChain { get; }

    internal abstract int BadCluster { get; }
}

namespace SingFat;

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

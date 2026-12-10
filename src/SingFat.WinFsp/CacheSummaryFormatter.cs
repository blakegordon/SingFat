using System.Globalization;
using System.Text;
using SingFat.Volume.Models;

namespace SingFat.WinFsp;

internal static class CacheSummaryFormatter
{
    private const int MaxDisplayedFiles = 20;

    internal static string Format(FatCacheSummary summary, bool detailed)
    {
        var sb = new StringBuilder(1024);
        string mode = summary.IsReadOnly ? "read-only" : "read-write";
        long usedSpace = Math.Max(0, summary.TotalSpaceBytes - summary.FreeSpaceBytes);

        _ = sb.AppendLine();
        _ = sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"=== SingFat Cache Summary ({summary.VolumeName} | {summary.Version} | {mode}) ==="));
        _ = sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Volume:     {FormatBytes(summary.TotalSpaceBytes)} total | {FormatBytes(usedSpace)} used | {FormatBytes(summary.FreeSpaceBytes)} free"));
        _ = sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Handles:    open={summary.OpenObjectCount} | DirCache={summary.DirectoryCacheCount}/{summary.DirectoryCacheCapacity} | FileCache={summary.FileCacheCount}/{summary.FileCacheCapacity} | WriteQueue={summary.WriteQueueCount}/{summary.WriteQueueCapacity}"));

        FatVolumeStatistics st = summary.Statistics;
        long bytesRead = st.SectorsRead * 512L;
        long bytesWritten = st.SectorsWritten * 512L;
        string avgRead = st.ReadOperations > 0 ? FormatBytes(bytesRead / st.ReadOperations) : "0 B";
        string avgWrite = st.WriteOperations > 0 ? FormatBytes(bytesWritten / st.WriteOperations) : "0 B";

        _ = sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Disk I/O:   reads={st.ReadOperations:N0} ({FormatBytes(bytesRead)}, avg {avgRead}/op) | writes={st.WriteOperations:N0} ({FormatBytes(bytesWritten)}, avg {avgWrite}/op)"));
        _ = sb.AppendLine();
        _ = sb.AppendLine("Block Caches:");
        AppendBlockCache(sb, summary.SectorCache);
        AppendBlockCache(sb, summary.ClusterCache);

        if (detailed)
        {
            AppendDetailedSections(sb, summary);
        }

        _ = sb.AppendLine("============================================================");
        return sb.ToString();
    }

    private static void AppendBlockCache(StringBuilder sb, BlockCacheSnapshot cache)
    {
        double fillPct = cache.TotalSlots > 0 ? 100.0 * cache.OccupiedSlots / cache.TotalSlots : 0.0;
        long lookups = cache.Statistics.Hits + cache.Statistics.Misses + cache.Statistics.Evictions;
        double hitPct = lookups > 0 ? 100.0 * cache.Statistics.Hits / lookups : 0.0;

        string stateBreakdown = string.Create(
            CultureInfo.InvariantCulture,
            $"{cache.CleanSlots} clean, {cache.DirtySlots} dirty");

        if (cache.CleanBorrowedSlots > 0 || cache.DirtyBorrowedSlots > 0 || cache.ReadPendingSlots > 0 || cache.WritePendingSlots > 0)
        {
            stateBreakdown = string.Create(
                CultureInfo.InvariantCulture,
                $"{stateBreakdown}, {cache.CleanBorrowedSlots + cache.DirtyBorrowedSlots} borrowed, {cache.ReadPendingSlots} reading, {cache.WritePendingSlots} writing");
        }

        _ = sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  {cache.CacheName,-8} {FormatBytes(cache.OccupiedBytes),9} / {FormatBytes(cache.CapacityBytes)} ({fillPct:F1}% full, {cache.OccupiedSlots:N0}/{cache.TotalSlots:N0} slots [{cache.Stride}x{cache.Associativity}x{cache.BytesPerBlock}B]: {stateBreakdown})"));
        _ = sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"           hits={cache.Statistics.Hits:N0}, misses={cache.Statistics.Misses:N0}, evictions={cache.Statistics.Evictions:N0} (hit rate {hitPct:F1}%), dirty={FormatBytes(cache.DirtyBytes)}, blocked(node={cache.Statistics.NodeBlocked}, line={cache.Statistics.CacheLineBlocked})"));
    }

    private static void AppendDetailedSections(StringBuilder sb, FatCacheSummary summary)
    {
        _ = sb.AppendLine();
        _ = sb.AppendLine("Sector Cache Regions:");
        if (summary.SectorRegions.Count == 0)
        {
            _ = sb.AppendLine("  (empty)");
        }
        else
        {
            foreach (CachedRegionSummary region in summary.SectorRegions)
            {
                _ = sb.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  {region.Name,-18} {FormatBytes(region.CachedBytes),9} ({region.CachedBlocks:N0} sectors, {region.DirtyBlocks:N0} dirty)"));
            }
        }

        _ = sb.AppendLine();
        _ = sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Cluster Cache by Known File/Directory ({summary.CachedFiles.Count} entries, showing top {Math.Min(summary.CachedFiles.Count, MaxDisplayedFiles)}):"));

        if (summary.CachedFiles.Count == 0 && summary.UnmappedClusters == 0)
        {
            _ = sb.AppendLine("  (empty)");
        }
        else
        {
            int shown = Math.Min(summary.CachedFiles.Count, MaxDisplayedFiles);
            for (int i = 0; i < shown; i++)
            {
                CachedFileSummary item = summary.CachedFiles[i];
                double pct = item.TotalClusters > 0 ? 100.0 * item.CachedClusters / item.TotalClusters : 0.0;
                string tag = (item.IsDirectory, item.IsOpen) switch
                {
                    (true, true) => "dir, open",
                    (true, false) => "dir, cached",
                    (false, true) => "open",
                    (false, false) => "cached",
                };

                string dirtySuffix = item.DirtyBytes > 0
                    ? string.Create(CultureInfo.InvariantCulture, $", {FormatBytes(item.DirtyBytes)} dirty")
                    : string.Empty;

                _ = sb.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  {TruncatePath(item.Path, 40),-40} {FormatBytes(item.CachedBytes),9} / {FormatBytes(item.FileSizeBytes),-9} ({pct,5:F1}%{dirtySuffix}) [{tag}]"));
            }

            if (summary.CachedFiles.Count > shown)
            {
                _ = sb.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  ... and {summary.CachedFiles.Count - shown} more known file(s)/directory(ies)"));
            }

            if (summary.UnmappedClusters > 0)
            {
                long unmappedBytes = (long)summary.UnmappedClusters * summary.ClusterCache.BytesPerBlock;
                _ = sb.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  {"(closed/evicted-handle clusters)",-40} {FormatBytes(unmappedBytes),9} ({summary.UnmappedClusters:N0} clusters)"));
            }
        }

        _ = sb.AppendLine();
        _ = sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Cluster Cache Contiguous Runs ({summary.TotalClusterRuns:N0} total, showing largest {summary.TopClusterRuns.Count}):"));

        if (summary.TopClusterRuns.Count == 0)
        {
            _ = sb.AppendLine("  (empty)");
        }
        else
        {
            foreach (CachedBlockRun run in summary.TopClusterRuns)
            {
                uint endBlock = run.StartBlockId + (uint)run.BlockCount - 1u;
                _ = sb.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  clusters {run.StartBlockId,7}..{endBlock,-7} ({run.BlockCount,6:N0} clusters, {FormatBytes(run.TotalBytes),9}, {run.DirtyBlockCount} dirty)"));
            }
        }
    }

    private static string TruncatePath(string path, int maxLength) =>
        path.Length <= maxLength ? path : "..." + path[^(maxLength - 3)..];

    private static string FormatBytes(long bytes) =>
        bytes switch
        {
            >= 1024L * 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GiB"),
            >= 1024L * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):F1} MiB"),
            >= 1024L => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:F1} KiB"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{bytes} B"),
        };
}

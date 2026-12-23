namespace DeDuple.Models;

public sealed class ScanResult
{
    public required IReadOnlyList<DuplicateGroup> Groups { get; init; }

    public int TotalImagesScanned { get; init; }

    public int SkippedOrErrorCount { get; init; }

    public TimeSpan Elapsed { get; init; }

    public int TotalDuplicateFiles => Groups.Sum(g => g.Files.Count);

    public long TotalReclaimableBytes => Groups.Sum(g => g.ReclaimableSize);
}

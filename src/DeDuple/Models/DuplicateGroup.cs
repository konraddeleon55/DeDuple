namespace DeDuple.Models;

public sealed class DuplicateGroup
{
    public int GroupNumber { get; init; }

    public ScanMode MatchMode { get; init; }

    public double SimilarityPercent { get; init; }

    public required IReadOnlyList<ImageFileInfo> Files { get; init; }

    public long TotalSize { get; init; }

    public long ReclaimableSize { get; init; }
}

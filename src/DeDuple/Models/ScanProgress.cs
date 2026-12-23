namespace DeDuple.Models;

public sealed class ScanProgress
{
    public required string Phase { get; init; }

    public int ProcessedCount { get; init; }

    public int TotalCount { get; init; }

    public bool IsIndeterminate { get; init; }

    public string? CurrentFile { get; init; }

    public int ImagesEnumerated { get; init; }

    public int GroupsFound { get; init; }

    public int SkippedCount { get; init; }
}

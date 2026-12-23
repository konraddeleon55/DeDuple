namespace DeDuple.Models;

public enum ScanStreamEventKind
{
    Progress,
    GroupUpdated,
    Completed
}

public sealed class DuplicateGroupUpdate
{
    public required string GroupKey { get; init; }

    public ScanMode MatchMode { get; init; }

    public double SimilarityPercent { get; init; }

    public required IReadOnlyList<ImageFileInfo> Files { get; init; }

    public IReadOnlyList<string> MergedFromGroupKeys { get; init; } = [];
}

public sealed class ScanStreamEvent
{
    public ScanStreamEventKind Kind { get; init; }

    public ScanProgress? Progress { get; init; }

    public DuplicateGroupUpdate? GroupUpdate { get; init; }

    public ScanResult? Result { get; init; }

    public static ScanStreamEvent FromProgress(ScanProgress progress) =>
        new()
        {
            Kind = ScanStreamEventKind.Progress,
            Progress = progress
        };

    public static ScanStreamEvent FromGroupUpdate(DuplicateGroupUpdate update) =>
        new()
        {
            Kind = ScanStreamEventKind.GroupUpdated,
            GroupUpdate = update
        };

    public static ScanStreamEvent FromCompleted(ScanResult result) =>
        new()
        {
            Kind = ScanStreamEventKind.Completed,
            Result = result
        };
}

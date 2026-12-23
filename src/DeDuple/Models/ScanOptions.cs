using DeDuple.Services;

namespace DeDuple.Models;

public sealed class ScanOptions
{
    public required IReadOnlyList<string> Folders { get; init; }

    public bool IncludeSubfolders { get; init; } = true;

    public ScanMode Mode { get; init; } = ScanMode.ExactHash;

    public int MaxHammingDistance { get; init; } = 6;

    public IReadOnlySet<string> Extensions { get; init; } = ImageFileEnumerator.SupportedExtensions;
}

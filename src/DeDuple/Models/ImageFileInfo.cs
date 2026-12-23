namespace DeDuple.Models;

public sealed class ImageFileInfo
{
    public required string FullPath { get; init; }

    public required string FileName { get; init; }

    public required string DirectoryPath { get; init; }

    public long FileSize { get; init; }

    public DateTime CreationTime { get; init; }

    public DateTime LastWriteTime { get; init; }

    public int PixelWidth { get; set; }

    public int PixelHeight { get; set; }

    public string? Sha256Hash { get; set; }

    public ulong? PerceptualHash { get; set; }

    public byte MeanLuma { get; set; }

    public double SimilarityPercent { get; set; } = 100.0;

    public string ResolutionDisplay => PixelWidth > 0 && PixelHeight > 0
        ? $"{PixelWidth} × {PixelHeight}"
        : "—";
}

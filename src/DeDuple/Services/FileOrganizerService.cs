using System.IO;
using DeDuple.Models;

namespace DeDuple.Services;

public sealed record OrganizePlanItem(string SourcePath, bool IsOriginal, long FileSize);

public sealed record OrganizeResult(
    string OriginalsDirectory,
    string ForDeletionDirectory,
    int OriginalsMoved,
    int ForDeletionMoved,
    int SkippedAlreadyInPlace,
    long ForDeletionBytes,
    List<(string Path, string Error)> Failures);

public static class FileOrganizerService
{
    public const string OriginalsFolderName = "Originals";
    public const string ForDeletionFolderName = "For deletion";

    public static ImageFileInfo PickOriginal(IEnumerable<ImageFileInfo> files)
    {
        ArgumentNullException.ThrowIfNull(files);

        return files
            .OrderByDescending(f => (long)f.PixelWidth * f.PixelHeight)
            .ThenByDescending(f => f.FileSize)
            .ThenBy(f => f.LastWriteTime)
            .ThenBy(f => f.CreationTime)
            .ThenBy(f => f.FullPath.Length)
            .ThenBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    public static string GetUniqueDestinationPath(string destinationDirectory, string fileName)
    {
        var candidate = Path.Combine(destinationDirectory, fileName);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);

        for (var suffix = 2; ; suffix++)
        {
            candidate = Path.Combine(destinationDirectory, $"{stem} ({suffix}){ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    public static Task<OrganizeResult> OrganizeAsync(
        string destinationBaseFolder,
        IReadOnlyList<OrganizePlanItem> plan,
        IProgress<(int Done, int Total, string CurrentFile)>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationBaseFolder);
        ArgumentNullException.ThrowIfNull(plan);

        return Task.Run(() =>
        {
            var normalizedBase = Path.GetFullPath(destinationBaseFolder);
            var originalsDir = Path.Combine(normalizedBase, OriginalsFolderName);
            var forDeletionDir = Path.Combine(normalizedBase, ForDeletionFolderName);

            var hasOriginals = plan.Any(p => p.IsOriginal);
            var hasForDeletion = plan.Any(p => !p.IsOriginal);

            if (hasOriginals)
            {
                Directory.CreateDirectory(originalsDir);
            }

            if (hasForDeletion)
            {
                Directory.CreateDirectory(forDeletionDir);
            }

            var originalsMoved = 0;
            var forDeletionMoved = 0;
            var skippedAlreadyInPlace = 0;
            long forDeletionBytes = 0;
            var failures = new List<(string Path, string Error)>();

            var normalizedOriginalsDir = NormalizeDirectoryPath(originalsDir);
            var normalizedForDeletionDir = NormalizeDirectoryPath(forDeletionDir);

            for (var i = 0; i < plan.Count; i++)
            {
                ct.ThrowIfCancellationRequested();

                var item = plan[i];
                var fileName = Path.GetFileName(item.SourcePath);

                try
                {
                    if (!File.Exists(item.SourcePath))
                    {
                        failures.Add((item.SourcePath, "File not found."));
                        continue;
                    }

                    var targetDir = item.IsOriginal ? originalsDir : forDeletionDir;
                    var normalizedTargetDir = item.IsOriginal ? normalizedOriginalsDir : normalizedForDeletionDir;
                    var sourceDir = Path.GetDirectoryName(Path.GetFullPath(item.SourcePath));

                    if (!string.IsNullOrEmpty(sourceDir)
                        && string.Equals(NormalizeDirectoryPath(sourceDir), normalizedTargetDir, StringComparison.OrdinalIgnoreCase))
                    {
                        skippedAlreadyInPlace++;
                        continue;
                    }

                    var destPath = GetUniqueDestinationPath(targetDir, fileName);
                    File.Move(item.SourcePath, destPath);

                    if (item.IsOriginal)
                    {
                        originalsMoved++;
                    }
                    else
                    {
                        forDeletionMoved++;
                        forDeletionBytes += item.FileSize;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failures.Add((item.SourcePath, ex.Message));
                }
                finally
                {
                    progress?.Report((i + 1, plan.Count, fileName));
                }
            }

            return new OrganizeResult(
                OriginalsDirectory: originalsDir,
                ForDeletionDirectory: forDeletionDir,
                OriginalsMoved: originalsMoved,
                ForDeletionMoved: forDeletionMoved,
                SkippedAlreadyInPlace: skippedAlreadyInPlace,
                ForDeletionBytes: forDeletionBytes,
                Failures: failures);
        }, ct);
    }

    private static string NormalizeDirectoryPath(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (full.Length == 2 && full[1] == ':')
        {
            full += Path.DirectorySeparatorChar;
        }

        return full;
    }
}

using System.IO;
using DeDuple.Models;

namespace DeDuple.Services;

public static class ImageFileEnumerator
{
    public static readonly IReadOnlySet<string> SupportedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg",
        ".jpeg",
        ".png",
        ".bmp",
        ".gif",
        ".tif",
        ".tiff",
        ".webp",
        ".ico",
        ".jfif",
        ".wdp",
        ".hdp",
        ".jxr"
    };

    public static (List<ImageFileInfo> Files, int ErrorCount) EnumerateImages(
        ScanOptions options,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        var files = new List<ImageFileInfo>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var errorCount = 0;

        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = options.IncludeSubfolders,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false
        };

        foreach (var rawFolder in options.Folders)
        {
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(rawFolder))
            {
                continue;
            }

            string folder;
            try
            {
                folder = Path.GetFullPath(rawFolder);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                errorCount++;
                continue;
            }

            if (!Directory.Exists(folder))
            {
                continue;
            }

            IEnumerable<string> paths;
            try
            {
                paths = Directory.EnumerateFiles(folder, "*", enumerationOptions);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errorCount++;
                continue;
            }

            foreach (var rawPath in paths)
            {
                ct.ThrowIfCancellationRequested();

                var extension = Path.GetExtension(rawPath);
                if (string.IsNullOrEmpty(extension) || !options.Extensions.Contains(extension))
                {
                    continue;
                }

                string fullPath;
                try
                {
                    fullPath = Path.GetFullPath(rawPath);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    errorCount++;
                    continue;
                }

                if (!seenPaths.Add(fullPath))
                {
                    continue;
                }

                try
                {
                    var info = new FileInfo(fullPath);
                    if (!info.Exists || info.Length <= 0)
                    {
                        continue;
                    }

                    files.Add(new ImageFileInfo
                    {
                        FullPath = info.FullName,
                        FileName = info.Name,
                        DirectoryPath = info.DirectoryName ?? string.Empty,
                        FileSize = info.Length,
                        CreationTime = info.CreationTime,
                        LastWriteTime = info.LastWriteTime
                    });

                    if (files.Count % 50 == 0)
                    {
                        progress?.Report(new ScanProgress
                        {
                            Phase = "Enumerating folders",
                            ProcessedCount = files.Count,
                            TotalCount = 0,
                            IsIndeterminate = true,
                            CurrentFile = info.Name
                        });
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errorCount++;
                }
            }
        }

        progress?.Report(new ScanProgress
        {
            Phase = "Enumerating folders",
            ProcessedCount = files.Count,
            TotalCount = files.Count,
            IsIndeterminate = false,
            CurrentFile = null
        });

        return (files, errorCount);
    }
}

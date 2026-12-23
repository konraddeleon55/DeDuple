using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using DeDuple.Models;

namespace DeDuple.Services;

public sealed class DuplicateScanner
{
    public async Task<ScanResult> ScanAsync(
        ScanOptions options,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var stopwatch = Stopwatch.StartNew();

        var (files, errorCount) = await Task.Run(
            () => ImageFileEnumerator.EnumerateImages(options, progress, ct),
            ct).ConfigureAwait(false);

        if (files.Count < 2)
        {
            stopwatch.Stop();
            return new ScanResult
            {
                Groups = [],
                TotalImagesScanned = files.Count,
                SkippedOrErrorCount = errorCount,
                Elapsed = stopwatch.Elapsed
            };
        }

        List<DuplicateGroup> groups;
        int additionalErrors;

        if (options.Mode == ScanMode.ExactHash)
        {
            (groups, additionalErrors) = await ScanExactAsync(files, progress, ct).ConfigureAwait(false);
        }
        else
        {
            (groups, additionalErrors) = await ScanVisuallySimilarAsync(
                files,
                Math.Clamp(options.MaxHammingDistance, 0, 16),
                progress,
                ct).ConfigureAwait(false);
        }

        errorCount += additionalErrors;
        stopwatch.Stop();

        progress?.Report(new ScanProgress
        {
            Phase = "Complete",
            ProcessedCount = files.Count,
            TotalCount = files.Count,
            IsIndeterminate = false,
            CurrentFile = null
        });

        return new ScanResult
        {
            Groups = groups,
            TotalImagesScanned = files.Count,
            SkippedOrErrorCount = errorCount,
            Elapsed = stopwatch.Elapsed
        };
    }

    private static async Task<(List<DuplicateGroup> Groups, int ErrorCount)> ScanExactAsync(
        List<ImageFileInfo> files,
        IProgress<ScanProgress>? progress,
        CancellationToken ct)
    {
        var errorCount = 0;
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
            CancellationToken = ct
        };

        // Stage 1: Group by file size
        var sizeCandidates = files
            .GroupBy(f => f.FileSize)
            .Where(g => g.Count() >= 2)
            .SelectMany(g => g)
            .ToList();

        if (sizeCandidates.Count < 2)
        {
            return ([], 0);
        }

        // Stage 2: Partial hash on first/last 64 KB
        var partialHashes = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var partialProcessed = 0;

        await Parallel.ForEachAsync(sizeCandidates, parallelOptions, async (file, token) =>
        {
            try
            {
                var hash = await FileHasher.ComputePartialHashAsync(file.FullPath, file.FileSize, token)
                    .ConfigureAwait(false);
                partialHashes[file.FullPath] = hash;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Interlocked.Increment(ref errorCount);
            }
            finally
            {
                var done = Interlocked.Increment(ref partialProcessed);
                if (done == 1 || done % 10 == 0 || done == sizeCandidates.Count)
                {
                    progress?.Report(new ScanProgress
                    {
                        Phase = "Quick hashing",
                        ProcessedCount = done,
                        TotalCount = sizeCandidates.Count,
                        IsIndeterminate = false,
                        CurrentFile = file.FileName
                    });
                }
            }
        }).ConfigureAwait(false);

        var partialCandidates = sizeCandidates
            .Where(f => partialHashes.ContainsKey(f.FullPath))
            .GroupBy(f => (f.FileSize, Partial: partialHashes[f.FullPath]))
            .Where(g => g.Count() >= 2)
            .SelectMany(g => g)
            .ToList();

        if (partialCandidates.Count < 2)
        {
            return ([], errorCount);
        }

        // Stage 3: Full SHA-256 hash
        var fullProcessed = 0;
        var fullMatchedFiles = new ConcurrentBag<ImageFileInfo>();

        await Parallel.ForEachAsync(partialCandidates, parallelOptions, async (file, token) =>
        {
            try
            {
                var hash = await FileHasher.ComputeFullHashAsync(file.FullPath, token)
                    .ConfigureAwait(false);
                file.Sha256Hash = hash;
                file.SimilarityPercent = 100.0;
                fullMatchedFiles.Add(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Interlocked.Increment(ref errorCount);
            }
            finally
            {
                var done = Interlocked.Increment(ref fullProcessed);
                if (done == 1 || done % 5 == 0 || done == partialCandidates.Count)
                {
                    progress?.Report(new ScanProgress
                    {
                        Phase = "Hashing images",
                        ProcessedCount = done,
                        TotalCount = partialCandidates.Count,
                        IsIndeterminate = false,
                        CurrentFile = file.FileName
                    });
                }
            }
        }).ConfigureAwait(false);

        var rawGroups = fullMatchedFiles
            .Where(f => f.Sha256Hash is not null)
            .GroupBy(f => f.Sha256Hash!, StringComparer.Ordinal)
            .Where(g => g.Count() >= 2)
            .Select(g => g
                .OrderBy(f => f.LastWriteTime)
                .ThenBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase)
                .ToList())
            .ToList();

        // Read dimensions only for surviving duplicate files
        var duplicateFiles = rawGroups.SelectMany(g => g).ToList();
        await Parallel.ForEachAsync(duplicateFiles, parallelOptions, (file, _) =>
        {
            var (width, height) = PerceptualHasher.ReadDimensions(file.FullPath);
            file.PixelWidth = width;
            file.PixelHeight = height;
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        progress?.Report(new ScanProgress
        {
            Phase = "Grouping results",
            ProcessedCount = duplicateFiles.Count,
            TotalCount = duplicateFiles.Count,
            IsIndeterminate = false,
            CurrentFile = null
        });

        var sortedGroups = rawGroups
            .Select(groupFiles =>
            {
                var totalSize = groupFiles.Sum(f => f.FileSize);
                var reclaimable = totalSize - groupFiles.Max(f => f.FileSize);
                return (Files: groupFiles, TotalSize: totalSize, Reclaimable: reclaimable);
            })
            .OrderByDescending(x => x.Reclaimable)
            .ThenByDescending(x => x.Files.Count)
            .Select((x, index) => new DuplicateGroup
            {
                GroupNumber = index + 1,
                MatchMode = ScanMode.ExactHash,
                SimilarityPercent = 100.0,
                Files = x.Files,
                TotalSize = x.TotalSize,
                ReclaimableSize = x.Reclaimable
            })
            .ToList();

        return (sortedGroups, errorCount);
    }

    private static async Task<(List<DuplicateGroup> Groups, int ErrorCount)> ScanVisuallySimilarAsync(
        List<ImageFileInfo> files,
        int maxHammingDistance,
        IProgress<ScanProgress>? progress,
        CancellationToken ct)
    {
        var errorCount = 0;
        var signatures = new ConcurrentBag<(ImageFileInfo File, ImageVisualSignature Sig)>();
        var processed = 0;

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
            CancellationToken = ct
        };

        await Parallel.ForEachAsync(files, parallelOptions, (file, token) =>
        {
            token.ThrowIfCancellationRequested();

            try
            {
                var sig = PerceptualHasher.ComputeSignature(file.FullPath);
                file.PerceptualHash = sig.DHash;
                file.MeanLuma = sig.MeanLuma;
                file.PixelWidth = sig.Width;
                file.PixelHeight = sig.Height;
                signatures.Add((file, sig));
            }
            catch
            {
                Interlocked.Increment(ref errorCount);
            }
            finally
            {
                var done = Interlocked.Increment(ref processed);
                if (done == 1 || done % 10 == 0 || done == files.Count)
                {
                    progress?.Report(new ScanProgress
                    {
                        Phase = "Analyzing visual similarity",
                        ProcessedCount = done,
                        TotalCount = files.Count,
                        IsIndeterminate = false,
                        CurrentFile = file.FileName
                    });
                }
            }

            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        var items = signatures.ToArray();
        var count = items.Length;
        if (count < 2)
        {
            return ([], errorCount);
        }

        progress?.Report(new ScanProgress
        {
            Phase = "Grouping results",
            ProcessedCount = 0,
            TotalCount = count,
            IsIndeterminate = true,
            CurrentFile = null
        });

        var hashes = new ulong[count];
        var lumas = new byte[count];
        var aspectRatios = new double[count];

        for (var i = 0; i < count; i++)
        {
            var sig = items[i].Sig;
            hashes[i] = sig.DHash;
            lumas[i] = sig.MeanLuma;
            aspectRatios[i] = sig.Height > 0 ? (double)sig.Width / sig.Height : 0.0;
        }

        var parent = new int[count];
        var rank = new int[count];
        for (var i = 0; i < count; i++)
        {
            parent[i] = i;
        }

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        void Union(int a, int b)
        {
            var rootA = Find(a);
            var rootB = Find(b);
            if (rootA == rootB)
            {
                return;
            }

            if (rank[rootA] < rank[rootB])
            {
                parent[rootA] = rootB;
            }
            else if (rank[rootA] > rank[rootB])
            {
                parent[rootB] = rootA;
            }
            else
            {
                parent[rootB] = rootA;
                rank[rootA]++;
            }
        }

        for (var i = 0; i < count; i++)
        {
            if (i % 64 == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            var hI = hashes[i];
            var lI = lumas[i];
            var arI = aspectRatios[i];
            if (arI <= 0.0)
            {
                continue;
            }

            for (var j = i + 1; j < count; j++)
            {
                var distance = BitOperations.PopCount(hI ^ hashes[j]);
                if (distance > maxHammingDistance)
                {
                    continue;
                }

                if (Math.Abs(lI - lumas[j]) > 40)
                {
                    continue;
                }

                var arJ = aspectRatios[j];
                if (arJ <= 0.0)
                {
                    continue;
                }

                var ratio = arI > arJ ? arI / arJ : arJ / arI;
                if (ratio <= 1.25)
                {
                    Union(i, j);
                }
            }
        }

        var clusters = new Dictionary<int, List<(ImageFileInfo File, ImageVisualSignature Sig)>>();
        for (var i = 0; i < count; i++)
        {
            var root = Find(i);
            if (!clusters.TryGetValue(root, out var list))
            {
                list = [];
                clusters[root] = list;
            }

            list.Add(items[i]);
        }

        var sortedGroups = clusters.Values
            .Where(c => c.Count >= 2)
            .Select(cluster =>
            {
                // Pick the highest-resolution (then largest) image as the reference for similarity %
                var reference = cluster
                    .OrderByDescending(x => (long)x.File.PixelWidth * x.File.PixelHeight)
                    .ThenByDescending(x => x.File.FileSize)
                    .First();

                foreach (var entry in cluster)
                {
                    var distance = PerceptualHasher.HammingDistance(reference.Sig.DHash, entry.Sig.DHash);
                    entry.File.SimilarityPercent = PerceptualHasher.SimilarityFromDistance(distance);
                }

                var groupFiles = cluster
                    .Select(x => x.File)
                    .OrderByDescending(f => (long)f.PixelWidth * f.PixelHeight)
                    .ThenByDescending(f => f.FileSize)
                    .ThenBy(f => f.LastWriteTime)
                    .ThenBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var totalSize = groupFiles.Sum(f => f.FileSize);
                var reclaimable = totalSize - groupFiles.Max(f => f.FileSize);
                var avgSimilarity = Math.Round(
                    groupFiles.Skip(1).Average(f => f.SimilarityPercent),
                    1);

                return (Files: groupFiles, TotalSize: totalSize, Reclaimable: reclaimable, Similarity: avgSimilarity);
            })
            .OrderByDescending(x => x.Reclaimable)
            .ThenByDescending(x => x.Files.Count)
            .Select((x, index) => new DuplicateGroup
            {
                GroupNumber = index + 1,
                MatchMode = ScanMode.VisuallySimilar,
                SimilarityPercent = x.Similarity,
                Files = x.Files,
                TotalSize = x.TotalSize,
                ReclaimableSize = x.Reclaimable
            })
            .ToList();

        return (sortedGroups, errorCount);
    }
}

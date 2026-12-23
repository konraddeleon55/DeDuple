using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using DeDuple.Models;

namespace DeDuple.Services;

public sealed class DuplicateScanner
{
    private const long PartialHashThreshold = 131_072;
    private const long ProgressIntervalMs = 60;

    public async IAsyncEnumerable<ScanStreamEvent> ScanStreamAsync(
        ScanOptions options,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var outputChannel = Channel.CreateUnbounded<ScanStreamEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        var workerCount = Math.Clamp(Environment.ProcessorCount, 2, 8);
        var stopwatch = Stopwatch.StartNew();

        var pipelineTask = Task.Run(async () =>
        {
            Exception? failure = null;
            using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = pipelineCts.Token;

            try
            {
                ScanResult result;
                if (options.Mode == ScanMode.ExactHash)
                {
                    result = await RunExactPipelineAsync(
                        options,
                        outputChannel.Writer,
                        workerCount,
                        stopwatch,
                        token).ConfigureAwait(false);
                }
                else
                {
                    result = await RunVisuallySimilarPipelineAsync(
                        options,
                        Math.Clamp(options.MaxHammingDistance, 0, 16),
                        outputChannel.Writer,
                        workerCount,
                        stopwatch,
                        token).ConfigureAwait(false);
                }

                outputChannel.Writer.TryWrite(ScanStreamEvent.FromProgress(new ScanProgress
                {
                    Phase = "Complete",
                    ProcessedCount = result.TotalImagesScanned,
                    TotalCount = result.TotalImagesScanned,
                    IsIndeterminate = false,
                    CurrentFile = null,
                    ImagesEnumerated = result.TotalImagesScanned,
                    GroupsFound = result.Groups.Count,
                    SkippedCount = result.SkippedOrErrorCount
                }));

                outputChannel.Writer.TryWrite(ScanStreamEvent.FromCompleted(result));
            }
            catch (Exception ex)
            {
                failure = ex;
                pipelineCts.Cancel();
            }
            finally
            {
                outputChannel.Writer.TryComplete(failure);
            }
        }, ct);

        await foreach (var evt in outputChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            yield return evt;
        }

        await pipelineTask.ConfigureAwait(false);
    }

    public async Task<ScanResult> ScanAsync(
        ScanOptions options,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        ScanResult? finalResult = null;

        await foreach (var evt in ScanStreamAsync(options, ct).ConfigureAwait(false))
        {
            switch (evt.Kind)
            {
                case ScanStreamEventKind.Progress when evt.Progress is not null:
                    progress?.Report(evt.Progress);
                    break;
                case ScanStreamEventKind.Completed when evt.Result is not null:
                    finalResult = evt.Result;
                    break;
            }
        }

        return finalResult ?? new ScanResult
        {
            Groups = [],
            TotalImagesScanned = 0,
            SkippedOrErrorCount = 0,
            Elapsed = TimeSpan.Zero
        };
    }

    private sealed class ProgressThrottle
    {
        private readonly ChannelWriter<ScanStreamEvent> _writer;
        private readonly long _minIntervalTicks;
        private long _lastTicks;

        public ProgressThrottle(ChannelWriter<ScanStreamEvent> writer, long minIntervalMs)
        {
            _writer = writer;
            _minIntervalTicks = (long)(Stopwatch.Frequency * (minIntervalMs / 1000.0));
            _lastTicks = Stopwatch.GetTimestamp() - _minIntervalTicks;
        }

        public void TryReport(ScanProgress progress, bool force = false)
        {
            var now = Stopwatch.GetTimestamp();
            var prev = Volatile.Read(ref _lastTicks);
            if (!force && now - prev < _minIntervalTicks)
            {
                return;
            }

            if (force || Interlocked.CompareExchange(ref _lastTicks, now, prev) == prev)
            {
                if (force)
                {
                    Volatile.Write(ref _lastTicks, now);
                }

                _writer.TryWrite(ScanStreamEvent.FromProgress(progress));
            }
        }
    }

    private sealed class SizeBucket
    {
        public ImageFileInfo? FirstFile;
        public bool Promoted;
    }

    private sealed class PartialBucket
    {
        public ImageFileInfo? FirstFile;
        public bool Promoted;
    }

    private static async Task<ScanResult> RunExactPipelineAsync(
        ScanOptions options,
        ChannelWriter<ScanStreamEvent> output,
        int workerCount,
        Stopwatch stopwatch,
        CancellationToken ct)
    {
        var throttle = new ProgressThrottle(output, ProgressIntervalMs);

        var partialHashChannel = Channel.CreateBounded<ImageFileInfo>(new BoundedChannelOptions(512)
        {
            SingleWriter = true,
            SingleReader = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        var partialResultChannel = Channel.CreateBounded<(ImageFileInfo File, string Hash, bool IsFullHash)>(
            new BoundedChannelOptions(512)
            {
                SingleWriter = false,
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait
            });

        var fullHashChannel = Channel.CreateBounded<ImageFileInfo>(new BoundedChannelOptions(512)
        {
            SingleWriter = true,
            SingleReader = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        var fullResultChannel = Channel.CreateUnbounded<(ImageFileInfo File, string FullHash)>(
            new UnboundedChannelOptions
            {
                SingleWriter = false,
                SingleReader = true
            });

        var totalScanned = 0;
        var errorCount = 0;
        var groupsFound = 0;
        var enumerationComplete = 0;
        var hashCandidatesTotal = 0;
        var hashCandidatesDone = 0;

        using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = pipelineCts.Token;

        // Stage 1: Streaming folder enumeration + size bucketing
        var enumeratorTask = Task.Run(async () =>
        {
            var sizeBuckets = new Dictionary<long, SizeBucket>();
            try
            {
                await foreach (var file in ImageFileEnumerator.EnumerateImagesAsync(
                    options,
                    () => Interlocked.Increment(ref errorCount),
                    token).ConfigureAwait(false))
                {
                    var scanned = Interlocked.Increment(ref totalScanned);

                    if (!sizeBuckets.TryGetValue(file.FileSize, out var bucket))
                    {
                        sizeBuckets[file.FileSize] = new SizeBucket { FirstFile = file };
                    }
                    else if (!bucket.Promoted)
                    {
                        bucket.Promoted = true;
                        var first = bucket.FirstFile!;
                        bucket.FirstFile = null;

                        Interlocked.Add(ref hashCandidatesTotal, 2);
                        await partialHashChannel.Writer.WriteAsync(first, token).ConfigureAwait(false);
                        await partialHashChannel.Writer.WriteAsync(file, token).ConfigureAwait(false);
                    }
                    else
                    {
                        Interlocked.Increment(ref hashCandidatesTotal);
                        await partialHashChannel.Writer.WriteAsync(file, token).ConfigureAwait(false);
                    }

                    throttle.TryReport(new ScanProgress
                    {
                        Phase = "Scanning folders",
                        ProcessedCount = scanned,
                        TotalCount = 0,
                        IsIndeterminate = true,
                        CurrentFile = file.FileName,
                        ImagesEnumerated = scanned,
                        GroupsFound = Volatile.Read(ref groupsFound),
                        SkippedCount = Volatile.Read(ref errorCount)
                    });
                }

                Interlocked.Exchange(ref enumerationComplete, 1);
                partialHashChannel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                partialHashChannel.Writer.TryComplete(ex);
                pipelineCts.Cancel();
                throw;
            }
        }, token);

        // Stage 2: Partial hash workers (small files <= 128 KB compute full SHA-256 directly)
        var partialWorkers = Enumerable.Range(0, workerCount).Select(_ => Task.Run(async () =>
        {
            await foreach (var file in partialHashChannel.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                try
                {
                    if (file.FileSize <= PartialHashThreshold)
                    {
                        var fullHash = await FileHasher.ComputeFullHashAsync(file.FullPath, token)
                            .ConfigureAwait(false);
                        await partialResultChannel.Writer.WriteAsync((file, fullHash, true), token)
                            .ConfigureAwait(false);

                        var done = Interlocked.Increment(ref hashCandidatesDone);
                        var isEnumDone = Volatile.Read(ref enumerationComplete) == 1;
                        var total = Volatile.Read(ref hashCandidatesTotal);
                        throttle.TryReport(new ScanProgress
                        {
                            Phase = "Hashing images",
                            ProcessedCount = done,
                            TotalCount = isEnumDone ? total : 0,
                            IsIndeterminate = !isEnumDone,
                            CurrentFile = file.FileName,
                            ImagesEnumerated = Volatile.Read(ref totalScanned),
                            GroupsFound = Volatile.Read(ref groupsFound),
                            SkippedCount = Volatile.Read(ref errorCount)
                        });
                    }
                    else
                    {
                        var partialHash = await FileHasher.ComputePartialHashAsync(file.FullPath, file.FileSize, token)
                            .ConfigureAwait(false);
                        await partialResultChannel.Writer.WriteAsync((file, partialHash, false), token)
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Interlocked.Increment(ref errorCount);
                    Interlocked.Increment(ref hashCandidatesDone);
                }
            }
        }, token)).ToArray();

        var partialCompletionTask = CompleteAfterAsync(partialWorkers, partialResultChannel.Writer, pipelineCts);

        // Stage 3: Single-reader partial-hash dispatcher
        var partialDispatcherTask = Task.Run(async () =>
        {
            var partialBuckets = new Dictionary<(long Size, string Hash), PartialBucket>();
            try
            {
                await foreach (var (file, hash, isFullHash) in partialResultChannel.Reader.ReadAllAsync(token)
                    .ConfigureAwait(false))
                {
                    if (isFullHash)
                    {
                        await fullResultChannel.Writer.WriteAsync((file, hash), token).ConfigureAwait(false);
                        continue;
                    }

                    var key = (file.FileSize, hash);
                    if (!partialBuckets.TryGetValue(key, out var bucket))
                    {
                        partialBuckets[key] = new PartialBucket { FirstFile = file };
                        Interlocked.Increment(ref hashCandidatesDone);
                    }
                    else if (!bucket.Promoted)
                    {
                        bucket.Promoted = true;
                        var first = bucket.FirstFile!;
                        bucket.FirstFile = null;

                        // first was previously counted as resolved when stored in partialBuckets
                        Interlocked.Decrement(ref hashCandidatesDone);
                        await fullHashChannel.Writer.WriteAsync(first, token).ConfigureAwait(false);
                        await fullHashChannel.Writer.WriteAsync(file, token).ConfigureAwait(false);
                    }
                    else
                    {
                        await fullHashChannel.Writer.WriteAsync(file, token).ConfigureAwait(false);
                    }
                }

                fullHashChannel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                fullHashChannel.Writer.TryComplete(ex);
                pipelineCts.Cancel();
                throw;
            }
        }, token);

        // Stage 4: Full SHA-256 hash workers (only for large files with matching partial hashes)
        var fullWorkers = Enumerable.Range(0, workerCount).Select(_ => Task.Run(async () =>
        {
            await foreach (var file in fullHashChannel.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                try
                {
                    var fullHash = await FileHasher.ComputeFullHashAsync(file.FullPath, token)
                        .ConfigureAwait(false);
                    await fullResultChannel.Writer.WriteAsync((file, fullHash), token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Interlocked.Increment(ref errorCount);
                }
                finally
                {
                    var done = Interlocked.Increment(ref hashCandidatesDone);
                    var isEnumDone = Volatile.Read(ref enumerationComplete) == 1;
                    var total = Volatile.Read(ref hashCandidatesTotal);
                    throttle.TryReport(new ScanProgress
                    {
                        Phase = "Hashing images",
                        ProcessedCount = done,
                        TotalCount = isEnumDone ? total : 0,
                        IsIndeterminate = !isEnumDone,
                        CurrentFile = file.FileName,
                        ImagesEnumerated = Volatile.Read(ref totalScanned),
                        GroupsFound = Volatile.Read(ref groupsFound),
                        SkippedCount = Volatile.Read(ref errorCount)
                    });
                }
            }
        }, token)).ToArray();

        var fullWorkersCompletionTask = Task.Run(async () =>
        {
            try
            {
                await Task.WhenAll(fullWorkers).ConfigureAwait(false);
            }
            catch
            {
                pipelineCts.Cancel();
                throw;
            }
        }, CancellationToken.None);

        var fullResultCompletionTask = Task.Run(async () =>
        {
            try
            {
                await Task.WhenAll(partialDispatcherTask, fullWorkersCompletionTask).ConfigureAwait(false);
                fullResultChannel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                fullResultChannel.Writer.TryComplete(ex);
                pipelineCts.Cancel();
                throw;
            }
        }, CancellationToken.None);

        // Stage 5: Single-reader duplicate group emitter
        var hashGroups = new Dictionary<string, List<ImageFileInfo>>(StringComparer.Ordinal);
        var emitterTask = Task.Run(async () =>
        {
            await foreach (var (file, fullHash) in fullResultChannel.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                file.Sha256Hash = fullHash;
                file.SimilarityPercent = 100.0;

                if (!hashGroups.TryGetValue(fullHash, out var list))
                {
                    hashGroups[fullHash] = [file];
                    continue;
                }

                if (list.Count == 1)
                {
                    var first = list[0];
                    var (w0, h0) = PerceptualHasher.ReadDimensions(first.FullPath);
                    first.PixelWidth = w0;
                    first.PixelHeight = h0;

                    var (w1, h1) = PerceptualHasher.ReadDimensions(file.FullPath);
                    file.PixelWidth = w1;
                    file.PixelHeight = h1;

                    list.Add(file);
                    Interlocked.Increment(ref groupsFound);
                }
                else
                {
                    var (w, h) = PerceptualHasher.ReadDimensions(file.FullPath);
                    file.PixelWidth = w;
                    file.PixelHeight = h;

                    list.Add(file);
                }

                var snapshot = list
                    .OrderBy(f => f.LastWriteTime)
                    .ThenBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                output.TryWrite(ScanStreamEvent.FromGroupUpdate(new DuplicateGroupUpdate
                {
                    GroupKey = fullHash,
                    MatchMode = ScanMode.ExactHash,
                    SimilarityPercent = 100.0,
                    Files = snapshot
                }));
            }
        }, token);

        await Task.WhenAll(
            enumeratorTask,
            partialCompletionTask,
            partialDispatcherTask,
            fullWorkersCompletionTask,
            fullResultCompletionTask,
            emitterTask).ConfigureAwait(false);

        stopwatch.Stop();

        var sortedGroups = hashGroups.Values
            .Where(g => g.Count >= 2)
            .Select(groupFiles =>
            {
                var ordered = groupFiles
                    .OrderBy(f => f.LastWriteTime)
                    .ThenBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var totalSize = ordered.Sum(f => f.FileSize);
                var reclaimable = totalSize - ordered.Max(f => f.FileSize);
                return (Files: ordered, TotalSize: totalSize, Reclaimable: reclaimable);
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

        return new ScanResult
        {
            Groups = sortedGroups,
            TotalImagesScanned = totalScanned,
            SkippedOrErrorCount = errorCount,
            Elapsed = stopwatch.Elapsed
        };
    }

    private static async Task<ScanResult> RunVisuallySimilarPipelineAsync(
        ScanOptions options,
        int maxHammingDistance,
        ChannelWriter<ScanStreamEvent> output,
        int workerCount,
        Stopwatch stopwatch,
        CancellationToken ct)
    {
        var throttle = new ProgressThrottle(output, ProgressIntervalMs);

        var fileChannel = Channel.CreateBounded<ImageFileInfo>(new BoundedChannelOptions(256)
        {
            SingleWriter = true,
            SingleReader = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        var sigChannel = Channel.CreateBounded<(ImageFileInfo File, ImageVisualSignature Sig)>(
            new BoundedChannelOptions(256)
            {
                SingleWriter = false,
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait
            });

        var totalScanned = 0;
        var errorCount = 0;
        var analyzedCount = 0;
        var groupsFound = 0;
        var enumerationComplete = 0;

        using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = pipelineCts.Token;

        // Stage 1: Streaming enumeration
        var enumeratorTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var file in ImageFileEnumerator.EnumerateImagesAsync(
                    options,
                    () => Interlocked.Increment(ref errorCount),
                    token).ConfigureAwait(false))
                {
                    var scanned = Interlocked.Increment(ref totalScanned);
                    await fileChannel.Writer.WriteAsync(file, token).ConfigureAwait(false);

                    if (Volatile.Read(ref analyzedCount) == 0)
                    {
                        throttle.TryReport(new ScanProgress
                        {
                            Phase = "Scanning folders",
                            ProcessedCount = scanned,
                            TotalCount = 0,
                            IsIndeterminate = true,
                            CurrentFile = file.FileName,
                            ImagesEnumerated = scanned,
                            GroupsFound = Volatile.Read(ref groupsFound),
                            SkippedCount = Volatile.Read(ref errorCount)
                        });
                    }
                }

                Interlocked.Exchange(ref enumerationComplete, 1);
                fileChannel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                fileChannel.Writer.TryComplete(ex);
                pipelineCts.Cancel();
                throw;
            }
        }, token);

        // Stage 2: Parallel perceptual signature workers
        var sigWorkers = Enumerable.Range(0, workerCount).Select(_ => Task.Run(async () =>
        {
            await foreach (var file in fileChannel.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();

                try
                {
                    var sig = PerceptualHasher.ComputeSignature(file.FullPath);
                    file.PerceptualHash = sig.DHash;
                    file.MeanLuma = sig.MeanLuma;
                    file.PixelWidth = sig.Width;
                    file.PixelHeight = sig.Height;

                    await sigChannel.Writer.WriteAsync((file, sig), token).ConfigureAwait(false);
                }
                catch
                {
                    Interlocked.Increment(ref errorCount);
                    Interlocked.Increment(ref analyzedCount);
                }
            }
        }, token)).ToArray();

        var sigCompletionTask = CompleteAfterAsync(sigWorkers, sigChannel.Writer, pipelineCts);

        // Stage 3: Single-reader incremental Union-Find cluster matcher & live emitter
        var files = new List<ImageFileInfo>();
        var sigs = new List<ImageVisualSignature>();
        var hashes = new List<ulong>();
        var lumas = new List<byte>();
        var aspectRatios = new List<double>();
        var parent = new List<int>();
        var rank = new List<int>();
        var rootMembers = new Dictionary<int, List<int>>();
        var emittedRoots = new HashSet<int>();

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        int UnionRoots(int rootA, int rootB)
        {
            if (rootA == rootB)
            {
                return rootA;
            }

            if (rank[rootA] < rank[rootB])
            {
                parent[rootA] = rootB;
                return rootB;
            }

            if (rank[rootA] > rank[rootB])
            {
                parent[rootB] = rootA;
                return rootA;
            }

            parent[rootB] = rootA;
            rank[rootA]++;
            return rootA;
        }

        var matcherTask = Task.Run(async () =>
        {
            var matchingRoots = new HashSet<int>();

            await foreach (var (file, sig) in sigChannel.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                var idx = files.Count;
                var ar = sig.Height > 0 ? (double)sig.Width / sig.Height : 0.0;

                files.Add(file);
                sigs.Add(sig);
                hashes.Add(sig.DHash);
                lumas.Add(sig.MeanLuma);
                aspectRatios.Add(ar);
                parent.Add(idx);
                rank.Add(0);
                rootMembers[idx] = [idx];

                if (ar > 0.0)
                {
                    matchingRoots.Clear();
                    var hI = sig.DHash;
                    var lI = sig.MeanLuma;

                    for (var j = 0; j < idx; j++)
                    {
                        if ((j & 1023) == 0)
                        {
                            token.ThrowIfCancellationRequested();
                        }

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

                        var ratio = ar > arJ ? ar / arJ : arJ / ar;
                        if (ratio <= 1.25)
                        {
                            matchingRoots.Add(Find(j));
                        }
                    }

                    if (matchingRoots.Count > 0)
                    {
                        var mergedFromKeys = new List<string>();
                        var newRoot = idx;

                        foreach (var otherRoot in matchingRoots)
                        {
                            newRoot = UnionRoots(newRoot, otherRoot);
                        }

                        var mergedMembers = rootMembers[newRoot];

                        void AbsorbRoot(int oldRoot)
                        {
                            if (oldRoot == newRoot)
                            {
                                return;
                            }

                            if (rootMembers.Remove(oldRoot, out var oldList))
                            {
                                mergedMembers.AddRange(oldList);
                            }

                            if (emittedRoots.Remove(oldRoot))
                            {
                                mergedFromKeys.Add($"sim-{oldRoot}");
                            }
                        }

                        AbsorbRoot(idx);
                        foreach (var otherRoot in matchingRoots)
                        {
                            AbsorbRoot(otherRoot);
                        }

                        emittedRoots.Add(newRoot);
                        Volatile.Write(ref groupsFound, emittedRoots.Count);

                        var (orderedFiles, avgSimilarity) = BuildOrderedSimilarCluster(mergedMembers, files, sigs);
                        output.TryWrite(ScanStreamEvent.FromGroupUpdate(new DuplicateGroupUpdate
                        {
                            GroupKey = $"sim-{newRoot}",
                            MatchMode = ScanMode.VisuallySimilar,
                            SimilarityPercent = avgSimilarity,
                            Files = orderedFiles,
                            MergedFromGroupKeys = mergedFromKeys
                        }));
                    }
                }

                var done = Interlocked.Increment(ref analyzedCount);
                var isEnumDone = Volatile.Read(ref enumerationComplete) == 1;
                var total = Volatile.Read(ref totalScanned);
                throttle.TryReport(new ScanProgress
                {
                    Phase = "Analyzing visual similarity",
                    ProcessedCount = done,
                    TotalCount = isEnumDone ? total : 0,
                    IsIndeterminate = !isEnumDone,
                    CurrentFile = file.FileName,
                    ImagesEnumerated = total,
                    GroupsFound = Volatile.Read(ref groupsFound),
                    SkippedCount = Volatile.Read(ref errorCount)
                });
            }
        }, token);

        await Task.WhenAll(enumeratorTask, sigCompletionTask, matcherTask).ConfigureAwait(false);

        stopwatch.Stop();

        var sortedGroups = emittedRoots
            .Select(root => rootMembers[root])
            .Where(members => members.Count >= 2)
            .Select(members =>
            {
                var (orderedFiles, avgSimilarity) = BuildOrderedSimilarCluster(members, files, sigs);
                var totalSize = orderedFiles.Sum(f => f.FileSize);
                var reclaimable = totalSize - orderedFiles.Max(f => f.FileSize);
                return (Files: orderedFiles, TotalSize: totalSize, Reclaimable: reclaimable, Similarity: avgSimilarity);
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

        return new ScanResult
        {
            Groups = sortedGroups,
            TotalImagesScanned = totalScanned,
            SkippedOrErrorCount = errorCount,
            Elapsed = stopwatch.Elapsed
        };
    }

    private static (List<ImageFileInfo> OrderedFiles, double AvgSimilarity) BuildOrderedSimilarCluster(
        List<int> memberIndices,
        List<ImageFileInfo> files,
        List<ImageVisualSignature> sigs)
    {
        var refIdx = memberIndices[0];
        var refArea = (long)files[refIdx].PixelWidth * files[refIdx].PixelHeight;
        var refSize = files[refIdx].FileSize;

        for (var i = 1; i < memberIndices.Count; i++)
        {
            var idx = memberIndices[i];
            var area = (long)files[idx].PixelWidth * files[idx].PixelHeight;
            var size = files[idx].FileSize;
            if (area > refArea || (area == refArea && size > refSize))
            {
                refIdx = idx;
                refArea = area;
                refSize = size;
            }
        }

        var refHash = sigs[refIdx].DHash;
        var clusterFiles = new List<ImageFileInfo>(memberIndices.Count);
        foreach (var idx in memberIndices)
        {
            var f = files[idx];
            var distance = PerceptualHasher.HammingDistance(refHash, sigs[idx].DHash);
            f.SimilarityPercent = PerceptualHasher.SimilarityFromDistance(distance);
            clusterFiles.Add(f);
        }

        var ordered = clusterFiles
            .OrderByDescending(f => (long)f.PixelWidth * f.PixelHeight)
            .ThenByDescending(f => f.FileSize)
            .ThenBy(f => f.LastWriteTime)
            .ThenBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var avgSimilarity = ordered.Count > 1
            ? Math.Round(ordered.Skip(1).Average(f => f.SimilarityPercent), 1)
            : 100.0;

        return (ordered, avgSimilarity);
    }

    private static Task CompleteAfterAsync<T>(
        Task[] workers,
        ChannelWriter<T> writer,
        CancellationTokenSource pipelineCts)
    {
        return Task.Run(async () =>
        {
            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
                writer.TryComplete();
            }
            catch (Exception ex)
            {
                writer.TryComplete(ex);
                pipelineCts.Cancel();
                throw;
            }
        }, CancellationToken.None);
    }
}

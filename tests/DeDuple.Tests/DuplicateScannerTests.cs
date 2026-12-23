using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DeDuple.Models;
using DeDuple.Services;
using DeDuple.ViewModels;

namespace DeDuple.Tests;

public sealed class DuplicateScannerTests : IDisposable
{
    private readonly string _tempRoot;

    public DuplicateScannerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DeDupleTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    [Fact]
    public async Task ExactScan_RecursesSubfolders_FindsDuplicatesAcrossDepths()
    {
        var nested = Directory.CreateDirectory(Path.Combine(_tempRoot, "a", "b", "c")).FullName;
        var rootFile = Path.Combine(_tempRoot, "photo.png");
        var nestedCopy = Path.Combine(nested, "photo_copy.png");
        var uniqueFile = Path.Combine(nested, "unique.png");

        SaveGradientPng(rootFile, 128, 96, 10, 40);
        File.Copy(rootFile, nestedCopy);
        SaveGradientPng(uniqueFile, 128, 96, 200, 10);

        var scanner = new DuplicateScanner();
        var result = await scanner.ScanAsync(new ScanOptions
        {
            Folders = [_tempRoot],
            IncludeSubfolders = true,
            Mode = ScanMode.ExactHash
        });

        Assert.Equal(3, result.TotalImagesScanned);
        var group = Assert.Single(result.Groups);
        Assert.Equal(2, group.Files.Count);
        Assert.Contains(group.Files, f => f.FullPath == rootFile);
        Assert.Contains(group.Files, f => f.FullPath == nestedCopy);
        Assert.All(group.Files, f => Assert.Equal(128, f.PixelWidth));
        Assert.All(group.Files, f => Assert.Equal(96, f.PixelHeight));
    }

    [Fact]
    public async Task ExactScan_NonRecursive_IgnoresSubfolders()
    {
        var sub = Directory.CreateDirectory(Path.Combine(_tempRoot, "sub")).FullName;
        var rootFile = Path.Combine(_tempRoot, "photo.png");
        var subCopy = Path.Combine(sub, "photo_copy.png");

        SaveGradientPng(rootFile, 96, 96, 25, 70);
        File.Copy(rootFile, subCopy);

        var scanner = new DuplicateScanner();
        var result = await scanner.ScanAsync(new ScanOptions
        {
            Folders = [_tempRoot],
            IncludeSubfolders = false,
            Mode = ScanMode.ExactHash
        });

        Assert.Equal(1, result.TotalImagesScanned);
        Assert.Empty(result.Groups);
    }

    [Fact]
    public async Task ExactScan_OverlappingFolders_DoesNotDuplicateSameFile()
    {
        var sub = Directory.CreateDirectory(Path.Combine(_tempRoot, "2025")).FullName;
        var singleImage = Path.Combine(sub, "only_one.png");
        SaveGradientPng(singleImage, 80, 60, 40, 120);

        var scanner = new DuplicateScanner();
        var result = await scanner.ScanAsync(new ScanOptions
        {
            Folders = [_tempRoot, sub],
            IncludeSubfolders = true,
            Mode = ScanMode.ExactHash
        });

        Assert.Equal(1, result.TotalImagesScanned);
        Assert.Empty(result.Groups);
    }

    [Fact]
    public async Task ExactScan_IgnoresNonImageFiles()
    {
        var txt1 = Path.Combine(_tempRoot, "notes1.txt");
        var txt2 = Path.Combine(_tempRoot, "notes2.txt");
        File.WriteAllText(txt1, "duplicate text content");
        File.WriteAllText(txt2, "duplicate text content");

        var img = Path.Combine(_tempRoot, "pic.png");
        SaveGradientPng(img, 64, 64, 5, 95);

        var scanner = new DuplicateScanner();
        var result = await scanner.ScanAsync(new ScanOptions
        {
            Folders = [_tempRoot],
            IncludeSubfolders = true,
            Mode = ScanMode.ExactHash
        });

        Assert.Equal(1, result.TotalImagesScanned);
        Assert.Empty(result.Groups);
    }

    [Fact]
    public async Task ExactScan_LargeFilesOver128KB_DistinguishesSameSizeDifferentContent()
    {
        // Build identical 200 KB BMP files, then flip one byte in the middle (outside head/tail 64 KB)
        var size = 200_000;
        var baseBytes = new byte[size];
        baseBytes[0] = (byte)'B';
        baseBytes[1] = (byte)'M';
        for (var i = 2; i < size; i++)
        {
            baseBytes[i] = (byte)(i % 251);
        }

        var modifiedBytes = (byte[])baseBytes.Clone();
        modifiedBytes[size / 2] ^= 0xFF;

        var fileA = Path.Combine(_tempRoot, "large_a.bmp");
        var fileACopy = Path.Combine(_tempRoot, "large_a_copy.bmp");
        var fileDiff = Path.Combine(_tempRoot, "large_diff_middle.bmp");

        await File.WriteAllBytesAsync(fileA, baseBytes);
        await File.WriteAllBytesAsync(fileACopy, baseBytes);
        await File.WriteAllBytesAsync(fileDiff, modifiedBytes);

        var scanner = new DuplicateScanner();
        var result = await scanner.ScanAsync(new ScanOptions
        {
            Folders = [_tempRoot],
            IncludeSubfolders = true,
            Mode = ScanMode.ExactHash
        });

        Assert.Equal(3, result.TotalImagesScanned);
        var group = Assert.Single(result.Groups);
        Assert.Equal(2, group.Files.Count);
        Assert.Contains(group.Files, f => f.FullPath == fileA);
        Assert.Contains(group.Files, f => f.FullPath == fileACopy);
        Assert.DoesNotContain(group.Files, f => f.FullPath == fileDiff);
    }

    [Fact]
    public async Task VisuallySimilarScan_MatchesReencodedAndResizedJpeg_WithOriginalPng()
    {
        var originalPng = Path.Combine(_tempRoot, "scene.png");
        var resizedJpg = Path.Combine(_tempRoot, "scene_small.jpg");
        var unrelatedPng = Path.Combine(_tempRoot, "other.png");

        var bitmap = CreatePatternBitmap(320, 240, variant: 0);
        SavePng(originalPng, bitmap);

        var scaled = new TransformedBitmap(bitmap, new ScaleTransform(0.5, 0.5));
        scaled.Freeze();
        SaveJpeg(resizedJpg, scaled, quality: 72);

        SavePng(unrelatedPng, CreatePatternBitmap(320, 240, variant: 1));

        var scanner = new DuplicateScanner();
        var result = await scanner.ScanAsync(new ScanOptions
        {
            Folders = [_tempRoot],
            IncludeSubfolders = true,
            Mode = ScanMode.VisuallySimilar,
            MaxHammingDistance = 6
        });

        Assert.Equal(3, result.TotalImagesScanned);
        var group = Assert.Single(result.Groups);
        Assert.Equal(2, group.Files.Count);
        Assert.Contains(group.Files, f => f.FullPath == originalPng);
        Assert.Contains(group.Files, f => f.FullPath == resizedJpg);
        Assert.DoesNotContain(group.Files, f => f.FullPath == unrelatedPng);
    }

    [Fact]
    public async Task VisuallySimilarScan_DoesNotMatchSolidBlackWithSolidWhite()
    {
        var blackPath = Path.Combine(_tempRoot, "black.png");
        var whitePath = Path.Combine(_tempRoot, "white.png");

        SaveSolidPng(blackPath, 100, 100, 0, 0, 0);
        SaveSolidPng(whitePath, 100, 100, 255, 255, 255);

        var scanner = new DuplicateScanner();
        var result = await scanner.ScanAsync(new ScanOptions
        {
            Folders = [_tempRoot],
            IncludeSubfolders = true,
            Mode = ScanMode.VisuallySimilar,
            MaxHammingDistance = 6
        });

        Assert.Equal(2, result.TotalImagesScanned);
        Assert.Empty(result.Groups);
    }

    [Fact]
    public async Task ScanAsync_HonorsCancellationToken()
    {
        for (var i = 0; i < 10; i++)
        {
            SaveGradientPng(Path.Combine(_tempRoot, $"img_{i}.png"), 64, 64, i * 15, i * 10);
        }

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var scanner = new DuplicateScanner();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            scanner.ScanAsync(new ScanOptions
            {
                Folders = [_tempRoot],
                IncludeSubfolders = true,
                Mode = ScanMode.ExactHash
            }, ct: cts.Token));
    }

    [Fact]
    public async Task ThumbnailLoader_DoesNotLockFileOnDisk()
    {
        var imgPath = Path.Combine(_tempRoot, "lock_test.png");
        SaveGradientPng(imgPath, 160, 120, 30, 90);

        var thumb = await ThumbnailLoader.LoadThumbnailAsync(imgPath, 120);
        Assert.NotNull(thumb);

        File.Delete(imgPath);
        Assert.False(File.Exists(imgPath));
    }

    [Fact]
    public async Task MainViewModel_AutoSelectStrategies_AndPermanentDeletion_PrunesSingleItemGroups()
    {
        var oldestPath = Path.Combine(_tempRoot, "a_oldest.png");
        var newestPath = Path.Combine(_tempRoot, "b_newest.png");

        SaveGradientPng(oldestPath, 100, 80, 50, 50);
        File.Copy(oldestPath, newestPath);

        var baseTime = new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Local);
        File.SetLastWriteTime(oldestPath, baseTime);
        File.SetLastWriteTime(newestPath, baseTime.AddDays(10));

        var vm = new MainViewModel(confirmCallback: (_, _) => true);
        vm.AddFolders([_tempRoot]);
        await vm.ScanAsync();

        Assert.Single(vm.DuplicateGroups);
        Assert.Equal(2, vm.DuplicateGroups[0].FileCount);

        vm.AutoSelectKeepOldest();
        Assert.False(vm.DuplicateGroups[0].Files.Single(f => f.FullPath == oldestPath).IsSelectedForDeletion);
        Assert.True(vm.DuplicateGroups[0].Files.Single(f => f.FullPath == newestPath).IsSelectedForDeletion);
        Assert.Equal(1, vm.SelectedForDeletionCount);

        vm.AutoSelectKeepNewest();
        Assert.True(vm.DuplicateGroups[0].Files.Single(f => f.FullPath == oldestPath).IsSelectedForDeletion);
        Assert.False(vm.DuplicateGroups[0].Files.Single(f => f.FullPath == newestPath).IsSelectedForDeletion);

        // Select oldest and permanently delete -> remaining 1-file group should be pruned
        await vm.DeleteSelectedAsync(permanent: true);

        Assert.False(File.Exists(oldestPath));
        Assert.True(File.Exists(newestPath));
        Assert.Empty(vm.DuplicateGroups);
        Assert.Equal(0, vm.SelectedForDeletionCount);
    }

    [Fact]
    public void MainWindow_InstantiatesAndBindsWithoutExceptions()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (System.Windows.Application.Current is null)
                {
                    var app = new System.Windows.Application
                    {
                        ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown
                    };
                    var stylesUri = new Uri("pack://application:,,,/DeDuple;component/Themes/Styles.xaml", UriKind.Absolute);
                    app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary { Source = stylesUri });
                }

                var window = new MainWindow();
                Assert.NotNull(window.ViewModel);

                window.ApplyTemplate();
                window.Measure(new System.Windows.Size(1280, 800));
                window.Arrange(new System.Windows.Rect(0, 0, 1280, 800));
                window.Close();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(failure);
    }

    [Fact]
    public async Task ImageFileEnumerator_EnumerateImagesAsync_StreamsFilesAndHonorsCancellation()
    {
        var sub = Directory.CreateDirectory(Path.Combine(_tempRoot, "nested")).FullName;
        SaveGradientPng(Path.Combine(_tempRoot, "one.png"), 40, 40, 10, 20);
        SaveGradientPng(Path.Combine(sub, "two.png"), 40, 40, 30, 40);
        SaveGradientPng(Path.Combine(sub, "three.png"), 40, 40, 50, 60);

        var options = new ScanOptions
        {
            Folders = [_tempRoot],
            IncludeSubfolders = true
        };

        var discovered = new List<ImageFileInfo>();
        await foreach (var file in ImageFileEnumerator.EnumerateImagesAsync(options))
        {
            discovered.Add(file);
        }

        Assert.Equal(3, discovered.Count);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in ImageFileEnumerator.EnumerateImagesAsync(options, ct: cts.Token))
            {
            }
        });
    }

    [Fact]
    public async Task ExactScanStream_EmitsLiveGroupUpdatesAndFinalResult()
    {
        var img1 = Path.Combine(_tempRoot, "dup1.png");
        var img2 = Path.Combine(_tempRoot, "dup2.png");
        var img3 = Path.Combine(_tempRoot, "dup3.png");
        var unique = Path.Combine(_tempRoot, "unique.png");

        SaveGradientPng(img1, 100, 80, 15, 35);
        File.Copy(img1, img2);
        File.Copy(img1, img3);
        SaveGradientPng(unique, 100, 80, 120, 200);

        var scanner = new DuplicateScanner();
        var groupUpdates = new List<DuplicateGroupUpdate>();
        ScanResult? completed = null;

        await foreach (var evt in scanner.ScanStreamAsync(new ScanOptions
        {
            Folders = [_tempRoot],
            IncludeSubfolders = true,
            Mode = ScanMode.ExactHash
        }))
        {
            if (evt.Kind == ScanStreamEventKind.GroupUpdated && evt.GroupUpdate is not null)
            {
                groupUpdates.Add(evt.GroupUpdate);
            }
            else if (evt.Kind == ScanStreamEventKind.Completed)
            {
                completed = evt.Result;
            }
        }

        // First emitted when 2nd copy is found, then updated when 3rd copy is found
        Assert.Equal(2, groupUpdates.Count);
        Assert.Equal(2, groupUpdates[0].Files.Count);
        Assert.Equal(3, groupUpdates[1].Files.Count);
        Assert.Equal(groupUpdates[0].GroupKey, groupUpdates[1].GroupKey);

        Assert.NotNull(completed);
        Assert.Equal(4, completed!.TotalImagesScanned);
        var group = Assert.Single(completed.Groups);
        Assert.Equal(3, group.Files.Count);
    }

    [Fact]
    public async Task VisuallySimilarScanStream_EmitsLiveGroupUpdatesAndHandlesClusterMerges()
    {
        var original = Path.Combine(_tempRoot, "scene_a.png");
        var resized = Path.Combine(_tempRoot, "scene_b.jpg");
        var copy = Path.Combine(_tempRoot, "scene_c.png");
        var unrelated = Path.Combine(_tempRoot, "other.png");

        var bitmap = CreatePatternBitmap(320, 240, variant: 0);
        SavePng(original, bitmap);
        File.Copy(original, copy);

        var scaled = new TransformedBitmap(bitmap, new ScaleTransform(0.5, 0.5));
        scaled.Freeze();
        SaveJpeg(resized, scaled, quality: 75);

        SavePng(unrelated, CreatePatternBitmap(320, 240, variant: 1));

        var scanner = new DuplicateScanner();
        var groupUpdates = new List<DuplicateGroupUpdate>();
        ScanResult? completed = null;

        await foreach (var evt in scanner.ScanStreamAsync(new ScanOptions
        {
            Folders = [_tempRoot],
            IncludeSubfolders = true,
            Mode = ScanMode.VisuallySimilar,
            MaxHammingDistance = 6
        }))
        {
            if (evt.Kind == ScanStreamEventKind.GroupUpdated && evt.GroupUpdate is not null)
            {
                groupUpdates.Add(evt.GroupUpdate);
            }
            else if (evt.Kind == ScanStreamEventKind.Completed)
            {
                completed = evt.Result;
            }
        }

        Assert.NotEmpty(groupUpdates);
        Assert.NotNull(completed);
        Assert.Equal(4, completed!.TotalImagesScanned);
        var group = Assert.Single(completed.Groups);
        Assert.Equal(3, group.Files.Count);
        Assert.DoesNotContain(group.Files, f => f.FullPath == unrelated);
    }

    [Fact]
    public async Task MainViewModel_ScanAsync_StreamsGroupsAndUpdatesStats()
    {
        var a1 = Path.Combine(_tempRoot, "a1.png");
        var a2 = Path.Combine(_tempRoot, "a2.png");
        var b1 = Path.Combine(_tempRoot, "b1.png");
        var b2 = Path.Combine(_tempRoot, "b2.png");
        var b3 = Path.Combine(_tempRoot, "b3.png");

        SaveGradientPng(a1, 90, 90, 12, 34);
        File.Copy(a1, a2);
        SaveGradientPng(b1, 140, 100, 90, 180);
        File.Copy(b1, b2);
        File.Copy(b1, b3);

        var vm = new MainViewModel();
        var observedCounts = new List<int>();
        vm.DuplicateGroups.CollectionChanged += (_, _) => observedCounts.Add(vm.DuplicateGroups.Count);

        vm.AddFolders([_tempRoot]);
        await vm.ScanAsync();

        Assert.True(vm.HasScanned);
        Assert.False(vm.IsScanning);
        Assert.Equal(5, vm.TotalImagesScanned);
        Assert.Equal(2, vm.TotalGroupCount);
        Assert.Equal(5, vm.TotalDuplicateFileCount);
        Assert.NotNull(vm.SelectedGroup);
        Assert.Contains(1, observedCounts);
        Assert.Contains(2, observedCounts);
        Assert.True(vm.DuplicateGroups[0].ReclaimableSizeBytes >= vm.DuplicateGroups[1].ReclaimableSizeBytes);
        Assert.Equal(1, vm.DuplicateGroups[0].GroupNumber);
        Assert.Equal(2, vm.DuplicateGroups[1].GroupNumber);
    }

    [Fact]
    public void FileOrganizerService_PickOriginal_PrefersHighestResolutionThenLargestThenOldest()
    {
        var baseTime = new DateTime(2024, 5, 1, 10, 0, 0, DateTimeKind.Local);

        var lowResOld = new ImageFileInfo
        {
            FullPath = @"C:\photos\low.jpg",
            FileName = "low.jpg",
            DirectoryPath = @"C:\photos",
            PixelWidth = 640,
            PixelHeight = 480,
            FileSize = 500_000,
            LastWriteTime = baseTime.AddDays(-30)
        };

        var highResSmall = new ImageFileInfo
        {
            FullPath = @"C:\photos\hi_small.jpg",
            FileName = "hi_small.jpg",
            DirectoryPath = @"C:\photos",
            PixelWidth = 1920,
            PixelHeight = 1080,
            FileSize = 400_000,
            LastWriteTime = baseTime
        };

        var highResLargeNew = new ImageFileInfo
        {
            FullPath = @"C:\photos\hi_large_new.jpg",
            FileName = "hi_large_new.jpg",
            DirectoryPath = @"C:\photos",
            PixelWidth = 1920,
            PixelHeight = 1080,
            FileSize = 900_000,
            LastWriteTime = baseTime.AddDays(5)
        };

        var highResLargeOld = new ImageFileInfo
        {
            FullPath = @"C:\photos\hi_large_old.jpg",
            FileName = "hi_large_old.jpg",
            DirectoryPath = @"C:\photos",
            PixelWidth = 1920,
            PixelHeight = 1080,
            FileSize = 900_000,
            LastWriteTime = baseTime.AddDays(-2)
        };

        var picked = FileOrganizerService.PickOriginal([lowResOld, highResSmall, highResLargeNew, highResLargeOld]);
        Assert.Same(highResLargeOld, picked);
    }

    [Fact]
    public async Task FileOrganizerService_OrganizeAsync_MovesOriginalsAndDuplicates_AndAvoidsOverwrites()
    {
        var dirA = Directory.CreateDirectory(Path.Combine(_tempRoot, "a")).FullName;
        var dirB = Directory.CreateDirectory(Path.Combine(_tempRoot, "b")).FullName;
        var dest = Directory.CreateDirectory(Path.Combine(_tempRoot, "dest")).FullName;

        var originalPath = Path.Combine(dirA, "photo.png");
        var dupSameName = Path.Combine(dirB, "photo.png");
        var existingOriginalsDir = Directory.CreateDirectory(Path.Combine(dest, FileOrganizerService.OriginalsFolderName)).FullName;
        var preExisting = Path.Combine(existingOriginalsDir, "photo.png");

        SaveGradientPng(originalPath, 160, 120, 10, 20);
        File.Copy(originalPath, dupSameName);
        SaveSolidPng(preExisting, 32, 32, 255, 0, 0);

        var plan = new List<OrganizePlanItem>
        {
            new(originalPath, IsOriginal: true, new FileInfo(originalPath).Length),
            new(dupSameName, IsOriginal: false, new FileInfo(dupSameName).Length)
        };

        var result = await FileOrganizerService.OrganizeAsync(dest, plan);

        Assert.Equal(1, result.OriginalsMoved);
        Assert.Equal(1, result.ForDeletionMoved);
        Assert.Empty(result.Failures);
        Assert.False(File.Exists(originalPath));
        Assert.False(File.Exists(dupSameName));
        Assert.True(File.Exists(preExisting));
        Assert.True(File.Exists(Path.Combine(existingOriginalsDir, "photo (2).png")));
        Assert.True(File.Exists(Path.Combine(dest, FileOrganizerService.ForDeletionFolderName, "photo.png")));
    }

    [Fact]
    public async Task MainViewModel_OrganizeToFoldersAsync_UsesHighestResolutionByDefault_AndRespectsManualCheckboxes()
    {
        var scanDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "scan")).FullName;
        var destDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "organized")).FullName;

        // Group 1 (visually similar): hi-res PNG vs low-res JPEG, no manual checkboxes
        var hiResPng = Path.Combine(scanDir, "scene_hi.png");
        var lowResJpg = Path.Combine(scanDir, "scene_lo.jpg");
        var pattern = CreatePatternBitmap(320, 240, variant: 0);
        SavePng(hiResPng, pattern);
        var scaled = new TransformedBitmap(pattern, new ScaleTransform(0.5, 0.5));
        scaled.Freeze();
        SaveJpeg(lowResJpg, scaled, quality: 75);

        // Group 2 (exact duplicates): user manually checks the second file
        var copy1 = Path.Combine(scanDir, "exact_1.png");
        var copy2 = Path.Combine(scanDir, "exact_2.png");
        SaveGradientPng(copy1, 100, 100, 44, 88);
        File.Copy(copy1, copy2);

        var vm = new MainViewModel(
            confirmCallback: (_, _) => true,
            pickDestinationFolderCallback: _ => destDir)
        {
            SelectedScanMode = ScanMode.VisuallySimilar,
            MaxHammingDistance = 6
        };

        vm.AddFolders([scanDir]);
        await vm.ScanAsync();

        Assert.Equal(2, vm.DuplicateGroups.Count);

        var sceneGroup = vm.DuplicateGroups.Single(g => g.Files.Any(f => f.FullPath == hiResPng));
        Assert.True(sceneGroup.Files.Single(f => f.FullPath == hiResPng).IsOriginal);
        Assert.False(sceneGroup.Files.Single(f => f.FullPath == lowResJpg).IsOriginal);

        var exactGroup = vm.DuplicateGroups.Single(g => g.Files.Any(f => f.FullPath == copy1));
        var fileCopy1 = exactGroup.Files.Single(f => f.FullPath == copy1);
        var fileCopy2 = exactGroup.Files.Single(f => f.FullPath == copy2);
        fileCopy1.IsSelectedForDeletion = true;
        Assert.False(fileCopy1.IsOriginal);
        Assert.True(fileCopy2.IsOriginal);

        await vm.OrganizeToFoldersAsync();

        Assert.Empty(vm.DuplicateGroups);
        Assert.True(File.Exists(Path.Combine(destDir, FileOrganizerService.OriginalsFolderName, "scene_hi.png")));
        Assert.True(File.Exists(Path.Combine(destDir, FileOrganizerService.ForDeletionFolderName, "scene_lo.jpg")));
        Assert.True(File.Exists(Path.Combine(destDir, FileOrganizerService.OriginalsFolderName, "exact_2.png")));
        Assert.True(File.Exists(Path.Combine(destDir, FileOrganizerService.ForDeletionFolderName, "exact_1.png")));
    }

    [Fact]
    public async Task MainViewModel_AutoSelectKeepOriginal_KeepsDetectedOriginalAndMarksDuplicates()
    {
        var hiResPng = Path.Combine(_tempRoot, "scene_hi.png");
        var lowResJpg = Path.Combine(_tempRoot, "scene_lo.jpg");
        var pattern = CreatePatternBitmap(320, 240, variant: 0);
        SavePng(hiResPng, pattern);
        var scaled = new TransformedBitmap(pattern, new ScaleTransform(0.5, 0.5));
        scaled.Freeze();
        SaveJpeg(lowResJpg, scaled, quality: 75);

        var vm = new MainViewModel
        {
            SelectedScanMode = ScanMode.VisuallySimilar,
            MaxHammingDistance = 6
        };
        vm.AddFolders([_tempRoot]);
        await vm.ScanAsync();

        Assert.Single(vm.DuplicateGroups);
        vm.AutoSelectKeepOriginal();

        var group = vm.DuplicateGroups[0];
        var original = group.Files.Single(f => f.FullPath == hiResPng);
        var duplicate = group.Files.Single(f => f.FullPath == lowResJpg);

        Assert.True(original.IsOriginal);
        Assert.False(original.IsSelectedForDeletion);
        Assert.False(duplicate.IsOriginal);
        Assert.True(duplicate.IsSelectedForDeletion);
        Assert.Equal(1, vm.SelectedForDeletionCount);
    }

    private static void SaveGradientPng(string path, int width, int height, int seedA, int seedB)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var idx = (y * width + x) * 4;
                pixels[idx + 0] = (byte)((x * 2 + seedA) % 256);
                pixels[idx + 1] = (byte)((y * 3 + seedB) % 256);
                pixels[idx + 2] = (byte)((x + y + seedA + seedB) % 256);
                pixels[idx + 3] = 255;
            }
        }

        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        SavePng(path, bitmap);
    }

    private static void SaveSolidPng(string path, int width, int height, byte r, byte g, byte b)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + 0] = b;
            pixels[i + 1] = g;
            pixels[i + 2] = r;
            pixels[i + 3] = 255;
        }

        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        SavePng(path, bitmap);
    }

    private static BitmapSource CreatePatternBitmap(int width, int height, int variant)
    {
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var idx = (y * width + x) * 4;
                double nx = (double)x / width;
                double ny = (double)y / height;

                byte r, g, b;
                if (variant == 0)
                {
                    // Distinct asymmetric diagonal gradient with bright upper-left block
                    var block = nx < 0.35 && ny < 0.5 ? 230 : 40;
                    r = (byte)Math.Clamp((int)(nx * 200 + (block > 100 ? 40 : 0)), 0, 255);
                    g = (byte)Math.Clamp((int)(block * 0.8 + ny * 60), 0, 255);
                    b = (byte)Math.Clamp((int)((1.0 - nx) * 210), 0, 255);
                }
                else
                {
                    // Opposite checkerboard pattern so dHash differs strongly
                    var cell = ((x / 40) + (y / 30)) % 2 == 0;
                    r = cell ? (byte)240 : (byte)20;
                    g = cell ? (byte)30 : (byte)220;
                    b = cell ? (byte)220 : (byte)40;
                }

                pixels[idx + 0] = b;
                pixels[idx + 1] = g;
                pixels[idx + 2] = r;
                pixels[idx + 3] = 255;
            }
        }

        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static void SavePng(string path, BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void SaveJpeg(string path, BitmapSource bitmap, int quality)
    {
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}

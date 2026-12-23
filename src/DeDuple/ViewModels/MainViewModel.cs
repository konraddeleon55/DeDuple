using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media.Imaging;
using DeDuple.Converters;
using DeDuple.Models;
using DeDuple.Services;

namespace DeDuple.ViewModels;

public sealed class ScanModeOption
{
    public required ScanMode Mode { get; init; }
    public required string DisplayName { get; init; }
    public required string Description { get; init; }
}

public sealed class MainViewModel : ObservableObject
{
    private readonly DuplicateScanner _scanner = new();
    private readonly Func<IReadOnlyList<string>>? _pickFoldersCallback;
    private readonly Func<string, string, bool>? _confirmCallback;
    private readonly Action<string, string>? _notifyCallback;

    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _referencePreviewCts;

    private bool _includeSubfolders = true;
    private ScanMode _selectedScanMode = ScanMode.ExactHash;
    private int _maxHammingDistance = 6;
    private bool _isScanning;
    private double _progressValue;
    private double _progressMaximum = 100;
    private bool _isProgressIndeterminate;
    private string _statusMessage = "Add one or more folders to begin searching for duplicate images.";
    private bool _hasScanned;
    private int _totalImagesScanned;
    private int _skippedCount;
    private string _scanDurationText = "—";
    private DuplicateGroupViewModel? _selectedGroup;
    private DuplicateFileViewModel? _selectedFile;
    private BitmapSource? _previewImage;
    private bool _compareWithFirst;
    private BitmapSource? _referencePreviewImage;
    private bool _isDeleting;

    public MainViewModel(
        Func<IReadOnlyList<string>>? pickFoldersCallback = null,
        Func<string, string, bool>? confirmCallback = null,
        Action<string, string>? notifyCallback = null)
    {
        _pickFoldersCallback = pickFoldersCallback;
        _confirmCallback = confirmCallback;
        _notifyCallback = notifyCallback;

        SearchFolders = new ObservableCollection<string>();
        SearchFolders.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasFolders));
            RaiseCommandStates();
        };

        DuplicateGroups = new ObservableCollection<DuplicateGroupViewModel>();
        DuplicateGroups.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasResults));
            OnPropertyChanged(nameof(ShowOnboardingEmptyState));
            OnPropertyChanged(nameof(ShowNoDuplicatesEmptyState));
            RefreshSummaryStats();
            RaiseCommandStates();
        };

        ScanModes =
        [
            new ScanModeOption
            {
                Mode = ScanMode.ExactHash,
                DisplayName = "Exact match (SHA-256)",
                Description = "Finds byte-for-byte identical image files."
            },
            new ScanModeOption
            {
                Mode = ScanMode.VisuallySimilar,
                DisplayName = "Visually similar (dHash)",
                Description = "Finds resized, re-encoded, or slightly altered copies."
            }
        ];

        AddFoldersCommand = new RelayCommand(AddFoldersViaPicker, () => !IsBusy);
        RemoveFolderCommand = new RelayCommand<string>(RemoveFolder, path => !IsBusy && !string.IsNullOrEmpty(path));
        ClearFoldersCommand = new RelayCommand(ClearFolders, () => !IsBusy && SearchFolders.Count > 0);
        ScanCommand = new AsyncRelayCommand(ScanAsync, () => !IsBusy && SearchFolders.Count > 0);
        CancelScanCommand = new RelayCommand(CancelScan, () => IsScanning);

        AutoSelectKeepOldestCommand = new RelayCommand(AutoSelectKeepOldest, () => !IsBusy && DuplicateGroups.Count > 0);
        AutoSelectKeepNewestCommand = new RelayCommand(AutoSelectKeepNewest, () => !IsBusy && DuplicateGroups.Count > 0);
        AutoSelectKeepLargestCommand = new RelayCommand(AutoSelectKeepLargest, () => !IsBusy && DuplicateGroups.Count > 0);
        ClearSelectionCommand = new RelayCommand(ClearSelection, () => !IsBusy && SelectedForDeletionCount > 0);

        DeleteToRecycleBinCommand = new AsyncRelayCommand(
            () => DeleteSelectedAsync(permanent: false),
            () => !IsBusy && SelectedForDeletionCount > 0);
        DeletePermanentlyCommand = new AsyncRelayCommand(
            () => DeleteSelectedAsync(permanent: true),
            () => !IsBusy && SelectedForDeletionCount > 0);

        OpenFileCommand = new RelayCommand<DuplicateFileViewModel>(
            file => { if (file is not null) FileDeletionService.OpenFile(file.FullPath); },
            file => file is not null);
        RevealInExplorerCommand = new RelayCommand<DuplicateFileViewModel>(
            file => { if (file is not null) FileDeletionService.RevealInExplorer(file.FullPath); },
            file => file is not null);
    }

    public ObservableCollection<string> SearchFolders { get; }

    public ObservableCollection<DuplicateGroupViewModel> DuplicateGroups { get; }

    public IReadOnlyList<ScanModeOption> ScanModes { get; }

    public RelayCommand AddFoldersCommand { get; }
    public RelayCommand<string> RemoveFolderCommand { get; }
    public RelayCommand ClearFoldersCommand { get; }
    public AsyncRelayCommand ScanCommand { get; }
    public RelayCommand CancelScanCommand { get; }
    public RelayCommand AutoSelectKeepOldestCommand { get; }
    public RelayCommand AutoSelectKeepNewestCommand { get; }
    public RelayCommand AutoSelectKeepLargestCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }
    public AsyncRelayCommand DeleteToRecycleBinCommand { get; }
    public AsyncRelayCommand DeletePermanentlyCommand { get; }
    public RelayCommand<DuplicateFileViewModel> OpenFileCommand { get; }
    public RelayCommand<DuplicateFileViewModel> RevealInExplorerCommand { get; }

    public bool HasFolders => SearchFolders.Count > 0;

    public bool HasResults => DuplicateGroups.Count > 0;

    public bool IsBusy => IsScanning || _isDeleting;

    public bool ShowOnboardingEmptyState => !IsScanning && !HasScanned && DuplicateGroups.Count == 0;

    public bool ShowNoDuplicatesEmptyState => !IsScanning && HasScanned && DuplicateGroups.Count == 0;

    public bool IncludeSubfolders
    {
        get => _includeSubfolders;
        set => SetProperty(ref _includeSubfolders, value);
    }

    public ScanMode SelectedScanMode
    {
        get => _selectedScanMode;
        set
        {
            if (SetProperty(ref _selectedScanMode, value))
            {
                OnPropertyChanged(nameof(IsVisuallySimilarMode));
            }
        }
    }

    public bool IsVisuallySimilarMode => SelectedScanMode == ScanMode.VisuallySimilar;

    public int MaxHammingDistance
    {
        get => _maxHammingDistance;
        set
        {
            var clamped = Math.Clamp(value, 0, 16);
            if (SetProperty(ref _maxHammingDistance, clamped))
            {
                OnPropertyChanged(nameof(SimilarityThresholdLabel));
            }
        }
    }

    public string SimilarityThresholdLabel =>
        $"{PerceptualHasher.SimilarityFromDistance(MaxHammingDistance):0}% (≤{MaxHammingDistance} bits)";

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (SetProperty(ref _isScanning, value))
            {
                OnPropertyChanged(nameof(IsBusy));
                OnPropertyChanged(nameof(ShowOnboardingEmptyState));
                OnPropertyChanged(nameof(ShowNoDuplicatesEmptyState));
                RaiseCommandStates();
            }
        }
    }

    public double ProgressValue
    {
        get => _progressValue;
        private set => SetProperty(ref _progressValue, value);
    }

    public double ProgressMaximum
    {
        get => _progressMaximum;
        private set => SetProperty(ref _progressMaximum, value);
    }

    public bool IsProgressIndeterminate
    {
        get => _isProgressIndeterminate;
        private set => SetProperty(ref _isProgressIndeterminate, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public bool HasScanned
    {
        get => _hasScanned;
        private set
        {
            if (SetProperty(ref _hasScanned, value))
            {
                OnPropertyChanged(nameof(ShowOnboardingEmptyState));
                OnPropertyChanged(nameof(ShowNoDuplicatesEmptyState));
            }
        }
    }

    public int TotalImagesScanned
    {
        get => _totalImagesScanned;
        private set => SetProperty(ref _totalImagesScanned, value);
    }

    public int SkippedCount
    {
        get => _skippedCount;
        private set
        {
            if (SetProperty(ref _skippedCount, value))
            {
                OnPropertyChanged(nameof(HasSkippedFiles));
            }
        }
    }

    public bool HasSkippedFiles => SkippedCount > 0;

    public string ScanDurationText
    {
        get => _scanDurationText;
        private set => SetProperty(ref _scanDurationText, value);
    }

    public DuplicateGroupViewModel? SelectedGroup
    {
        get => _selectedGroup;
        set
        {
            if (SetProperty(ref _selectedGroup, value))
            {
                value?.EnsureAllFileThumbnailsLoaded();
                OnPropertyChanged(nameof(ReferenceFile));
                OnPropertyChanged(nameof(ShowSideBySideComparison));
                SelectedFile = value?.Files.FirstOrDefault();
                _ = LoadReferencePreviewAsync();
            }
        }
    }

    public DuplicateFileViewModel? SelectedFile
    {
        get => _selectedFile;
        set
        {
            if (SetProperty(ref _selectedFile, value))
            {
                OnPropertyChanged(nameof(ShowSideBySideComparison));
                _ = LoadPreviewAsync(value);
                OpenFileCommand.RaiseCanExecuteChanged();
                RevealInExplorerCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public DuplicateFileViewModel? ReferenceFile => SelectedGroup?.Files.FirstOrDefault();

    public BitmapSource? PreviewImage
    {
        get => _previewImage;
        private set => SetProperty(ref _previewImage, value);
    }

    public BitmapSource? ReferencePreviewImage
    {
        get => _referencePreviewImage;
        private set => SetProperty(ref _referencePreviewImage, value);
    }

    public bool CompareWithFirst
    {
        get => _compareWithFirst;
        set
        {
            if (SetProperty(ref _compareWithFirst, value))
            {
                OnPropertyChanged(nameof(ShowSideBySideComparison));
                if (value)
                {
                    _ = LoadReferencePreviewAsync();
                }
            }
        }
    }

    public bool ShowSideBySideComparison =>
        CompareWithFirst
        && ReferenceFile is not null
        && SelectedFile is not null
        && !ReferenceEquals(ReferenceFile, SelectedFile);

    public int TotalGroupCount => DuplicateGroups.Count;

    public int TotalDuplicateFileCount => DuplicateGroups.Sum(g => g.FileCount);

    public string TotalReclaimableDisplay =>
        FileSizeFormatter.FormatBytes(DuplicateGroups.Sum(g => g.ReclaimableSizeBytes));

    public int SelectedForDeletionCount =>
        DuplicateGroups.Sum(g => g.Files.Count(f => f.IsSelectedForDeletion));

    public long SelectedForDeletionBytes =>
        DuplicateGroups.Sum(g => g.Files.Where(f => f.IsSelectedForDeletion).Sum(f => f.FileSize));

    public string SelectedForDeletionDisplay => FileSizeFormatter.FormatBytes(SelectedForDeletionBytes);

    public int GroupsWithAllFilesSelectedCount =>
        DuplicateGroups.Count(g => g.AllFilesSelected);

    public bool HasAllSelectedWarning => GroupsWithAllFilesSelectedCount > 0;

    public string AllSelectedWarningText => GroupsWithAllFilesSelectedCount == 1
        ? "Warning: all copies in 1 group are selected for deletion."
        : $"Warning: all copies in {GroupsWithAllFilesSelectedCount} groups are selected for deletion.";

    public void AddFolders(IEnumerable<string> paths)
    {
        var added = 0;
        foreach (var rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            string normalized;
            try
            {
                normalized = Path.GetFullPath(rawPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (normalized.Length == 2 && normalized[1] == ':')
                {
                    normalized += Path.DirectorySeparatorChar;
                }
            }
            catch
            {
                continue;
            }

            if (!Directory.Exists(normalized))
            {
                continue;
            }

            if (SearchFolders.Any(existing => string.Equals(existing, normalized, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            SearchFolders.Add(normalized);
            added++;
        }

        if (added > 0 && !IsScanning)
        {
            StatusMessage = $"Ready to scan {SearchFolders.Count} folder{(SearchFolders.Count == 1 ? "" : "s")}.";
        }
    }

    public async Task ScanAsync()
    {
        if (SearchFolders.Count == 0 || IsScanning)
        {
            return;
        }

        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();
        var ct = _scanCts.Token;

        IsScanning = true;
        DuplicateGroups.Clear();
        SelectedGroup = null;
        SelectedFile = null;
        PreviewImage = null;
        ReferencePreviewImage = null;
        ProgressValue = 0;
        ProgressMaximum = 100;
        IsProgressIndeterminate = true;
        StatusMessage = "Starting scan...";

        var options = new ScanOptions
        {
            Folders = SearchFolders.ToArray(),
            IncludeSubfolders = IncludeSubfolders,
            Mode = SelectedScanMode,
            MaxHammingDistance = MaxHammingDistance
        };

        var progress = new Progress<ScanProgress>(p =>
        {
            IsProgressIndeterminate = p.IsIndeterminate;
            if (!p.IsIndeterminate && p.TotalCount > 0)
            {
                ProgressMaximum = p.TotalCount;
                ProgressValue = p.ProcessedCount;
                StatusMessage = string.IsNullOrEmpty(p.CurrentFile)
                    ? $"{p.Phase}: {p.ProcessedCount:N0} / {p.TotalCount:N0}"
                    : $"{p.Phase}: {p.ProcessedCount:N0} / {p.TotalCount:N0} — {p.CurrentFile}";
            }
            else if (p.ProcessedCount > 0)
            {
                StatusMessage = $"{p.Phase}: {p.ProcessedCount:N0} images found...";
            }
            else
            {
                StatusMessage = $"{p.Phase}...";
            }
        });

        try
        {
            var result = await _scanner.ScanAsync(options, progress, ct);

            HasScanned = true;
            TotalImagesScanned = result.TotalImagesScanned;
            SkippedCount = result.SkippedOrErrorCount;
            ScanDurationText = result.Elapsed.TotalSeconds < 1
                ? $"{result.Elapsed.TotalMilliseconds:0} ms"
                : $"{result.Elapsed.TotalSeconds:0.0} s";

            foreach (var group in result.Groups)
            {
                var groupVm = new DuplicateGroupViewModel(group, RefreshSelectionStats);
                groupVm.EnsurePreviewThumbnailLoaded();
                DuplicateGroups.Add(groupVm);
            }

            SelectedGroup = DuplicateGroups.FirstOrDefault();

            ProgressMaximum = 100;
            ProgressValue = 100;
            IsProgressIndeterminate = false;

            StatusMessage = DuplicateGroups.Count == 0
                ? $"Scan complete — no duplicate images found among {result.TotalImagesScanned:N0} images."
                : $"Found {result.Groups.Count:N0} duplicate group{(result.Groups.Count == 1 ? "" : "s")} ({result.TotalDuplicateFiles:N0} files, {FileSizeFormatter.FormatBytes(result.TotalReclaimableBytes)} reclaimable) in {ScanDurationText}.";
        }
        catch (OperationCanceledException)
        {
            IsProgressIndeterminate = false;
            ProgressValue = 0;
            StatusMessage = "Scan canceled.";
        }
        catch (Exception ex)
        {
            IsProgressIndeterminate = false;
            ProgressValue = 0;
            StatusMessage = $"Scan failed: {ex.Message}";
            _notifyCallback?.Invoke("Scan Error", ex.Message);
        }
        finally
        {
            IsScanning = false;
            _scanCts?.Dispose();
            _scanCts = null;
        }
    }

    public void AutoSelectKeepOldest()
    {
        ApplyAutoSelection(files => files
            .OrderBy(f => f.LastWriteTime)
            .ThenBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase)
            .First());
        StatusMessage = "Selected duplicates to delete (keeping oldest file in each group).";
    }

    public void AutoSelectKeepNewest()
    {
        ApplyAutoSelection(files => files
            .OrderByDescending(f => f.LastWriteTime)
            .ThenBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase)
            .First());
        StatusMessage = "Selected duplicates to delete (keeping newest file in each group).";
    }

    public void AutoSelectKeepLargest()
    {
        ApplyAutoSelection(files => files
            .OrderByDescending(f => f.PixelArea)
            .ThenByDescending(f => f.FileSize)
            .ThenBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase)
            .First());
        StatusMessage = "Selected duplicates to delete (keeping highest-resolution/largest file in each group).";
    }

    public void ClearSelection()
    {
        foreach (var group in DuplicateGroups)
        {
            foreach (var file in group.Files)
            {
                file.SetSelectionSilently(false);
            }

            group.RecalculateStats();
        }

        RefreshSelectionStats();
        StatusMessage = "Selection cleared.";
    }

    public async Task DeleteSelectedAsync(bool permanent)
    {
        var targets = DuplicateGroups
            .SelectMany(g => g.Files.Where(f => f.IsSelectedForDeletion).Select(f => (Group: g, File: f)))
            .ToList();

        if (targets.Count == 0 || _isDeleting)
        {
            return;
        }

        var totalBytes = targets.Sum(t => t.File.FileSize);
        var actionLabel = permanent ? "permanently delete" : "move to the Recycle Bin";
        var title = permanent ? "Confirm Permanent Deletion" : "Move to Recycle Bin";
        var message = $"Are you sure you want to {actionLabel} {targets.Count:N0} image{(targets.Count == 1 ? "" : "s")} ({FileSizeFormatter.FormatBytes(totalBytes)})?";

        if (HasAllSelectedWarning)
        {
            message += $"\n\n{AllSelectedWarningText} You will lose every copy in those group(s).";
        }

        if (permanent)
        {
            message += "\n\nThis action cannot be undone.";
        }

        if (_confirmCallback is not null && !_confirmCallback(title, message))
        {
            return;
        }

        // Release preview references before deleting
        var targetPaths = targets.Select(t => t.File.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (SelectedFile is not null && targetPaths.Contains(SelectedFile.FullPath))
        {
            PreviewImage = null;
        }

        if (ReferenceFile is not null && targetPaths.Contains(ReferenceFile.FullPath))
        {
            ReferencePreviewImage = null;
        }

        _isDeleting = true;
        RaiseCommandStates();
        StatusMessage = permanent ? "Deleting selected files..." : "Moving selected files to Recycle Bin...";

        var deletedSet = new HashSet<DuplicateFileViewModel>();
        var failures = new List<(string Path, string Error)>();
        long freedBytes = 0;

        try
        {
            await Task.Run(() =>
            {
                foreach (var (_, file) in targets)
                {
                    try
                    {
                        if (permanent)
                        {
                            FileDeletionService.DeletePermanently(file.FullPath);
                        }
                        else
                        {
                            FileDeletionService.MoveToRecycleBin(file.FullPath);
                        }

                        deletedSet.Add(file);
                        freedBytes += file.FileSize;
                    }
                    catch (Exception ex)
                    {
                        failures.Add((file.FullPath, ex.Message));
                    }
                }
            });

            var groupsToRemove = new List<DuplicateGroupViewModel>();
            foreach (var group in DuplicateGroups)
            {
                var toRemove = group.Files.Where(deletedSet.Contains).ToList();
                foreach (var file in toRemove)
                {
                    group.Files.Remove(file);
                }

                if (group.Files.Count < 2)
                {
                    groupsToRemove.Add(group);
                }
                else
                {
                    group.RecalculateStats();
                    group.RefreshPreviewThumbnail();
                }
            }

            foreach (var group in groupsToRemove)
            {
                DuplicateGroups.Remove(group);
            }

            // Renumber remaining groups cleanly
            for (var i = 0; i < DuplicateGroups.Count; i++)
            {
                DuplicateGroups[i].GroupNumber = i + 1;
            }

            if (SelectedGroup is not null && !DuplicateGroups.Contains(SelectedGroup))
            {
                SelectedGroup = DuplicateGroups.FirstOrDefault();
            }
            else if (SelectedGroup is not null && SelectedFile is not null && !SelectedGroup.Files.Contains(SelectedFile))
            {
                SelectedFile = SelectedGroup.Files.FirstOrDefault();
                _ = LoadReferencePreviewAsync();
            }

            RefreshSummaryStats();
            RefreshSelectionStats();

            var verb = permanent ? "Deleted" : "Moved to Recycle Bin";
            StatusMessage = failures.Count == 0
                ? $"{verb} {deletedSet.Count:N0} file{(deletedSet.Count == 1 ? "" : "s")} ({FileSizeFormatter.FormatBytes(freedBytes)} freed)."
                : $"{verb} {deletedSet.Count:N0} file{(deletedSet.Count == 1 ? "" : "s")}; {failures.Count:N0} failed.";

            if (failures.Count > 0)
            {
                var preview = string.Join("\n", failures.Take(5).Select(f => $"• {Path.GetFileName(f.Path)}: {f.Error}"));
                if (failures.Count > 5)
                {
                    preview += $"\n...and {failures.Count - 5} more.";
                }

                _notifyCallback?.Invoke("Some Files Could Not Be Deleted", preview);
            }
        }
        finally
        {
            _isDeleting = false;
            RaiseCommandStates();
        }
    }

    private void ApplyAutoSelection(Func<ObservableCollection<DuplicateFileViewModel>, DuplicateFileViewModel> keeperSelector)
    {
        foreach (var group in DuplicateGroups)
        {
            if (group.Files.Count == 0)
            {
                continue;
            }

            var keeper = keeperSelector(group.Files);
            foreach (var file in group.Files)
            {
                file.SetSelectionSilently(!ReferenceEquals(file, keeper));
            }

            group.RecalculateStats();
        }

        RefreshSelectionStats();
    }

    private void AddFoldersViaPicker()
    {
        var picked = _pickFoldersCallback?.Invoke();
        if (picked is { Count: > 0 })
        {
            AddFolders(picked);
        }
    }

    private void RemoveFolder(string? folder)
    {
        if (string.IsNullOrEmpty(folder))
        {
            return;
        }

        SearchFolders.Remove(folder);
        StatusMessage = SearchFolders.Count == 0
            ? "Add one or more folders to begin searching for duplicate images."
            : $"Ready to scan {SearchFolders.Count} folder{(SearchFolders.Count == 1 ? "" : "s")}.";
    }

    private void ClearFolders()
    {
        SearchFolders.Clear();
        StatusMessage = "Add one or more folders to begin searching for duplicate images.";
    }

    private void CancelScan()
    {
        _scanCts?.Cancel();
        StatusMessage = "Canceling scan...";
    }

    private async Task LoadPreviewAsync(DuplicateFileViewModel? file)
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;

        if (file is null)
        {
            PreviewImage = null;
            return;
        }

        var cts = new CancellationTokenSource();
        _previewCts = cts;

        var loaded = await ThumbnailLoader.LoadThumbnailAsync(file.FullPath, 960, cts.Token);
        if (!cts.IsCancellationRequested && ReferenceEquals(SelectedFile, file))
        {
            PreviewImage = loaded;
        }
    }

    private async Task LoadReferencePreviewAsync()
    {
        _referencePreviewCts?.Cancel();
        _referencePreviewCts?.Dispose();
        _referencePreviewCts = null;

        var reference = ReferenceFile;
        if (!CompareWithFirst || reference is null)
        {
            ReferencePreviewImage = null;
            return;
        }

        var cts = new CancellationTokenSource();
        _referencePreviewCts = cts;

        var loaded = await ThumbnailLoader.LoadThumbnailAsync(reference.FullPath, 720, cts.Token);
        if (!cts.IsCancellationRequested && ReferenceEquals(ReferenceFile, reference))
        {
            ReferencePreviewImage = loaded;
        }
    }

    private void RefreshSummaryStats()
    {
        OnPropertyChanged(nameof(TotalGroupCount));
        OnPropertyChanged(nameof(TotalDuplicateFileCount));
        OnPropertyChanged(nameof(TotalReclaimableDisplay));
        RaiseCommandStates();
    }

    private void RefreshSelectionStats()
    {
        OnPropertyChanged(nameof(SelectedForDeletionCount));
        OnPropertyChanged(nameof(SelectedForDeletionBytes));
        OnPropertyChanged(nameof(SelectedForDeletionDisplay));
        OnPropertyChanged(nameof(GroupsWithAllFilesSelectedCount));
        OnPropertyChanged(nameof(HasAllSelectedWarning));
        OnPropertyChanged(nameof(AllSelectedWarningText));
        RaiseCommandStates();
    }

    private void RaiseCommandStates()
    {
        AddFoldersCommand.RaiseCanExecuteChanged();
        RemoveFolderCommand.RaiseCanExecuteChanged();
        ClearFoldersCommand.RaiseCanExecuteChanged();
        ScanCommand.RaiseCanExecuteChanged();
        CancelScanCommand.RaiseCanExecuteChanged();
        AutoSelectKeepOldestCommand.RaiseCanExecuteChanged();
        AutoSelectKeepNewestCommand.RaiseCanExecuteChanged();
        AutoSelectKeepLargestCommand.RaiseCanExecuteChanged();
        ClearSelectionCommand.RaiseCanExecuteChanged();
        DeleteToRecycleBinCommand.RaiseCanExecuteChanged();
        DeletePermanentlyCommand.RaiseCanExecuteChanged();
    }
}

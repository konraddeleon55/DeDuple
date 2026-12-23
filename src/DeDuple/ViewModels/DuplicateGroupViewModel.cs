using System.Collections.ObjectModel;
using System.Windows.Media.Imaging;
using DeDuple.Converters;
using DeDuple.Models;
using DeDuple.Services;

namespace DeDuple.ViewModels;

public sealed class DuplicateGroupViewModel : ObservableObject
{
    private readonly Action? _onSelectionChanged;
    private int _groupNumber;
    private double _similarityPercent;
    private BitmapSource? _previewThumbnail;
    private bool _thumbnailRequested;

    public DuplicateGroupViewModel(DuplicateGroup model, Action? onSelectionChanged = null)
        : this(
            groupKey: model is not null
                ? $"group-{model.GroupNumber}"
                : throw new ArgumentNullException(nameof(model)),
            groupNumber: model.GroupNumber,
            matchMode: model.MatchMode,
            similarityPercent: model.SimilarityPercent,
            files: model.Files,
            onSelectionChanged: onSelectionChanged)
    {
    }

    public DuplicateGroupViewModel(
        string groupKey,
        int groupNumber,
        ScanMode matchMode,
        double similarityPercent,
        IReadOnlyList<ImageFileInfo> files,
        Action? onSelectionChanged = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupKey);
        ArgumentNullException.ThrowIfNull(files);

        GroupKey = groupKey;
        _groupNumber = groupNumber;
        MatchMode = matchMode;
        _similarityPercent = similarityPercent;
        _onSelectionChanged = onSelectionChanged;

        Files = new ObservableCollection<DuplicateFileViewModel>(
            files.Select(CreateFileViewModel));

        UpdateOriginalMarkers();
        HookFirstFileThumbnail();
    }

    public string GroupKey { get; }

    public int GroupNumber
    {
        get => _groupNumber;
        set
        {
            if (SetProperty(ref _groupNumber, value))
            {
                OnPropertyChanged(nameof(HeaderTitle));
            }
        }
    }

    public ScanMode MatchMode { get; }

    public double SimilarityPercent
    {
        get => _similarityPercent;
        private set
        {
            if (SetProperty(ref _similarityPercent, value))
            {
                OnPropertyChanged(nameof(MatchSummary));
            }
        }
    }

    public ObservableCollection<DuplicateFileViewModel> Files { get; }

    public string HeaderTitle => $"Group #{GroupNumber}";

    public bool IsVisuallySimilar => MatchMode == ScanMode.VisuallySimilar;

    public string MatchSummary => MatchMode == ScanMode.ExactHash
        ? "Exact match"
        : $"{SimilarityPercent:0.#}% similar";

    public int FileCount => Files.Count;

    public string FileCountDisplay => Files.Count == 1 ? "1 file" : $"{Files.Count} files";

    public long TotalSizeBytes => Files.Sum(f => f.FileSize);

    public long ReclaimableSizeBytes => Files.Count > 1
        ? TotalSizeBytes - Files.Max(f => f.FileSize)
        : 0;

    public string ReclaimableSizeDisplay => FileSizeFormatter.FormatBytes(ReclaimableSizeBytes);

    public int SelectedCount => Files.Count(f => f.IsSelectedForDeletion);

    public bool HasSelection => SelectedCount > 0;

    public bool AllFilesSelected => Files.Count > 0 && Files.All(f => f.IsSelectedForDeletion);

    public BitmapSource? PreviewThumbnail
    {
        get => _previewThumbnail;
        private set => SetProperty(ref _previewThumbnail, value);
    }

    public void UpdateFromStream(IReadOnlyList<ImageFileInfo> latestFiles, double similarityPercent)
    {
        SimilarityPercent = similarityPercent;

        var existingByPath = new Dictionary<string, DuplicateFileViewModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var existing in Files)
        {
            existingByPath[existing.FullPath] = existing;
        }

        var addedAny = false;
        foreach (var file in latestFiles)
        {
            if (existingByPath.TryGetValue(file.FullPath, out var existingVm))
            {
                existingVm.Model.SimilarityPercent = file.SimilarityPercent;
                existingVm.RefreshSimilarity();
            }
            else
            {
                var vm = CreateFileViewModel(file);
                Files.Add(vm);
                existingByPath[file.FullPath] = vm;
                addedAny = true;
            }
        }

        if (addedAny && Files.Count > 0 && !_thumbnailRequested)
        {
            HookFirstFileThumbnail();
        }

        EnsurePreviewThumbnailLoaded();
        RecalculateStats();
    }

    public void EnsurePreviewThumbnailLoaded()
    {
        if (_thumbnailRequested || Files.Count == 0)
        {
            return;
        }

        _thumbnailRequested = true;
        var first = Files[0];
        first.EnsureThumbnailLoaded();
        PreviewThumbnail = first.Thumbnail;
    }

    public void EnsureAllFileThumbnailsLoaded()
    {
        foreach (var file in Files)
        {
            file.EnsureThumbnailLoaded();
        }
    }

    public void RefreshPreviewThumbnail()
    {
        if (Files.Count == 0)
        {
            PreviewThumbnail = null;
            return;
        }

        var first = Files[0];
        first.EnsureThumbnailLoaded();
        PreviewThumbnail = first.Thumbnail;
    }

    public DuplicateFileViewModel? ResolveOriginalFile()
    {
        var uncheckedFiles = Files.Where(f => !f.IsSelectedForDeletion).ToList();
        if (uncheckedFiles.Count == 0)
        {
            return null;
        }

        var originalModel = FileOrganizerService.PickOriginal(uncheckedFiles.Select(f => f.Model));
        return uncheckedFiles.First(f => ReferenceEquals(f.Model, originalModel));
    }

    public void UpdateOriginalMarkers()
    {
        var original = ResolveOriginalFile();
        foreach (var file in Files)
        {
            file.IsOriginal = ReferenceEquals(file, original);
        }
    }

    public void RecalculateStats()
    {
        UpdateOriginalMarkers();
        OnPropertyChanged(nameof(FileCount));
        OnPropertyChanged(nameof(FileCountDisplay));
        OnPropertyChanged(nameof(TotalSizeBytes));
        OnPropertyChanged(nameof(ReclaimableSizeBytes));
        OnPropertyChanged(nameof(ReclaimableSizeDisplay));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(AllFilesSelected));
    }

    private DuplicateFileViewModel CreateFileViewModel(ImageFileInfo model) =>
        new(model, MatchMode, () =>
        {
            RecalculateStats();
            _onSelectionChanged?.Invoke();
        });

    private void HookFirstFileThumbnail()
    {
        if (Files.Count == 0)
        {
            return;
        }

        var first = Files[0];
        first.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(DuplicateFileViewModel.Thumbnail)
                && Files.Count > 0
                && ReferenceEquals(Files[0], first))
            {
                PreviewThumbnail = first.Thumbnail;
            }
        };
    }
}

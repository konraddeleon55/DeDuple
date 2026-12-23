using System.Collections.ObjectModel;
using System.Windows.Media.Imaging;
using DeDuple.Converters;
using DeDuple.Models;

namespace DeDuple.ViewModels;

public sealed class DuplicateGroupViewModel : ObservableObject
{
    private int _groupNumber;
    private BitmapSource? _previewThumbnail;
    private bool _thumbnailRequested;

    public DuplicateGroupViewModel(DuplicateGroup model, Action? onSelectionChanged = null)
    {
        ArgumentNullException.ThrowIfNull(model);

        _groupNumber = model.GroupNumber;
        MatchMode = model.MatchMode;
        SimilarityPercent = model.SimilarityPercent;

        Files = new ObservableCollection<DuplicateFileViewModel>(
            model.Files.Select(f => new DuplicateFileViewModel(f, model.MatchMode, () =>
            {
                RecalculateStats();
                onSelectionChanged?.Invoke();
            })));

        HookFirstFileThumbnail();
    }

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

    public double SimilarityPercent { get; }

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

    public void RecalculateStats()
    {
        OnPropertyChanged(nameof(FileCount));
        OnPropertyChanged(nameof(FileCountDisplay));
        OnPropertyChanged(nameof(TotalSizeBytes));
        OnPropertyChanged(nameof(ReclaimableSizeBytes));
        OnPropertyChanged(nameof(ReclaimableSizeDisplay));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(AllFilesSelected));
    }

    private void HookFirstFileThumbnail()
    {
        if (Files.Count == 0)
        {
            return;
        }

        var first = Files[0];
        first.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(DuplicateFileViewModel.Thumbnail) && Files.Count > 0 && ReferenceEquals(Files[0], first))
            {
                PreviewThumbnail = first.Thumbnail;
            }
        };
    }
}

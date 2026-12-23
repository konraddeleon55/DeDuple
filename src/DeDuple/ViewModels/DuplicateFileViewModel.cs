using System.Windows.Media.Imaging;
using DeDuple.Converters;
using DeDuple.Models;
using DeDuple.Services;

namespace DeDuple.ViewModels;

public sealed class DuplicateFileViewModel : ObservableObject
{
    private readonly Action? _onSelectionChanged;
    private bool _isSelectedForDeletion;
    private bool _isOriginal;
    private BitmapSource? _thumbnail;
    private bool _thumbnailLoadStarted;

    public DuplicateFileViewModel(ImageFileInfo model, ScanMode matchMode, Action? onSelectionChanged = null)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        MatchMode = matchMode;
        _onSelectionChanged = onSelectionChanged;
    }

    public ImageFileInfo Model { get; }

    public ScanMode MatchMode { get; }

    public string FullPath => Model.FullPath;

    public string FileName => Model.FileName;

    public string DirectoryPath => Model.DirectoryPath;

    public long FileSize => Model.FileSize;

    public string FileSizeDisplay => FileSizeFormatter.FormatBytes(Model.FileSize);

    public int PixelWidth => Model.PixelWidth;

    public int PixelHeight => Model.PixelHeight;

    public long PixelArea => (long)Model.PixelWidth * Model.PixelHeight;

    public string ResolutionDisplay => Model.ResolutionDisplay;

    public DateTime CreationTime => Model.CreationTime;

    public DateTime LastWriteTime => Model.LastWriteTime;

    public string ModifiedDisplay => Model.LastWriteTime.ToString("yyyy-MM-dd HH:mm");

    public string CreatedDisplay => Model.CreationTime.ToString("yyyy-MM-dd HH:mm");

    public string Sha256Display => string.IsNullOrEmpty(Model.Sha256Hash) ? "—" : Model.Sha256Hash;

    public double SimilarityPercent => Model.SimilarityPercent;

    public string SimilarityDisplay => MatchMode == ScanMode.ExactHash
        ? "100% (exact)"
        : $"{Model.SimilarityPercent:0.#}%";

    public string MatchBadgeText => MatchMode == ScanMode.ExactHash
        ? "Exact"
        : $"{Model.SimilarityPercent:0.#}%";

    public bool IsSelectedForDeletion
    {
        get => _isSelectedForDeletion;
        set
        {
            if (SetProperty(ref _isSelectedForDeletion, value))
            {
                _onSelectionChanged?.Invoke();
            }
        }
    }

    public bool IsOriginal
    {
        get => _isOriginal;
        set => SetProperty(ref _isOriginal, value);
    }

    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        private set => SetProperty(ref _thumbnail, value);
    }

    public void RefreshSimilarity()
    {
        OnPropertyChanged(nameof(SimilarityPercent));
        OnPropertyChanged(nameof(SimilarityDisplay));
        OnPropertyChanged(nameof(MatchBadgeText));
    }

    public void SetSelectionSilently(bool isSelected)
    {
        SetProperty(ref _isSelectedForDeletion, isSelected, nameof(IsSelectedForDeletion));
    }

    public void EnsureThumbnailLoaded()
    {
        if (_thumbnailLoadStarted)
        {
            return;
        }

        _thumbnailLoadStarted = true;
        _ = LoadThumbnailAsync();
    }

    private async Task LoadThumbnailAsync()
    {
        var loaded = await ThumbnailLoader.LoadThumbnailAsync(FullPath, 140);
        if (loaded is not null)
        {
            Thumbnail = loaded;
        }
    }
}

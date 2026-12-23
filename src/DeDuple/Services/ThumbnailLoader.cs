using System.IO;
using System.Windows.Media.Imaging;

namespace DeDuple.Services;

public static class ThumbnailLoader
{
    private static readonly SemaphoreSlim DecodeSemaphore = new(4, 4);

    public static async Task<BitmapSource?> LoadThumbnailAsync(
        string path,
        int decodePixelWidth,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var acquired = false;
        try
        {
            await DecodeSemaphore.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;

            return await Task.Run<BitmapSource?>(() =>
            {
                if (ct.IsCancellationRequested || !File.Exists(path))
                {
                    return null;
                }

                try
                {
                    using var stream = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        bufferSize: 32_768);

                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                    if (decodePixelWidth > 0)
                    {
                        bitmap.DecodePixelWidth = decodePixelWidth;
                    }

                    bitmap.StreamSource = stream;
                    bitmap.EndInit();
                    bitmap.Freeze();

                    return ct.IsCancellationRequested ? null : bitmap;
                }
                catch
                {
                    return null;
                }
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            if (acquired)
            {
                DecodeSemaphore.Release();
            }
        }
    }
}

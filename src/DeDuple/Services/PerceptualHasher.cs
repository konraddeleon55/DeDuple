using System.IO;
using System.Numerics;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeDuple.Services;

public readonly record struct ImageVisualSignature(ulong DHash, byte MeanLuma, int Width, int Height);

public static class PerceptualHasher
{
    private const int SampleWidth = 9;
    private const int SampleHeight = 8;
    private const int MaxMeanLumaDifference = 40;
    private const double MaxAspectRatioFactor = 1.25;

    public static ImageVisualSignature ComputeSignature(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 32_768,
            options: FileOptions.SequentialScan);

        var decoder = BitmapDecoder.Create(
            stream,
            BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.OnLoad);

        if (decoder.Frames.Count == 0)
        {
            throw new InvalidDataException("Image file contains no frames.");
        }

        var frame = decoder.Frames[0];
        var originalWidth = frame.PixelWidth;
        var originalHeight = frame.PixelHeight;
        if (originalWidth <= 0 || originalHeight <= 0)
        {
            throw new InvalidDataException("Image has invalid dimensions.");
        }

        var scaleX = (double)SampleWidth / originalWidth;
        var scaleY = (double)SampleHeight / originalHeight;
        var transformed = new TransformedBitmap(frame, new ScaleTransform(scaleX, scaleY));
        var gray = new FormatConvertedBitmap(transformed, PixelFormats.Gray8, null, 0);

        var actualWidth = gray.PixelWidth;
        var actualHeight = gray.PixelHeight;
        if (actualWidth <= 0 || actualHeight <= 0)
        {
            throw new InvalidDataException("Failed to scale image for visual hashing.");
        }

        var rawPixels = new byte[actualWidth * actualHeight];
        gray.CopyPixels(rawPixels, actualWidth, 0);

        Span<byte> grid = stackalloc byte[SampleWidth * SampleHeight];
        if (actualWidth == SampleWidth && actualHeight == SampleHeight)
        {
            rawPixels.CopyTo(grid);
        }
        else
        {
            ResampleBilinear(rawPixels, actualWidth, actualHeight, grid, SampleWidth, SampleHeight);
        }

        var lumaSum = 0;
        for (var i = 0; i < grid.Length; i++)
        {
            lumaSum += grid[i];
        }

        var meanLuma = (byte)(lumaSum / grid.Length);

        ulong dHash = 0;
        var bitIndex = 0;
        for (var y = 0; y < SampleHeight; y++)
        {
            var rowOffset = y * SampleWidth;
            for (var x = 0; x < SampleWidth - 1; x++)
            {
                if (grid[rowOffset + x] > grid[rowOffset + x + 1])
                {
                    dHash |= 1UL << bitIndex;
                }

                bitIndex++;
            }
        }

        return new ImageVisualSignature(dHash, meanLuma, originalWidth, originalHeight);
    }

    public static (int Width, int Height) ReadDimensions(string path)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 16_384);

            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.DelayCreation,
                BitmapCacheOption.None);

            if (decoder.Frames.Count == 0)
            {
                return (0, 0);
            }

            var frame = decoder.Frames[0];
            return (frame.PixelWidth, frame.PixelHeight);
        }
        catch
        {
            return (0, 0);
        }
    }

    public static int HammingDistance(ulong a, ulong b) => BitOperations.PopCount(a ^ b);

    public static double SimilarityFromDistance(int distance) =>
        Math.Round(Math.Clamp(1.0 - (distance / 64.0), 0.0, 1.0) * 100.0, 1);

    public static bool AreVisuallyCompatible(
        ImageVisualSignature a,
        ImageVisualSignature b,
        int maxHammingDistance)
    {
        if (HammingDistance(a.DHash, b.DHash) > maxHammingDistance)
        {
            return false;
        }

        if (Math.Abs(a.MeanLuma - b.MeanLuma) > MaxMeanLumaDifference)
        {
            return false;
        }

        if (a.Width <= 0 || a.Height <= 0 || b.Width <= 0 || b.Height <= 0)
        {
            return false;
        }

        var arA = (double)a.Width / a.Height;
        var arB = (double)b.Width / b.Height;
        var ratio = arA > arB ? arA / arB : arB / arA;
        return ratio <= MaxAspectRatioFactor;
    }

    private static void ResampleBilinear(
        byte[] src,
        int srcW,
        int srcH,
        Span<byte> dst,
        int dstW,
        int dstH)
    {
        for (var y = 0; y < dstH; y++)
        {
            var srcY = dstH == 1 ? 0.0 : y * (srcH - 1.0) / (dstH - 1.0);
            var y0 = (int)Math.Floor(srcY);
            var y1 = Math.Min(y0 + 1, srcH - 1);
            var fy = srcY - y0;

            for (var x = 0; x < dstW; x++)
            {
                var srcX = dstW == 1 ? 0.0 : x * (srcW - 1.0) / (dstW - 1.0);
                var x0 = (int)Math.Floor(srcX);
                var x1 = Math.Min(x0 + 1, srcW - 1);
                var fx = srcX - x0;

                var p00 = src[y0 * srcW + x0];
                var p10 = src[y0 * srcW + x1];
                var p01 = src[y1 * srcW + x0];
                var p11 = src[y1 * srcW + x1];

                var top = p00 + (p10 - p00) * fx;
                var bottom = p01 + (p11 - p01) * fx;
                var value = top + (bottom - top) * fy;

                dst[y * dstW + x] = (byte)Math.Clamp((int)Math.Round(value), 0, 255);
            }
        }
    }
}

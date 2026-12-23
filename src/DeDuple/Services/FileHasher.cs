using System.IO;
using System.Security.Cryptography;

namespace DeDuple.Services;

public static class FileHasher
{
    private const int PartialChunkSize = 65_536;
    private const int PartialHashThreshold = PartialChunkSize * 2;
    private const int StreamBufferSize = 81_920;

    public static async Task<string> ComputePartialHashAsync(string path, long fileSize, CancellationToken ct = default)
    {
        if (fileSize <= PartialHashThreshold)
        {
            return await ComputeFullHashAsync(path, ct).ConfigureAwait(false);
        }

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: PartialChunkSize,
            options: FileOptions.Asynchronous);

        var buffer = new byte[PartialHashThreshold];

        var headRead = await ReadExactUpToAsync(stream, buffer.AsMemory(0, PartialChunkSize), ct).ConfigureAwait(false);

        stream.Seek(-PartialChunkSize, SeekOrigin.End);
        var tailRead = await ReadExactUpToAsync(stream, buffer.AsMemory(headRead, PartialChunkSize), ct).ConfigureAwait(false);

        var hash = SHA256.HashData(buffer.AsSpan(0, headRead + tailRead));
        return Convert.ToHexStringLower(hash);
    }

    public static async Task<string> ComputeFullHashAsync(string path, CancellationToken ct = default)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: StreamBufferSize,
            options: FileOptions.SequentialScan | FileOptions.Asynchronous);

        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static async Task<int> ReadExactUpToAsync(Stream stream, Memory<byte> destination, CancellationToken ct)
    {
        var totalRead = 0;
        while (totalRead < destination.Length)
        {
            var read = await stream.ReadAsync(destination[totalRead..], ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        return totalRead;
    }
}

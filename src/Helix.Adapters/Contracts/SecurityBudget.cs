using Helix;

namespace Helix.Adapters.Contracts;

/// <summary>Shared, thread-safe resource accounting for one invocation.</summary>
public sealed class SecurityBudget
{
    private readonly ZipBombLimits _limits;
    private readonly int _maxPagePixels;
    private readonly int _maxPages;
    private long _uncompressed;
    private long _decodedPixels;
    private int _entries;

    public SecurityBudget(HelixConfiguration configuration)
    {
        _limits = configuration.Limits;
        _maxPagePixels = configuration.MaxPagePixels;
        _maxPages = configuration.MaxPages;
    }

    public ZipBombLimits Limits => _limits;
    public int MaxPagePixels => _maxPagePixels;
    public long UncompressedBytes => Interlocked.Read(ref _uncompressed);

    public void CheckInput(long bytes)
    {
        if (bytes > _limits.MaxCompressedBytes)
            Reject($"Input size exceeds the limit of {_limits.MaxCompressedBytes} bytes.");
    }

    public void CheckDepth(int depth)
    {
        if (depth > _limits.MaxNestingDepth)
            Reject($"Nesting depth exceeds the limit of {_limits.MaxNestingDepth}.");
    }

    public void AddEntries(int count = 1)
    {
        if (count < 0 || Interlocked.Add(ref _entries, count) > _limits.MaxEntryCount)
            Reject($"Entry count exceeds the limit of {_limits.MaxEntryCount}.");
    }

    public void AddUncompressed(long bytes)
    {
        if (bytes < 0 || Interlocked.Add(ref _uncompressed, bytes) > _limits.MaxUncompressedBytes)
            Reject($"Uncompressed size exceeds the limit of {_limits.MaxUncompressedBytes} bytes.");
    }

    public void CheckRatio(long compressed, long uncompressed)
    {
        if (uncompressed <= 0) return;
        if (uncompressed / (double)Math.Max(1, compressed) > _limits.MaxExpansionRatio)
            Reject($"Expansion ratio exceeds the limit of {_limits.MaxExpansionRatio}.");
    }

    public void CheckPages(int count)
    {
        if (count < 1)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "Document contains no pages.");
        if (count > _maxPages)
            Reject($"Page count exceeds the limit of {_maxPages}.");
    }

    public void CheckImage(long width, long height)
    {
        if (width <= 0 || height <= 0 || width > int.MaxValue || height > int.MaxValue)
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "Image has invalid dimensions.");
        if (width > _maxPagePixels || height > _maxPagePixels || width * height > _maxPagePixels)
            Reject($"Image dimensions {width} x {height} exceed the limit of {_maxPagePixels} pixels.");
    }

    public void AddImage(long width, long height)
    {
        CheckImage(width, height);
        var aggregateLimit = (long)_maxPagePixels * Math.Max(1, Math.Min(_maxPages, 100));
        if (Interlocked.Add(ref _decodedPixels, width * height) > aggregateLimit)
            Reject("Aggregate image dimensions exceed the document limit.");
    }

    public async Task<byte[]> ReadBoundedAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            CheckInput(output.Length + read);
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static void Reject(string message) =>
        throw new HelixException(HelixErrorKind.ZipBombRejection, message);
}

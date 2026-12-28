using Helix;
using Helix.Adapters.Contracts;

namespace Helix.Adapters.Runtime;

/// <summary>Bounded per-invocation pool for pixel buffers.</summary>
public sealed class BufferPool : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<int, Stack<byte[]>> _buckets = [];
    private readonly long _capacity;
    private long _cached;
    private int _outstanding;
    private bool _disposed;

    public BufferPool(long capacity = 64L * 1024 * 1024) => _capacity = capacity;

    public int Outstanding
    {
        get { lock (_gate) return _outstanding; }
    }

    public byte[] Rent(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        var size = BucketSize(length);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _outstanding++;
            if (_buckets.TryGetValue(size, out var stack) && stack.Count > 0)
            {
                var buffer = stack.Pop();
                _cached -= buffer.Length;
                return buffer;
            }
        }
        try
        {
            return GC.AllocateUninitializedArray<byte>(size);
        }
        catch
        {
            lock (_gate) _outstanding--;
            throw;
        }
    }

    public void Return(byte[] buffer)
    {
        lock (_gate)
        {
            _outstanding--;
            if (_disposed || _cached + buffer.Length > _capacity)
                return;
            if (!_buckets.TryGetValue(buffer.Length, out var stack))
            {
                stack = new Stack<byte[]>();
                _buckets.Add(buffer.Length, stack);
            }
            stack.Push(buffer);
            _cached += buffer.Length;
        }
    }

    private static int BucketSize(int length)
    {
        const int quantum = 64 * 1024;
        var rounded = ((long)length + quantum - 1) / quantum * quantum;
        if (rounded > Array.MaxLength)
            throw new HelixException(HelixErrorKind.ZipBombRejection, "Image buffer exceeds the maximum supported size.");
        return (int)rounded;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _buckets.Clear();
            _cached = 0;
        }
    }
}

/// <summary>Reference-counted, tightly packed BGRA image.</summary>
public sealed class Raster : IDisposable
{
    private readonly BufferPool _pool;
    private int _references = 1;

    private Raster(BufferPool pool, int width, int height, bool clear)
    {
        if (width <= 0 || height <= 0)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "Image dimensions must be positive.");
        var length = (long)width * height * 4;
        if (length > Array.MaxLength)
            throw new HelixException(HelixErrorKind.ZipBombRejection, "Image dimensions exceed the maximum supported size.");
        _pool = pool;
        Width = width;
        Height = height;
        Data = pool.Rent((int)length);
        if (clear)
            Data.AsSpan(0, (int)length).Fill(255);
    }

    public int Width { get; }
    public int Height { get; }
    public int Stride => Width * 4;
    public int Length => checked(Width * Height * 4);
    public byte[] Data { get; }

    public Span<byte> Pixels
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _references) <= 0, this);
            return Data.AsSpan(0, Length);
        }
    }

    public Span<byte> Row(int y) => Pixels.Slice(y * Stride, Stride);

    public static Raster Create(BufferPool pool, int width, int height, bool clear = true) =>
        new(pool, width, height, clear);

    public Raster Sibling(int width, int height, bool clear = true) => Create(_pool, width, height, clear);
    public BufferPool Pool => _pool;

    public Raster Retain()
    {
        while (true)
        {
            var current = Volatile.Read(ref _references);
            ObjectDisposedException.ThrowIf(current <= 0, this);
            if (Interlocked.CompareExchange(ref _references, current + 1, current) == current)
                return this;
        }
    }

    public Raster Clone()
    {
        var copy = Sibling(Width, Height, false);
        Pixels.CopyTo(copy.Pixels);
        return copy;
    }

    public Raster Crop(BoundingBox bounds)
    {
        var left = Math.Clamp((int)Math.Floor(bounds.X), 0, Width - 1);
        var top = Math.Clamp((int)Math.Floor(bounds.Y), 0, Height - 1);
        var right = Math.Clamp((int)Math.Ceiling(bounds.Right), left + 1, Width);
        var bottom = Math.Clamp((int)Math.Ceiling(bounds.Bottom), top + 1, Height);
        var crop = Sibling(right - left, bottom - top, false);
        for (var y = top; y < bottom; y++)
            Row(y).Slice(left * 4, crop.Stride).CopyTo(crop.Row(y - top));
        return crop;
    }

    public void Dispose()
    {
        var remaining = Interlocked.Decrement(ref _references);
        if (remaining == 0)
            _pool.Return(Data);
        else if (remaining < 0)
            throw new ObjectDisposedException(nameof(Raster));
    }
}

using BitMiracle.LibTiff.Classic;
using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Runtime;

namespace Helix.Adapters.Imaging.Decoders;

internal static class TiffDecoder
{
    private static readonly object HandlerGate = new();
    private static bool _handlerInstalled;

    public static IReadOnlyList<TiffPageHeader> Validate(ReadOnlySpan<byte> data, SecurityBudget budget)
    {
        var pages = TiffDirectory.ReadPages(data);
        budget.CheckPages(pages.Count);
        foreach (var page in pages)
        {
            TiffDirectory.EnsureSupported(page);
            budget.AddEntries();
            var (width, height) = Orientation.OrientedSize(page.Width, page.Height, page.Orientation);
            budget.AddImage(width, height);
        }
        return pages;
    }

    public static Raster DecodePage(
        byte[] data,
        int pageIndex,
        BufferPool pool,
        IPixelKernels kernels,
        ExecutionRuntime runtime,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        InstallHandler();
        using var stream = new MemoryStream(data, writable: false);
        using var tiff = Tiff.ClientOpen("helix-tiff", "r", stream, new MemoryTiffStream())
            ?? throw new HelixException(HelixErrorKind.UnsupportedFormat, "TIFF container could not be opened.");

        var pages = TiffDirectory.ReadPages(data);
        if ((uint)pageIndex >= (uint)pages.Count)
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "TIFF page index is out of range.");

        var header = pages[pageIndex];
        if (!tiff.SetDirectory((short)header.Directory))
            throw new HelixException(HelixErrorKind.UnsupportedFormat, "TIFF directory could not be selected.");

        var width = header.Width;
        var height = header.Height;
        var rasterBuffer = new int[checked(width * height)];
        try
        {
            if (!tiff.ReadRGBAImageOriented(width, height, rasterBuffer, BitMiracle.LibTiff.Classic.Orientation.TOPLEFT, true))
                throw new HelixException(HelixErrorKind.UnsupportedFormat, "TIFF page could not be decoded.");
        }
        catch (Exception ex) when (ex is OverflowException or ArgumentException or InvalidOperationException)
        {
            throw new HelixException(HelixErrorKind.ContentDisarmRejection, "TIFF page could not be decoded.", ex);
        }

        var raster = Raster.Create(pool, width, height, false);
        try
        {
            runtime.ForRows(width, height, cancellationToken, (start, end) =>
            {
                for (var y = start; y < end; y++)
                {
                    var row = raster.Row(y);
                    var src = y * width;
                    for (var x = 0; x < width; x++)
                    {
                        var packed = rasterBuffer[src + x];
                        var i = x * 4;
                        row[i] = (byte)((packed >> 16) & 0xFF);
                        row[i + 1] = (byte)((packed >> 8) & 0xFF);
                        row[i + 2] = (byte)(packed & 0xFF);
                        row[i + 3] = (byte)((packed >> 24) & 0xFF);
                    }
                }
            });
            RasterBridge.Composite(raster, kernels, runtime, cancellationToken);
            return Orientation.Apply(raster, header.Orientation, runtime, cancellationToken);
        }
        catch
        {
            raster.Dispose();
            throw;
        }
    }

    private static void InstallHandler()
    {
        lock (HandlerGate)
        {
            if (_handlerInstalled) return;
            Tiff.SetErrorHandler(new SilentTiffErrorHandler());
            _handlerInstalled = true;
        }
    }

    private sealed class SilentTiffErrorHandler : TiffErrorHandler
    {
        public override void ErrorHandler(Tiff? tif, string method, string format, params object[] args) { }
        public override void ErrorHandlerExt(Tiff? tif, object? clientData, string method, string format, params object[] args) { }
        public override void WarningHandler(Tiff? tif, string method, string format, params object[] args) { }
        public override void WarningHandlerExt(Tiff? tif, object? clientData, string method, string format, params object[] args) { }
    }

    private sealed class MemoryTiffStream : TiffStream
    {
        public override int Read(object clientData, byte[] buffer, int offset, int count) =>
            ((Stream)clientData).Read(buffer, offset, count);

        public override void Write(object clientData, byte[] buffer, int offset, int count) =>
            throw new HelixException(HelixErrorKind.InternalFailure, "TIFF output is not supported.");

        public override long Seek(object clientData, long offset, SeekOrigin origin) =>
            ((Stream)clientData).Seek(offset, origin);

        public override void Close(object clientData) { }

        public override long Size(object clientData) => ((Stream)clientData).Length;
    }
}

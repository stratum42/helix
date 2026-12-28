using System.Text;
using BitMiracle.LibTiff.Classic;
using SkiaSharp;

namespace Helix.Tests;

internal static class ImageFixtures
{
    public static byte[] Encode(SKEncodedImageFormat format, int width = 320, int height = 160, bool transparent = false)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(transparent ? SKColors.Transparent : SKColors.White);
            using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            using var font = new SKFont(SKTypeface.Default, 32);
            canvas.DrawText("Invoice 2026", 12, Math.Min(height - 4, 60), SKTextAlign.Left, font, paint);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 95);
        return data.ToArray();
    }

    public static byte[] JpegWithOrientation(ushort orientation)
    {
        var jpeg = Encode(SKEncodedImageFormat.Jpeg, 80, 40);
        byte[] exif =
        [
            0xFF, 0xE1, 0x00, 0x22,
            (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0,
            (byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0,
            1, 0,
            0x12, 0x01, 3, 0, 1, 0, 0, 0, (byte)orientation, 0, 0, 0,
            0, 0, 0, 0
        ];
        var output = new byte[jpeg.Length + exif.Length];
        output[0] = 0xFF;
        output[1] = 0xD8;
        exif.CopyTo(output, 2);
        Array.Copy(jpeg, 2, output, 2 + exif.Length, jpeg.Length - 2);
        return output;
    }

    public static byte[] Tiff(Compression compression = Compression.LZW, int pages = 2)
    {
        using var stream = new MemoryStream();
        using (var tiff = BitMiracle.LibTiff.Classic.Tiff.ClientOpen("fixture", "w", stream, new FixtureTiffStream()))
        {
            for (var page = 0; page < pages; page++)
            {
                const int width = 64;
                const int height = 48;
                tiff.SetField(TiffTag.IMAGEWIDTH, width);
                tiff.SetField(TiffTag.IMAGELENGTH, height);
                tiff.SetField(TiffTag.BITSPERSAMPLE, 8);
                tiff.SetField(TiffTag.SAMPLESPERPIXEL, 1);
                tiff.SetField(TiffTag.PHOTOMETRIC, Photometric.MINISBLACK);
                tiff.SetField(TiffTag.PLANARCONFIG, PlanarConfig.CONTIG);
                tiff.SetField(TiffTag.COMPRESSION, compression);
                tiff.SetField(TiffTag.ROWSPERSTRIP, height);
                var row = new byte[width];
                for (var y = 0; y < height; y++)
                {
                    Array.Fill(row, (byte)(y is > 10 and < 20 ? 0 : 255));
                    if (!tiff.WriteScanline(row, y))
                        throw new InvalidOperationException("Could not write TIFF fixture.");
                }
                tiff.WriteDirectory();
            }
        }
        return stream.ToArray();
    }

    public static byte[] Svg(string extra = "") => Encoding.UTF8.GetBytes(
        $"""
        <svg xmlns="http://www.w3.org/2000/svg" width="400" height="200" viewBox="0 0 400 200">
          <rect width="400" height="200" fill="white"/>
          <g transform="translate(20,30) scale(2)">
            <text x="10" y="20" font-size="12">Native SVG text</text>
          </g>
          {extra}
        </svg>
        """);

    private sealed class FixtureTiffStream : TiffStream
    {
        public override int Read(object clientData, byte[] buffer, int offset, int count) =>
            ((Stream)clientData).Read(buffer, offset, count);

        public override void Write(object clientData, byte[] buffer, int offset, int count) =>
            ((Stream)clientData).Write(buffer, offset, count);

        public override long Seek(object clientData, long offset, SeekOrigin origin) =>
            ((Stream)clientData).Seek(offset, origin);

        public override void Close(object clientData) { }

        public override long Size(object clientData) => ((Stream)clientData).Length;
    }
}

using System.Runtime.InteropServices;
using Helix.Adapters.Runtime;
using OpenCvSharp;

namespace Helix.Adapters.Imaging;

internal static class OpenCvBridge
{
    private static readonly Lazy<bool> AvailableLazy = new(Probe, LazyThreadSafetyMode.ExecutionAndPublication);

    public static bool Available => AvailableLazy.Value;

    public static Mat Bgra(Raster raster)
    {
        var mat = new Mat(raster.Height, raster.Width, MatType.CV_8UC4);
        Marshal.Copy(raster.Data, 0, mat.Data, raster.Length);
        return mat;
    }

    public static Mat Gray(Raster raster)
    {
        using var bgra = Bgra(raster);
        var gray = new Mat();
        Cv2.CvtColor(bgra, gray, ColorConversionCodes.BGRA2GRAY);
        return gray;
    }

    public static Raster ToRaster(Mat bgra, Raster template)
    {
        if (bgra.Type() != MatType.CV_8UC4)
            throw new HelixException(HelixErrorKind.InternalFailure, "OpenCV output must be BGRA.");
        var raster = template.Sibling(bgra.Width, bgra.Height, false);
        Marshal.Copy(bgra.Data, raster.Data, 0, raster.Length);
        return raster;
    }

    public static Raster GrayToRaster(Mat gray, Raster template)
    {
        using var bgra = new Mat();
        Cv2.CvtColor(gray, bgra, ColorConversionCodes.GRAY2BGRA);
        return ToRaster(bgra, template);
    }

    private static bool Probe()
    {
        try
        {
            using var mat = new Mat(2, 2, MatType.CV_8UC1, Scalar.All(0));
            return mat.Width == 2;
        }
        catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException or OpenCVException)
        {
            return false;
        }
    }
}

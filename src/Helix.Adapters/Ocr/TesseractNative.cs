using System.Runtime.InteropServices;

namespace Helix.Adapters.Ocr;

internal static class TesseractNative
{
    private static readonly object Gate = new();
    private static bool _loaded;

    public static bool Ensure()
    {
        if (_loaded)
            return true;
        lock (Gate)
        {
            if (_loaded)
                return true;
            foreach (var directory in ProbeDirectories())
            {
                if (!Directory.Exists(directory))
                    continue;
                Preload(directory);
                if (TryLoad(Path.Combine(directory, LibraryName("leptonica")))
                    && TryLoad(Path.Combine(directory, LibraryName("tesseract"))))
                {
                    _loaded = true;
                    return true;
                }
            }

            _loaded = TryLoad(LibraryName("tesseract")) || TryLoad("libtesseract.so.5");
            return _loaded;
        }
    }

    private static IEnumerable<string> ProbeDirectories()
    {
        foreach (var root in Roots())
        {
            var rid = RuntimeInformation.RuntimeIdentifier;
            if (!string.IsNullOrWhiteSpace(rid))
                yield return Path.Combine(root, "runtimes", rid, "native");
            if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
                yield return Path.Combine(root, "runtimes", "linux-x64", "native");
            else if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
                yield return Path.Combine(root, "runtimes", "linux-arm64", "native");
            yield return root;
        }
    }

    private static IEnumerable<string> Roots()
    {
        yield return AppContext.BaseDirectory;
        var assembly = Path.GetDirectoryName(typeof(TesseractNative).Assembly.Location);
        if (!string.IsNullOrWhiteSpace(assembly))
            yield return assembly;
    }

    private static void Preload(string directory)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "*.so*"))
            TryLoad(path);
    }

    private static bool TryLoad(string path)
    {
        try
        {
            if (Path.IsPathRooted(path) && !File.Exists(path))
                return false;
            NativeLibrary.Load(path);
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    private static string LibraryName(string name) =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? name + ".dll"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "lib" + name + ".dylib"
        : "lib" + name + ".so";
}

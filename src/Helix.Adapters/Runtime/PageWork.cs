using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Imaging;

namespace Helix.Adapters.Runtime;

/// <summary>Owns intermediate resources for one page as it moves through the pipeline.</summary>
public sealed class PageWork(int index) : IDisposable
{
    public int Index { get; } = index;
    public SourcePage? Source { get; set; }
    public RenderedPage? Rendered { get; set; }
    public PreparedPage? Prepared { get; set; }
    public IDisposable? Lease { get; set; }
    public object? Recognition { get; set; }
    public Block[] Blocks { get; set; } = [];
    public Page? Result { get; set; }

    public void ReleaseImages()
    {
        Prepared?.Dispose();
        Prepared = null;
        Rendered?.Dispose();
        Rendered = null;
    }

    public void Dispose()
    {
        ReleaseImages();
        Lease?.Dispose();
        Lease = null;
    }
}

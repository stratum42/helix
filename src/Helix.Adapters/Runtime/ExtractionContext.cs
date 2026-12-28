using Helix.Adapters.Storage;

namespace Helix.Adapters.Runtime;

/// <summary>State shared by automatic recovery attempts of one extraction.</summary>
public sealed class ExtractionContext
{
    public RecordStore? Store { get; set; }
    public string? RecoveryId { get; init; }
    public bool KeepStoreOpen { get; init; }
    public Helix.HelixExtraction? Extraction { get; set; }
    public Func<string, int, CancellationToken, Task>? StageHook { get; init; }
    public int Attempt { get; set; }
    public long RecoverySequence;
    public bool DeadlineExceeded { get; set; }
}

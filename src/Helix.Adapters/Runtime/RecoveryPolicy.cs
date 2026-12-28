using Helix;
using Helix.Adapters.Contracts;

namespace Helix.Adapters.Runtime;

public enum RecoveryAction
{
    Stop,
    Retry,
    Retain
}

/// <summary>Classifies failures for automatic recovery and later resume.</summary>
public static class RecoveryPolicy
{
    // Indexed by HelixErrorKind.
    private static readonly RecoveryAction[] Actions =
    [
        RecoveryAction.Stop,    // ZipBombRejection
        RecoveryAction.Stop,    // ContentDisarmRejection
        RecoveryAction.Stop,    // UnsupportedFormat
        RecoveryAction.Retain,  // VisionEndpointFailure
        RecoveryAction.Retry,   // InternalFailure
        RecoveryAction.Stop,    // InvalidConfiguration
        RecoveryAction.Retain,  // Canceled
        RecoveryAction.Retain,  // EmbeddingEndpointFailure
        RecoveryAction.Retain,  // StorageFailure
        RecoveryAction.Retain,  // DeadlineExceeded
        RecoveryAction.Retain   // CircuitOpen
    ];

    public static RecoveryAction For(HelixErrorKind kind)
    {
        var index = (int)kind;
        return (uint)index < (uint)Actions.Length ? Actions[index] : RecoveryAction.Stop;
    }

    public static HelixErrorKind Classify(Exception exception)
    {
        foreach (var rule in Rules)
        {
            if (rule.Type.IsInstanceOfType(exception))
                return rule.Kind(exception);
        }
        return HelixErrorKind.InternalFailure;
    }

    private sealed record Rule(Type Type, Func<Exception, HelixErrorKind> Kind);

    private static readonly Rule[] Rules =
    [
        new(typeof(HelixException), e => ((HelixException)e).Kind),
        new(typeof(OperationCanceledException), _ => HelixErrorKind.Canceled),
        new(typeof(System.Xml.XmlException), _ => HelixErrorKind.ContentDisarmRejection),
        new(typeof(InvalidOperationException), _ => HelixErrorKind.ContentDisarmRejection),
        new(typeof(IndexOutOfRangeException), _ => HelixErrorKind.ContentDisarmRejection),
        new(typeof(FormatException), _ => HelixErrorKind.ContentDisarmRejection),
        new(typeof(IOException), _ => HelixErrorKind.StorageFailure),
        new(typeof(UnauthorizedAccessException), _ => HelixErrorKind.StorageFailure)
    ];
}

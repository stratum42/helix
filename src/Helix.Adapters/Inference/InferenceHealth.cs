using Helix;

namespace Helix.Adapters.Inference;

/// <summary>Read-only circuit and failure counts for one remote endpoint identity.</summary>
public sealed record EndpointHealth(
    string Url,
    string Model,
    string CredentialFingerprint,
    CircuitState Circuit,
    int ConsecutiveFailures,
    int RecentFailures,
    DateTimeOffset? OpenUntil);

/// <summary>Read-only health snapshot of every endpoint owned by an <see cref="InferenceRuntime"/>.</summary>
public sealed record InferenceHealthSnapshot(
    DateTimeOffset CapturedAt,
    int RecentFailureCount,
    IReadOnlyList<EndpointHealth> Endpoints);

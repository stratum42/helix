using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Inference;

namespace Helix.Adapters.Vision;

public static class VisionClientFactory
{
    /// <summary>
    /// Creates a vision client with a private runtime and session.
    /// Prefer <see cref="InferenceSession.CreateVisionClient"/> when a long-lived extractor owns the runtime.
    /// </summary>
    public static IVisionClient Create(VisionEndpoint endpoint, string? customSystemPrompt)
    {
        var runtime = new InferenceRuntime();
        var session = runtime.CreateSession(HelixConfiguration.Default, store: null);
        var inner = session.CreateVisionClient(endpoint, "primary", customSystemPrompt);
        return new OwnedVisionClient(inner, session, runtime);
    }

    /// <summary>Creates a vision client bound to an existing inference session.</summary>
    public static IVisionClient Create(
        InferenceSession session,
        VisionEndpoint endpoint,
        string role,
        string? customSystemPrompt) =>
        session.CreateVisionClient(endpoint, role, customSystemPrompt);

    private sealed class OwnedVisionClient(IVisionClient inner, InferenceSession session, InferenceRuntime runtime) : IVisionClient
    {
        private int _disposed;

        public Task<VisionResponse> SendAsync(VisionRequest request, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return inner.SendAsync(request, cancellationToken);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            inner.Dispose();
            session.Dispose();
            runtime.Dispose();
        }
    }
}

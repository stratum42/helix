using Helix.Adapters.Contracts;

namespace Helix.Adapters.Vision;

public static class VisionClientFactory
{
    public static IVisionClient Create(VisionEndpoint endpoint, string? customSystemPrompt) =>
        new VisionClient(endpoint, customSystemPrompt);
}

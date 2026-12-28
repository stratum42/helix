namespace Helix.Adapters.Inference;

/// <summary>OpenAI-compatible text embedding client. Image bytes are never accepted.</summary>
public interface IEmbeddingClient
{
    /// <summary>Embeds each input string and returns one vector per input, in the same order.</summary>
    Task<float[][]> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct);
}

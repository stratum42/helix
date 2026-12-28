using System.Text.Json;
using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Storage;

namespace Helix.Adapters.Inference;

internal sealed class EmbeddingClient : IEmbeddingClient
{
    private readonly InferenceSession _session;
    private readonly EmbeddingEndpoint _endpoint;
    private readonly EndpointSlot _slot;
    private readonly Uri _uri;
    private readonly int _dimensions;
    private readonly TimeSpan _timeout;
    private readonly int _retryLimit;

    public EmbeddingClient(InferenceSession session, EmbeddingEndpoint endpoint)
    {
        _session = session;
        _endpoint = endpoint;
        _dimensions = InferencePolicy.NormalizeDimensions(endpoint.Dimensions);
        _timeout = InferencePolicy.ResolveTimeout(endpoint.Timeout);
        _retryLimit = session.RetryLimit(-1);
        _slot = session.ResolveSlot(endpoint.BaseUrl, endpoint.Model, endpoint.ApiKey);
        _uri = InferencePolicy.EmbeddingsUri(endpoint.BaseUrl);
    }

    public async Task<float[][]> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(texts);
        if (texts.Count == 0)
            return [];

        var copy = new string[texts.Count];
        for (var i = 0; i < texts.Count; i++)
        {
            if (texts[i] is null)
                throw new HelixException(HelixErrorKind.EmbeddingEndpointFailure, "Embedding input cannot contain a null string.");
            copy[i] = texts[i];
        }

        return await EmbedBatchAsync(copy, ct).ConfigureAwait(false);
    }

    private async Task<float[][]> EmbedBatchAsync(string[] texts, CancellationToken cancellationToken)
    {
        var body = BuildBody(texts);
        var requestId = InferencePolicy.HashRequest("embedding|" + _endpoint.Model + "|" + _dimensions + "|" + body);
        try
        {
            return await _session.ExecuteCachedAsync(
                requestId,
                body,
                StoreJson.Default.String,
                StoreJson.Default.SingleArrayArray,
                token => SendAndParseAsync(texts, body, requestId, token),
                cancellationToken).ConfigureAwait(false);
        }
        catch (InferenceFailureException ex) when (InferencePolicy.IsBatchRejection(ex.StatusCode, ex.Body) && texts.Length > 1)
        {
            var mid = texts.Length / 2;
            var first = await EmbedBatchAsync(texts[..mid], cancellationToken).ConfigureAwait(false);
            var second = await EmbedBatchAsync(texts[mid..], cancellationToken).ConfigureAwait(false);
            var merged = new float[texts.Length][];
            first.CopyTo(merged, 0);
            second.CopyTo(merged, first.Length);
            return merged;
        }
        catch (InferenceFailureException ex)
        {
            throw ex.ToHelixException();
        }
    }

    private async Task<float[][]> SendAndParseAsync(string[] texts, string body, string requestId, CancellationToken cancellationToken)
    {
        InferenceHttpResult result;
        try
        {
            result = await _session.SendJsonAsync(
                InferenceKind.Embedding,
                "embeddings",
                _endpoint.Model,
                _slot,
                _uri,
                _endpoint.ApiKey ?? "",
                body,
                _timeout,
                _retryLimit,
                texts.Length,
                _dimensions,
                requestId,
                HelixErrorKind.EmbeddingEndpointFailure,
                cancellationToken).ConfigureAwait(false);
        }
        catch (InferenceFailureException ex) when (!InferencePolicy.IsBatchRejection(ex.StatusCode, ex.Body) || texts.Length == 1)
        {
            throw ex.ToHelixException();
        }

        try
        {
            return Parse(result.Body, texts.Length, _dimensions);
        }
        catch (HelixException)
        {
            _slot.Circuit.Fail();
            throw;
        }
    }

    private string BuildBody(string[] texts)
    {
        var dto = new EmbeddingRequestDto
        {
            Model = _endpoint.Model,
            Input = texts,
            Dimensions = _dimensions
        };
        return JsonSerializer.Serialize(dto, EmbeddingJsonContext.Default.EmbeddingRequestDto);
    }

    internal static float[][] Parse(string payload, int expectedCount, int dimensions)
    {
        EmbeddingResponseDto? response;
        try
        {
            response = JsonSerializer.Deserialize(payload, EmbeddingJsonContext.Default.EmbeddingResponseDto);
        }
        catch (JsonException ex)
        {
            throw new HelixException(HelixErrorKind.EmbeddingEndpointFailure, "Embedding endpoint returned invalid JSON.", ex);
        }

        if (response?.Data is null)
            throw new HelixException(HelixErrorKind.EmbeddingEndpointFailure, "Embedding endpoint returned no data.");
        if (response.Data.Count != expectedCount)
        {
            throw new HelixException(
                HelixErrorKind.EmbeddingEndpointFailure,
                $"Embedding endpoint returned {response.Data.Count} vectors for {expectedCount} inputs.");
        }

        var ordered = new float[expectedCount][];
        var seen = new bool[expectedCount];
        var indexed = 0;
        for (var i = 0; i < response.Data.Count; i++)
        {
            var item = response.Data[i];
            if (item.Index is not null)
                indexed++;
        }

        var useIndex = indexed == response.Data.Count;
        if (indexed != 0 && indexed != response.Data.Count)
            throw new HelixException(HelixErrorKind.EmbeddingEndpointFailure, "Embedding response mixed indexed and unindexed vectors.");

        for (var i = 0; i < response.Data.Count; i++)
        {
            var item = response.Data[i];
            var index = useIndex ? item.Index!.Value : i;
            if ((uint)index >= (uint)expectedCount)
                throw new HelixException(HelixErrorKind.EmbeddingEndpointFailure, "Embedding response index is out of range.");
            if (seen[index])
                throw new HelixException(HelixErrorKind.EmbeddingEndpointFailure, "Embedding response contains a duplicate index.");
            seen[index] = true;
            ordered[index] = ValidateVector(item.Embedding, dimensions);
        }

        for (var i = 0; i < seen.Length; i++)
        {
            if (!seen[i])
                throw new HelixException(HelixErrorKind.EmbeddingEndpointFailure, "Embedding response is missing an index.");
        }
        return ordered;
    }

    private static float[] ValidateVector(float[]? embedding, int dimensions)
    {
        if (embedding is null)
            throw new HelixException(HelixErrorKind.EmbeddingEndpointFailure, "Embedding endpoint returned an empty vector.");
        if (embedding.Length != dimensions)
        {
            throw new HelixException(
                HelixErrorKind.EmbeddingEndpointFailure,
                $"Embedding vector length {embedding.Length} does not match the configured dimension {dimensions}.");
        }

        for (var i = 0; i < embedding.Length; i++)
        {
            if (!float.IsFinite(embedding[i]))
                throw new HelixException(HelixErrorKind.EmbeddingEndpointFailure, "Embedding vector contains a non-finite value.");
        }
        return embedding;
    }
}

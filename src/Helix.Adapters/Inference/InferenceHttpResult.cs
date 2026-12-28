namespace Helix.Adapters.Inference;

internal sealed record InferenceHttpResult(
    int StatusCode,
    string Body,
    long RequestBytes,
    long ResponseBytes,
    TokenUsage Usage,
    TimeSpan? RetryAfter);

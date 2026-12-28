using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Helix;
using Helix.Adapters.Contracts;

namespace Helix.Adapters.Inference;

internal readonly record struct EndpointKey(string Url, string Model, string CredentialHash);

internal readonly record struct TokenUsage(long InputTokens, long OutputTokens);

internal readonly record struct RetryDecision(bool Retry, bool CountsTowardCircuit);

internal static class InferencePolicy
{
    public const int DefaultDimensions = 2048;
    public static readonly TimeSpan RecentFailureWindow = TimeSpan.FromSeconds(60);

    private static readonly FrozenSet<int> AllowedDimensions =
        FrozenSet.ToFrozenSet([2048, 1536, 1024, 768, 512, 256]);

    private static readonly bool[] RetryableStatus = CreateRetryableStatus();

    private static readonly string[] BatchRejectionHints =
    [
        "maximum context",
        "context length",
        "context_length",
        "too many tokens",
        "token limit",
        "batch size",
        "too large",
        "payload too large",
        "max_tokens",
        "input too long",
        "maximum input",
        "reduce the length",
        "please reduce",
        "request too large"
    ];

    private static readonly Func<int, string, bool>[] BatchRejectionByClass =
    [
        static (_, _) => false,
        static (_, _) => true,
        static (_, body) => ContainsBatchHint(body)
    ];

    public static int NormalizeDimensions(int dimensions)
    {
        var value = dimensions == 0 ? DefaultDimensions : dimensions;
        if (!AllowedDimensions.Contains(value))
        {
            throw new HelixException(
                HelixErrorKind.InvalidConfiguration,
                "Embedding dimensions must be 2048, 1536, 1024, 768, 512, or 256.");
        }
        return value;
    }

    public static EndpointKey CreateKey(string url, string model, string? apiKey)
    {
        var normalized = NormalizeBaseUrl(url);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey ?? "")));
        return new EndpointKey(normalized, model, hash);
    }

    public static string Fingerprint(string credentialHash) =>
        credentialHash.Length <= 12 ? credentialHash : credentialHash[..12];

    public static string NormalizeBaseUrl(string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) ||
            !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new HelixException(
                HelixErrorKind.InvalidConfiguration,
                "Endpoint base URL must be an absolute HTTP or HTTPS URL.");
        }

        var builder = new UriBuilder(uri)
        {
            UserName = "",
            Password = "",
            Query = "",
            Fragment = ""
        };
        return builder.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    public static Uri CompletionsUri(string baseUrl) => Combine(baseUrl, "/chat/completions");

    public static Uri EmbeddingsUri(string baseUrl) => Combine(baseUrl, "/embeddings");

    public static bool IsRetryableStatus(int statusCode) =>
        (uint)statusCode < (uint)RetryableStatus.Length && RetryableStatus[statusCode];

    public static RetryDecision ClassifyStatus(int statusCode)
    {
        var retry = IsRetryableStatus(statusCode);
        return new RetryDecision(retry, CountsTowardCircuit: true);
    }

    public static bool IsBatchRejection(int statusCode, string body)
    {
        var bucket = statusCode == 413 ? 1 : statusCode is 400 or 422 ? 2 : 0;
        return BatchRejectionByClass[bucket](statusCode, body ?? "");
    }

    public static TimeSpan ComputeDelay(
        int failedAttempt,
        TimeSpan initial,
        TimeSpan maximum,
        TimeSpan? retryAfter)
    {
        if (retryAfter is { } honored)
        {
            if (honored < TimeSpan.Zero)
                honored = TimeSpan.Zero;
            return honored > maximum ? maximum : honored;
        }

        var initialMs = Math.Max(1, initial.TotalMilliseconds);
        var maxMs = Math.Max(initialMs, maximum.TotalMilliseconds);
        var exponential = initialMs * Math.Pow(2, Math.Max(0, failedAttempt));
        var capped = Math.Min(maxMs, exponential);
        var jittered = capped * (0.5 + Random.Shared.NextDouble() * 0.5);
        return TimeSpan.FromMilliseconds(Math.Max(1, jittered));
    }

    public static TimeSpan RetryBudget(TimeSpan timeout, int retryLimit, TimeSpan maxDelay)
    {
        var attempts = Math.Max(1, retryLimit + 1);
        var timeoutTicks = Math.Max(TimeSpan.TicksPerSecond, timeout.Ticks);
        return TimeSpan.FromTicks(checked(timeoutTicks * attempts + maxDelay.Ticks * Math.Max(0, retryLimit)));
    }

    public static TimeSpan? ReadRetryAfter(HttpResponseHeaders headers)
    {
        var retry = headers.RetryAfter;
        if (retry?.Delta is { } delta)
            return delta;
        if (retry?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        if (!headers.TryGetValues("Retry-After", out var values))
            return null;
        var raw = values.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
            return TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when))
        {
            var wait = when - DateTimeOffset.UtcNow;
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }
        return null;
    }

    public static TokenUsage ReadUsage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return default;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("usage", out var usage) ||
                usage.ValueKind != JsonValueKind.Object)
            {
                return default;
            }

            var input = ReadInt64(usage, "prompt_tokens");
            if (input == 0)
                input = ReadInt64(usage, "input_tokens");
            var output = ReadInt64(usage, "completion_tokens");
            if (output == 0)
                output = ReadInt64(usage, "output_tokens");
            return new TokenUsage(input, output);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    public static string HashRequest(string body) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)));

    public static ResilienceSettings ResolveResilience(HelixConfiguration config)
    {
        var resilience = config.Resilience;
        return resilience ?? ResilienceSettings.Default;
    }

    public static TimeSpan ResolveTimeout(TimeSpan timeout) =>
        timeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(60) : timeout;

    public static int ResolveParallelism(HelixConfiguration config) =>
        Math.Max(1, config.MaxDegreeOfParallelism);

    private static Uri Combine(string baseUrl, string suffix)
    {
        var trimmed = NormalizeBaseUrl(baseUrl);
        if (trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return new Uri(trimmed);
        if (!trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.Contains("/v1/", StringComparison.OrdinalIgnoreCase))
        {
            trimmed += "/v1";
        }
        return new Uri(trimmed + suffix);
    }

    private static bool[] CreateRetryableStatus()
    {
        var table = new bool[600];
        table[(int)HttpStatusCode.RequestTimeout] = true;
        table[(int)HttpStatusCode.TooManyRequests] = true;
        for (var status = 500; status <= 599; status++)
            table[status] = true;
        return table;
    }

    private static bool ContainsBatchHint(string body)
    {
        foreach (var hint in BatchRejectionHints)
        {
            if (body.Contains(hint, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static long ReadInt64(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value))
            return 0;
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) => Math.Max(0, number),
            _ => 0
        };
    }
}

internal sealed class InferenceFailureException : Exception
{
    public InferenceFailureException(HelixErrorKind kind, string message, int statusCode, string body, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        StatusCode = statusCode;
        Body = body;
    }

    public HelixErrorKind Kind { get; }
    public int StatusCode { get; }
    public string Body { get; }

    public HelixException ToHelixException() => new(Kind, Message, this);
}

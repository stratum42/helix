using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Helix;
using Helix.Adapters.Contracts;

namespace Helix.Adapters.Vision;

internal sealed class VisionClient : IVisionClient
{
    private static readonly HashSet<HttpStatusCode> Retryable =
    [
        HttpStatusCode.RequestTimeout,
        HttpStatusCode.TooManyRequests,
        HttpStatusCode.InternalServerError,
        HttpStatusCode.BadGateway,
        HttpStatusCode.ServiceUnavailable,
        HttpStatusCode.GatewayTimeout
    ];

    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly string _apiKey;
    private readonly string _model;
    private readonly TimeSpan _timeout;
    private readonly int _attempts;
    private readonly string _systemPrompt;
    private bool _disposed;

    public VisionClient(VisionEndpoint endpoint, string? customSystemPrompt)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (string.IsNullOrWhiteSpace(endpoint.BaseUrl) || string.IsNullOrWhiteSpace(endpoint.Model))
            throw new HelixException(HelixErrorKind.InvalidConfiguration, "Vision endpoint base URL and model name are required.");

        _endpoint = CompletionsUri(endpoint.BaseUrl);
        _apiKey = endpoint.ApiKey ?? "";
        _model = endpoint.Model;
        _timeout = endpoint.Timeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(60) : endpoint.Timeout;
        _attempts = Math.Max(1, endpoint.RetryLimit + 1);
        _systemPrompt = string.IsNullOrWhiteSpace(customSystemPrompt)
            ? "You extract structured document content."
            : customSystemPrompt;
        _http = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.All
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public async Task<VisionResponse> SendAsync(VisionRequest request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Image);
        if (request.Image.Data is null || request.Image.Data.Length == 0)
            throw new HelixException(HelixErrorKind.VisionEndpointFailure, "Vision request image is empty.");
        if (request.Image.Width <= 0 || request.Image.Height <= 0)
            throw new HelixException(HelixErrorKind.VisionEndpointFailure, "Vision request image dimensions must be positive.");

        Exception? last = null;
        for (var attempt = 0; attempt < _attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_timeout);
                var payload = await PostAsync(request, timeout.Token).ConfigureAwait(false);
                return Parse(payload, request);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                last = new HelixException(HelixErrorKind.VisionEndpointFailure, "Vision endpoint timed out.");
            }
            catch (HelixException ex) when (ex.Kind == HelixErrorKind.VisionEndpointFailure && IsRetryable(ex))
            {
                last = ex;
            }
            catch (HttpRequestException ex)
            {
                last = ex;
            }

            if (attempt + 1 < _attempts)
                await Task.Delay(TimeSpan.FromMilliseconds(200 * (attempt + 1)), cancellationToken).ConfigureAwait(false);
        }

        throw last as HelixException
            ?? new HelixException(HelixErrorKind.VisionEndpointFailure, "Vision endpoint call failed.", last);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _http.Dispose();
    }

    private async Task<string> PostAsync(VisionRequest request, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, _endpoint);
        if (!string.IsNullOrWhiteSpace(_apiKey))
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        message.Content = new StringContent(BuildBody(request), Encoding.UTF8, "application/json");

        using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var retryable = Retryable.Contains(response.StatusCode);
            throw new HelixException(
                HelixErrorKind.VisionEndpointFailure,
                retryable
                    ? $"Vision endpoint returned {(int)response.StatusCode}."
                    : $"Vision endpoint rejected the request with {(int)response.StatusCode}.");
        }
        return body;
    }

    private string BuildBody(VisionRequest request)
    {
        var prompt = VisionPrompts.For(request.Kind);
        if (request.Languages.Length > 0)
            prompt += " Languages: " + string.Join(", ", request.Languages) + ".";

        var mediaType = string.IsNullOrWhiteSpace(request.Image.MediaType) ? "image/png" : request.Image.MediaType;
        var dataUrl = $"data:{mediaType};base64,{Convert.ToBase64String(request.Image.Data)}";
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("model", _model);
            writer.WriteNumber("temperature", 0);
            writer.WriteStartArray("messages");
            writer.WriteStartObject();
            writer.WriteString("role", "system");
            writer.WriteString("content", _systemPrompt);
            writer.WriteEndObject();
            writer.WriteStartObject();
            writer.WriteString("role", "user");
            writer.WriteStartArray("content");
            writer.WriteStartObject();
            writer.WriteString("type", "text");
            writer.WriteString("text", prompt);
            writer.WriteEndObject();
            writer.WriteStartObject();
            writer.WriteString("type", "image_url");
            writer.WriteStartObject("image_url");
            writer.WriteString("url", dataUrl);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static VisionResponse Parse(string payload, VisionRequest request)
    {
        var content = ReadCompletionText(payload);
        if (string.IsNullOrWhiteSpace(content))
            throw new HelixException(HelixErrorKind.VisionEndpointFailure, "Vision endpoint returned an empty response.");

        VisionDocumentDto? document;
        try
        {
            document = JsonSerializer.Deserialize(ExtractJson(content), VisionJsonContext.Default.VisionDocumentDto);
        }
        catch (JsonException ex)
        {
            throw new HelixException(HelixErrorKind.VisionEndpointFailure, "Vision response JSON does not match helix.vision.v2.", ex);
        }

        if (document is null)
            throw new HelixException(HelixErrorKind.VisionEndpointFailure, "Vision response JSON does not match helix.vision.v2.");
        return VisionMapper.Map(document, request);
    }

    private static string ReadCompletionText(string payload)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload);
        }
        catch (JsonException ex)
        {
            throw new HelixException(HelixErrorKind.VisionEndpointFailure, "Vision endpoint returned invalid chat-completions JSON.", ex);
        }

        using (document)
        {
            if (!document.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                throw new HelixException(HelixErrorKind.VisionEndpointFailure, "Vision endpoint returned no choices.");
            }

            var message = choices[0].TryGetProperty("message", out var messageEl) ? messageEl : default;
            if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("content", out var content))
                throw new HelixException(HelixErrorKind.VisionEndpointFailure, "Vision endpoint returned an empty response.");

            if (content.ValueKind == JsonValueKind.String)
                return content.GetString() ?? "";

            if (content.ValueKind != JsonValueKind.Array)
                throw new HelixException(HelixErrorKind.VisionEndpointFailure, "Vision endpoint returned an unsupported content shape.");

            var builder = new StringBuilder();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.String)
                {
                    builder.Append(part.GetString());
                    continue;
                }
                if (part.ValueKind == JsonValueKind.Object &&
                    part.TryGetProperty("text", out var text) &&
                    text.ValueKind == JsonValueKind.String)
                {
                    builder.Append(text.GetString());
                }
            }
            return builder.ToString();
        }
    }

    private static string ExtractJson(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
            return trimmed;
        var start = trimmed.IndexOf('{');
        var end = trimmed.LastIndexOf('}');
        if (start < 0 || end <= start)
            throw new HelixException(HelixErrorKind.VisionEndpointFailure, "Vision response did not contain a JSON object.");
        return trimmed[start..(end + 1)];
    }

    private static Uri CompletionsUri(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new HelixException(HelixErrorKind.InvalidConfiguration, "Vision endpoint base URL must be an absolute HTTP or HTTPS URL.");
        }

        var trimmed = uri.ToString().TrimEnd('/');
        if (!trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            if (!trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
                trimmed += "/v1";
            trimmed += "/chat/completions";
        }
        return new Uri(trimmed);
    }

    private static bool IsRetryable(HelixException exception) =>
        exception.Message.Contains("timed out", StringComparison.Ordinal) ||
        exception.Message.Contains("returned 408", StringComparison.Ordinal) ||
        exception.Message.Contains("returned 429", StringComparison.Ordinal) ||
        exception.Message.Contains("returned 500", StringComparison.Ordinal) ||
        exception.Message.Contains("returned 502", StringComparison.Ordinal) ||
        exception.Message.Contains("returned 503", StringComparison.Ordinal) ||
        exception.Message.Contains("returned 504", StringComparison.Ordinal);
}

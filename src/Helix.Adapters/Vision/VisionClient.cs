using System.Text;
using System.Text.Json;
using Helix;
using Helix.Adapters.Contracts;
using Helix.Adapters.Inference;
using Helix.Adapters.Storage;

namespace Helix.Adapters.Vision;

internal sealed class VisionClient : IVisionClient
{
    private readonly InferenceSession _session;
    private readonly VisionEndpoint _endpoint;
    private readonly EndpointSlot _slot;
    private readonly Uri _uri;
    private readonly string _role;
    private readonly string _systemPrompt;
    private readonly TimeSpan _timeout;
    private readonly int _retryLimit;
    private int _disposed;

    public VisionClient(InferenceSession session, VisionEndpoint endpoint, string role, string? customSystemPrompt)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(endpoint);
        if (string.IsNullOrWhiteSpace(endpoint.BaseUrl) || string.IsNullOrWhiteSpace(endpoint.Model))
            throw new HelixException(HelixErrorKind.InvalidConfiguration, "Vision endpoint base URL and model name are required.");

        _session = session;
        _endpoint = endpoint;
        _role = role;
        _uri = InferencePolicy.CompletionsUri(endpoint.BaseUrl);
        _timeout = InferencePolicy.ResolveTimeout(endpoint.Timeout);
        _retryLimit = session.RetryLimit(endpoint.RetryLimit);
        _systemPrompt = string.IsNullOrWhiteSpace(customSystemPrompt)
            ? "You extract structured document content."
            : customSystemPrompt;
        _slot = session.ResolveSlot(endpoint.BaseUrl, endpoint.Model, endpoint.ApiKey);
    }

    public async Task<VisionResponse> SendAsync(VisionRequest request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Image);
        if (request.Image.Data is null || request.Image.Data.Length == 0)
            throw new HelixException(HelixErrorKind.VisionEndpointFailure, "Vision request image is empty.");
        if (request.Image.Width <= 0 || request.Image.Height <= 0)
            throw new HelixException(HelixErrorKind.VisionEndpointFailure, "Vision request image dimensions must be positive.");

        var body = BuildBody(request);
        var requestId = InferencePolicy.HashRequest(
            "vision|" + _role + "|" + _endpoint.Model + "|p" + request.PageNumber.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + body);
        return await _session.ExecuteCachedAsync(
            requestId,
            body,
            StoreJson.Default.String,
            StoreJson.Default.VisionResponse,
            token => SendAndParseAsync(request, body, requestId, token),
            cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        Volatile.Write(ref _disposed, 1);
    }

    private async Task<VisionResponse> SendAndParseAsync(
        VisionRequest request,
        string body,
        string requestId,
        CancellationToken cancellationToken)
    {
        InferenceHttpResult result;
        try
        {
            result = await _session.SendJsonAsync(
                InferenceKind.Vision,
                _role,
                _endpoint.Model,
                _slot,
                _uri,
                _endpoint.ApiKey ?? "",
                body,
                _timeout,
                _retryLimit,
                1,
                0,
                requestId,
                HelixErrorKind.VisionEndpointFailure,
                cancellationToken).ConfigureAwait(false);
        }
        catch (InferenceFailureException ex)
        {
            throw ex.ToHelixException();
        }

        try
        {
            return Parse(result.Body, request);
        }
        catch (HelixException)
        {
            _slot.Circuit.Fail();
            throw;
        }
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
            writer.WriteString("model", _endpoint.Model);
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
}

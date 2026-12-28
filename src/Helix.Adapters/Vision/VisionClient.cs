using System.ClientModel;
using System.Text.Json;
using OpenAI;
using OpenAI.Chat;

namespace Helix.Adapters.Vision;

public static class PromptContract
{
    public const string Version = "helix.vision.v1";

    public const string TranscriptionPrompt =
        """
        Contract helix.vision.v1. Transcribe the page image.
        Return only JSON with this shape:
        {"contract":"helix.vision.v1","modelVersion":"<model or unknown>","blocks":[{"kind":"text|table|figure","text":"...","confidence":0.0,"box":[x,y,width,height],"cells":[{"row":0,"column":0,"rowSpan":1,"columnSpan":1,"text":"...","confidence":0.0,"box":[x,y,width,height]}]}]}
        Boxes are normalized 0..1 relative to the image you received. Do not wrap the JSON in markdown.
        """;

    public const string FigurePrompt =
        """
        Contract helix.vision.v1. Describe or extract data from this figure, chart, diagram, or embedded image.
        Return only JSON: {"contract":"helix.vision.v1","modelVersion":"<model or unknown>","interpretation":"..."}
        """;
}

public static class VisionClient
{
    public static async Task<VisionPageResult> TranscribeAsync(
        VisionEndpointSettings endpoint,
        PreparedImage image,
        string? systemPrompt,
        bool figure,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(endpoint.BaseUrl) || string.IsNullOrWhiteSpace(endpoint.Model))
        {
            throw new AdapterException(AdapterFailureKind.VisionEndpoint, "Vision endpoint base URL and model name are required.");
        }

        var attempts = Math.Max(1, endpoint.RetryLimit + 1);
        Exception? last = null;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(endpoint.Timeout);
                var text = await CallAsync(endpoint, image, systemPrompt, figure, timeout.Token).ConfigureAwait(false);
                return Parse(text, image);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                last = new AdapterException(AdapterFailureKind.VisionEndpoint, "Vision endpoint timed out.");
            }
            catch (AdapterException)
            {
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }

        throw new AdapterException(AdapterFailureKind.VisionEndpoint, "Vision endpoint call failed.", last);
    }

    private static async Task<string> CallAsync(
        VisionEndpointSettings endpoint,
        PreparedImage image,
        string? systemPrompt,
        bool figure,
        CancellationToken cancellationToken)
    {
        var options = new OpenAIClientOptions { Endpoint = NormalizeEndpoint(endpoint.BaseUrl) };
        var client = new ChatClient(endpoint.Model, new ApiKeyCredential(endpoint.ApiKey ?? ""), options);
        var prompt = figure ? PromptContract.FigurePrompt : PromptContract.TranscriptionPrompt;
        var messages = new List<ChatMessage>
        {
            new SystemChatMessage(string.IsNullOrWhiteSpace(systemPrompt) ? "You extract structured document content." : systemPrompt),
            new UserChatMessage(
                ChatMessageContentPart.CreateTextPart(prompt),
                ChatMessageContentPart.CreateImagePart(BinaryData.FromBytes(image.Bytes), image.MediaType))
        };

        ClientResult<ChatCompletion> completion = await client.CompleteChatAsync(messages, cancellationToken: cancellationToken).ConfigureAwait(false);
        var content = completion.Value.Content;
        if (content is null || content.Count == 0 || string.IsNullOrWhiteSpace(content[0].Text))
        {
            throw new AdapterException(AdapterFailureKind.VisionEndpoint, "Vision endpoint returned an empty response.");
        }
        return content[0].Text;
    }

    public static VisionPageResult Parse(string text, PreparedImage image)
    {
        var json = ExtractJson(text);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var contract = root.TryGetProperty("contract", out var contractEl) ? contractEl.GetString() : null;
        if (!string.Equals(contract, PromptContract.Version, StringComparison.Ordinal))
        {
            throw new AdapterException(AdapterFailureKind.VisionEndpoint, "Vision response does not match contract helix.vision.v1.");
        }

        var result = new VisionPageResult
        {
            Contract = contract!,
            ModelVersion = root.TryGetProperty("modelVersion", out var version) ? version.GetString() : null,
            Interpretation = root.TryGetProperty("interpretation", out var interpretation) ? interpretation.GetString() : null
        };

        if (root.TryGetProperty("blocks", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in blocks.EnumerateArray())
            {
                var parsed = new VisionBlock
                {
                    Kind = block.TryGetProperty("kind", out var kind) ? kind.GetString() ?? "text" : "text",
                    Text = block.TryGetProperty("text", out var blockText) ? blockText.GetString() ?? "" : "",
                    Confidence = block.TryGetProperty("confidence", out var confidence) && confidence.TryGetDouble(out var c) ? c : 0.5,
                    Bounds = ReadBox(block, image)
                };
                if (block.TryGetProperty("cells", out var cells) && cells.ValueKind == JsonValueKind.Array)
                {
                    foreach (var cell in cells.EnumerateArray())
                    {
                        parsed.Cells.Add(new RawCell
                        {
                            Row = cell.TryGetProperty("row", out var row) ? row.GetInt32() : 0,
                            Column = cell.TryGetProperty("column", out var column) ? column.GetInt32() : 0,
                            RowSpan = cell.TryGetProperty("rowSpan", out var rowSpan) ? rowSpan.GetInt32() : 1,
                            ColumnSpan = cell.TryGetProperty("columnSpan", out var columnSpan) ? columnSpan.GetInt32() : 1,
                            Text = cell.TryGetProperty("text", out var cellText) ? cellText.GetString() ?? "" : "",
                            Confidence = cell.TryGetProperty("confidence", out var cellConfidence) && cellConfidence.TryGetDouble(out var cc) ? cc : parsed.Confidence,
                            Bounds = ReadBox(cell, image)
                        });
                    }
                }
                result.Blocks.Add(parsed);
            }
        }

        if (result.Blocks.Count == 0 && string.IsNullOrWhiteSpace(result.Interpretation))
        {
            throw new AdapterException(AdapterFailureKind.VisionEndpoint, "Vision response contained no blocks or interpretation.");
        }

        return result;
    }

    private static Box ReadBox(JsonElement element, PreparedImage image)
    {
        if (!element.TryGetProperty("box", out var box) || box.ValueKind != JsonValueKind.Array || box.GetArrayLength() < 4)
        {
            return new Box { X = 0, Y = 0, Width = image.Width * image.ScaleX, Height = image.Height * image.ScaleY };
        }

        var x = box[0].GetDouble();
        var y = box[1].GetDouble();
        var w = box[2].GetDouble();
        var h = box[3].GetDouble();
        var normalized = x <= 1 && y <= 1 && w <= 1 && h <= 1;
        if (normalized)
        {
            return new Box
            {
                X = x * image.Width * image.ScaleX,
                Y = y * image.Height * image.ScaleY,
                Width = w * image.Width * image.ScaleX,
                Height = h * image.Height * image.ScaleY
            };
        }

        return new Box
        {
            X = x * image.ScaleX,
            Y = y * image.ScaleY,
            Width = w * image.ScaleX,
            Height = h * image.ScaleY
        };
    }

    private static string ExtractJson(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var start = trimmed.IndexOf('{');
            var end = trimmed.LastIndexOf('}');
            if (start >= 0 && end > start)
            {
                return trimmed.Substring(start, end - start + 1);
            }
        }
        return trimmed;
    }

    private static Uri NormalizeEndpoint(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (!trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            trimmed += "/v1";
        }
        return new Uri(trimmed);
    }
}

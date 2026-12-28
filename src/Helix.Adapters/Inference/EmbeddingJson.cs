using System.Text.Json.Serialization;

namespace Helix.Adapters.Inference;

internal sealed class EmbeddingRequestDto
{
    public string? Model { get; set; }
    public string[]? Input { get; set; }
    public int Dimensions { get; set; }
}

internal sealed class EmbeddingResponseDto
{
    public List<EmbeddingDataDto>? Data { get; set; }
    public EmbeddingUsageDto? Usage { get; set; }
}

internal sealed class EmbeddingDataDto
{
    public int? Index { get; set; }
    public float[]? Embedding { get; set; }
}

internal sealed class EmbeddingUsageDto
{
    public long? PromptTokens { get; set; }
    public long? TotalTokens { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(EmbeddingRequestDto))]
[JsonSerializable(typeof(EmbeddingResponseDto))]
internal partial class EmbeddingJsonContext : JsonSerializerContext;

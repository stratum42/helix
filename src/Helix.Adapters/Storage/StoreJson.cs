using System.Text.Json.Serialization;
using Helix;
using Helix.Adapters.Contracts;

namespace Helix.Adapters.Storage;

public sealed record StoredImage(int PageNumber, byte[] Bytes, string MediaType);

public sealed record StoredInput(byte[] Document, StoredImage[]? Images);

[JsonSourceGenerationOptions(IncludeFields = true)]
[JsonSerializable(typeof(StoredInput))]
[JsonSerializable(typeof(StoreManifest))]
[JsonSerializable(typeof(Page))]
[JsonSerializable(typeof(HelixDocument))]
[JsonSerializable(typeof(EmbeddingUnit[]))]
[JsonSerializable(typeof(Lexeme[]))]
[JsonSerializable(typeof(Trigram[]))]
[JsonSerializable(typeof(InferenceTelemetry))]
[JsonSerializable(typeof(RecoveryEvent))]
[JsonSerializable(typeof(VisionResponse))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(float[][]))]
[JsonSerializable(typeof(byte[]))]
public sealed partial class StoreJson : JsonSerializerContext
{
}

public static class StoreKeys
{
    public const string Manifest = "manifest";
    public static string Page(int page) => $"page/{page:D8}";
    public static string Units(int page) => $"units/{page:D8}";
    public static string Lexemes(int page) => $"lexemes/{page:D8}";
    public static string Trigrams(int page) => $"trigrams/{page:D8}";
    public static string Stage(int page, string stage) => $"stage/{page:D8}/{stage}";
    public static string Inference(string id) => "inference/" + id;
    public static string Request(string id) => "request/" + id;
    public static string Telemetry(long sequence) => $"telemetry/{sequence:D12}";
    public static string Recovery(long sequence) => $"recovery/{sequence:D12}";
}

# Helix configuration

Helix reads library settings from one JSON file, `helix.json`. The file covers vision and embedding endpoints, security limits, OCR, languages, storage, resilience, and resource budgets. Copy [`helix.example.json`](../helix.example.json) and replace the placeholder hosts. Do not put live API keys in source control.

`HelixConfiguration.Load` returns a [`CLIMutable`](https://learn.microsoft.com/dotnet/fsharp/language-reference/cli-mutable) record and validates the loaded configuration immediately, including environment-variable API keys. After loading, a program can change any property. Extraction validates the configuration again, so an override that breaks a rule fails with `InvalidConfiguration`.

## Load from C#

```csharp
using Helix;

var config = HelixConfiguration.Load("helix.json");
config.MaxDegreeOfParallelism = 2;
config.PrimaryVision.Model = "document-vision-v2";

var same = await HelixConfiguration.LoadAsync("helix.json", cancellationToken);
```

`Load` and `LoadAsync` also accept a readable stream. The stream is not disposed.

```csharp
await using var stream = File.OpenRead("helix.json");
var config = await HelixConfiguration.LoadAsync(stream, cancellationToken);
```

Omitted properties keep the values from `HelixConfiguration.Default`. Nested objects start from their own defaults, then apply the properties that are present. `null` for `primaryVision`, `secondaryVision`, or `embeddings` disables that endpoint. A rendered page still requires `primaryVision`; extraction then fails with `VisionEndpointFailure`.

## Load from F#

```fsharp
let config = HelixConfiguration.Load "helix.json"
config.MaxDegreeOfParallelism <- 2
```

## Override order

Later sources replace earlier ones:

1. `HelixConfiguration.Default`
2. Values present in `helix.json`
3. Properties assigned by the caller after `Load`
4. CLI flags, when using the sample CLI

The CLI accepts `--config helix.json`. Flags such as `--vision-url`, `--parallel`, and `--languages` override the file. `--vision-key` overrides a key loaded from the file. If the primary vision key is still empty, the CLI reads `HELIX_VISION_KEY`. The sample CLI does not expose every configuration field.

## API keys

Each endpoint accepts either an inline `apiKey` or `apiKeyEnvironmentVariable`, not both.

```json
{
  "primaryVision": {
    "baseUrl": "https://vision.example.internal/v1",
    "apiKeyEnvironmentVariable": "HELIX_VISION_KEY",
    "model": "document-vision"
  }
}
```

When `apiKeyEnvironmentVariable` is set, Helix reads that environment variable and stores the value in `ApiKey`. The variable name remains on the configuration. A missing or empty variable is `InvalidConfiguration`. Error messages name the variable and never include the secret.

A program can also set `ApiKey` or `ApiKeyEnvironmentVariable` on the record. At extraction time an explicit `ApiKey` wins. If `ApiKey` is empty, Helix reads `ApiKeyEnvironmentVariable`.

Keys are not written to telemetry, traces, or configuration error messages. Endpoint URLs must not contain user information.

## Validation

Loading rejects:

- Files larger than 1 MiB (`HelixConfiguration.MaxFileBytes`)
- Invalid JSON, a non-object root, unknown properties, and duplicate properties
- Values of the wrong JSON type
- Base URLs that are not absolute HTTP or HTTPS
- Embedding dimensions other than 256, 512, 768, 1024, 1536, or 2048
- Embedding context limits outside 1–128000 and batch sizes outside 1–256
- A tokenizer path that is missing, empty, or larger than 32 MiB
- Non-positive timeouts, disk quotas, memory budgets, and retry delays
- Retry limits outside 0–10 and parallelism outside 1–256
- An explicit `tessDataPath` that does not exist

Failures throw `HelixException` with `Kind = InvalidConfiguration`. Messages name the property or rule. They do not include API keys or raw JSON values.

`embeddings.maxContextTokens` is the model context ceiling, default 128000. It is not a chunk size. Helix embeds each structural unit or subsection as a whole. A unit is divided only when it exceeds that ceiling, and the cut follows a line, sentence, lexeme, or grapheme boundary.

Token counts use `Embeddings.TokenCounter` when the caller sets that callback. Otherwise Helix loads `embeddings.tokenizerPath`, which may be a Hugging Face `tokenizer.json` or a tiktoken encoding file. If neither is set, Helix uses a scalar estimate. The callback is not a JSON property.

`trace` and `inferenceTelemetry` are callbacks. Set them in code after loading. They are not valid JSON properties.

`programmaticOcrEnabled` controls PaddleOCR. `tesseractEnabled` controls Tesseract. Both default to true. When `tessDataPath` is omitted, Helix searches `TESSDATA_PREFIX` and common system tessdata directories. `tesseractLanguage` is a Tesseract traineddata name such as `eng`, and it is used only when `languages` is empty. `languages` uses ISO 639-1 codes or BCP 47 tags; Helix keeps the primary subtag.

Vision image `format` may be `png`, `jpeg`, `jpg`, or `webp`.

## Time spans

Durations use the invariant TimeSpan form: `00:01:00` for one minute, `00:00:00.2000000` for 200 milliseconds, and `7.00:00:00` for seven days. `resilience.extractionDeadline` may be `null`.

## File layout

| JSON property | Configuration member |
| --- | --- |
| `primaryVision` / `secondaryVision` | `PrimaryVision` / `SecondaryVision` |
| `embeddings` | `Embeddings`, including `tokenizerPath` |
| `storage` | `Storage`: `directory`, `maxDiskBytes`, `retainAfterSuccess`, `retentionPeriod` |
| `resilience` | `Resilience`: retry delays, circuit settings, `recoveryAttempts`, `extractionDeadline` |
| `limits` | `Limits`: compressed and uncompressed size, expansion ratio, nesting depth, entry count |
| `rasterizationDpi`, `maxPagePixels`, `maxPages` | Page raster and size limits |
| `programmaticOcrEnabled`, `tesseractEnabled`, `tessDataPath`, `tesseractLanguage` | OCR engines and Tesseract language data |
| `languages`, `additionalVocabulary` | Language selection |
| `maxDegreeOfParallelism`, `maxMemoryBytes` | CPU and memory budgets |
| `generateLexemes`, `generateTrigrams` | Local retrieval records |
| `imageProfile`, `interpretFigures`, `detectHandwriting`, `containsHandwriting`, `containsSpecializedNotation`, `inkColors` | Image and handwriting options |
| `minimumNativeTextLength` | Native text length required before a PDF or SVG page skips recognition |
| `secondaryDisagreementThreshold` | OCR and vision disagreement that triggers the secondary endpoint |
| `customSystemPrompt` | Optional vision system prompt |
| `includeFigureImages` | Whether encoded figure images are included in the result |

`inkColors` entries have `name`, `red`, `green`, `blue`, and `tolerance`.

Property names are camelCase. Matching is case-insensitive. Comments and trailing commas are not allowed.

## CLI

```bash
dotnet run --project src/Helix.Cli -- invoice.pdf --config helix.json
dotnet run --project src/Helix.Cli -- invoice.pdf --config helix.json --parallel 2 --vision-model document-vision-v2
```

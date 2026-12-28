# Helix

Helix is a multiplatform .NET library for extracting structured content from Word (`.docx`), PDF, JPEG, PNG, TIFF, SVG, and email (`.eml`) documents. Chat and email screenshots are segmented by party. It prefers a usable native text layer, falls back to rasterization and programmatic OCR, and can call a caller-supplied OpenAI-compatible vision endpoint. Every successful call returns a document with reading order, bounding boxes, confidence, and provenance. When retrieval output is enabled, the same result also carries structure-preserving embedding units, lexemes, and character trigrams. Failures return one typed error. Helix does not host models, persist results, or call a default cloud model provider.

## Requirements

- .NET 10 SDK
- Windows, Linux, or macOS

## Build and test

```bash
dotnet test Helix.slnx
```

## Use the library

```csharp
using Helix;

var extractor = new HelixExtractor();
var config = HelixConfiguration.Default;
config.PrimaryVision = new VisionEndpoint
{
    BaseUrl = "https://vision.example.internal/v1",
    ApiKey = Environment.GetEnvironmentVariable("HELIX_VISION_KEY"),
    Model = "document-vision",
    Image = new VisionImageSettings
    {
        Format = "jpeg",
        Quality = 80,
        MaxWidth = 1280,
        MaxHeight = 1280,
        MaxEncodedBytes = 1_500_000
    },
    Timeout = TimeSpan.FromSeconds(60),
    RetryLimit = 2
};

var result = await extractor.ExtractAsync("scan.jpg", config);
if (!result.Succeeded)
{
    Console.WriteLine($"{result.Error.Kind}: {result.Error.Message}");
    return;
}

foreach (var page in result.Document.Pages)
{
    foreach (var block in page.Blocks)
        Console.WriteLine($"{block.Id}: {block.Type} {block.Text}");
}
```

Settings can be loaded from `helix.json` with `HelixConfiguration.Load` or `LoadAsync`. See [docs/configuration.md](docs/configuration.md). A program or CLI flag can override any loaded value.

The primary vision endpoint is required when a page needs recognition or figure interpretation. Born-digital Word and PDF pages, and SVG pages with native text, do not call it unless figure interpretation is requested. A secondary endpoint is optional and is used only when the primary result looks uncertain. Each endpoint has its own image size and format settings.

`ImageProfile` selects photograph or screenshot preprocessing. `Auto` classifies each page. `Languages` accepts BCP 47 codes for the 24 official EU languages. When omitted, Helix infers the language of each line from the bundled dictionaries.

Handwriting detection runs automatically. `ContainsHandwriting` forces the handwriting path for the whole document. Handwritten regions are recognized with RGB channel masks and dictionary disambiguation.

`ExtractAsync` returns the document in memory. `ExtractStoredAsync` runs the same extraction and returns a `HelixExtraction` handle. The caller reads pages, embedding units, lexemes, trigrams, and telemetry from that handle. Disposing the handle deletes the store unless `Storage.RetainAfterSuccess` is set.

If an extraction fails after some pages are committed, Helix retains the store and returns a `RecoveryId`. `ResumeAsync` reopens that store and continues from the last committed stage. `ExtractResumableAsync` still accepts a caller-held checkpoint. A checkpoint or recovery identifier is rejected when the document or configuration does not match.

## Sample CLI

```bash
dotnet run --project src/Helix.Cli -- invoice.pdf
dotnet run --project src/Helix.Cli -- invoice.pdf --config helix.json
dotnet run --project src/Helix.Cli -- photo.jpg --profile photo --vision-url https://vision.example.internal/v1 --vision-model document-vision --vision-key "$HELIX_VISION_KEY" --json
```

## What Helix does

- Rejects zip bombs, PDF expansion attacks, and oversized images with streaming limit checks
- Disarms Word macros, ActiveX, and external relationships, removes PDF JavaScript and launch actions, and sanitizes SVG
- Extracts headings, lists, nested tables, forms, charts, diagrams, and embedded images
- Separates chat turns and email messages by party, including quoted replies and attachment names
- Rasterizes PDF pages and decodes JPEG, PNG, multi-page TIFF, and SVG
- Runs Tesseract and PP-OCRv6 programmatic OCR, with PP-OCRv5 models for Greek and Bulgarian
- Prepares scans, photos, and screenshots with OpenCV when the native runtime is available
- Fuses native, OCR, and vision hypotheses using documented preference rules
- Records indent, italic and underlined text, formulas, list markers, and legal sigils
- Builds embedding units from document structure, including a whole heading or legal subsection, and keeps each formula, list item, and message whole
- Computes lexemes for the 24 official EU languages and English, and character trigrams that stay inside each structural element
- Calls a caller-supplied OpenAI-compatible embedding endpoint with text only

See [docs/execution.md](docs/execution.md) for the execution model, [docs/configuration.md](docs/configuration.md) for `helix.json`, and [docs/vision-contract-v2.md](docs/vision-contract-v2.md) for the vision response contract.

Tesseract is enabled by default. Helix resolves language data from `TessDataPath`, `TESSDATA_PREFIX`, or a system tessdata directory. If no language data is found, Tesseract is skipped and the remaining OCR engines continue. This repository is validated on Linux. Windows and macOS remain portable targets.

Dictionary sources and licenses are listed in `src/Helix.Adapters/Dictionaries/NOTICE.txt`.

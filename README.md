# Helix

Helix is a .NET library for extracting structured content from Word (`.docx`), PDF, JPEG, PNG, TIFF, SVG, and email (`.eml`) documents. Chat and email screenshots are segmented by party. Native `.eml` files are parsed from RFC 5322 headers and MIME parts. Helix prefers a usable native text layer, falls back to rasterization and OCR, and can call a caller-supplied OpenAI-compatible vision endpoint. Every successful call returns a document with reading order, bounding boxes, confidence, and provenance. The same result also carries structure-preserving embedding units. Lexemes and character trigrams are included unless those generators are turned off. Embedding vectors are added only when an embedding endpoint is configured. Failures return one typed error. Helix does not host models or call a default cloud model provider. `ExtractStoredAsync` writes an invocation store on disk; disposing the returned handle deletes that store unless retention is enabled.

The supported entry point is `HelixExtractor`. `Helix.Processing` modules are implementation details used by tests.

## Requirements

- .NET 10 SDK
- Windows, Linux, or macOS
- This repository is validated on Linux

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

Settings can be loaded from `helix.json` with `HelixConfiguration.Load` or `LoadAsync`. See [docs/configuration.md](docs/configuration.md). A program or CLI flag can override any loaded value. `Load` validates the file immediately. Extraction validates the configuration again.

A rendered page requires `PrimaryVision`. If that endpoint is missing, extraction fails with `VisionEndpointFailure`. Born-digital Word and PDF pages, SVG pages with native text, and `.eml` files do not call vision unless figure interpretation is requested. A secondary endpoint is optional and is used only when the primary result looks uncertain. Each endpoint has its own image size and format settings.

`ImageProfile` selects photograph or screenshot preprocessing. `Auto` classifies each page. `Languages` accepts a language code or a BCP 47 tag for the 24 official EU languages, including English. Helix keeps the primary subtag, so `en-US` is stored as `en`. When `Languages` is omitted, Helix runs Latin OCR and infers the language of each line from the bundled dictionaries.

`ProgrammaticOcrEnabled` turns PaddleOCR on or off. `TesseractEnabled` turns Tesseract on or off. Both default to true. Tesseract resolves language data from `TessDataPath`, `TESSDATA_PREFIX`, or a system tessdata directory. If language data or the native Tesseract library is missing, Tesseract is skipped and the remaining OCR engines continue.

Handwriting detection runs automatically when `DetectHandwriting` is true. `ContainsHandwriting` forces the handwriting path for the whole document. Handwritten regions are recognized with RGB channel masks and dictionary disambiguation.

`ExtractAsync` returns the document in memory. `ExtractStoredAsync` runs the same extraction and returns a `HelixExtraction` handle. The caller reads pages, embedding units, lexemes, trigrams, and telemetry from that handle. Disposing the handle deletes the store unless `Storage.RetainAfterSuccess` is set.

If an extraction fails after some pages reach the `complete` stage, Helix retains the store and returns a `RecoveryId`. `ResumeAsync` reopens that store and reuses completed pages. A page that did not complete is processed again. `ExtractResumableAsync` still accepts a caller-held checkpoint. A checkpoint or recovery identifier is rejected when the document bytes or the fingerprinted extraction settings do not match. See [docs/execution.md](docs/execution.md) for the fingerprint scope.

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
- Runs Tesseract and PaddleOCR. PaddleOCR uses PP-OCRv6 for Latin and PP-OCRv5 for Greek and Cyrillic
- Prepares scans, photos, and screenshots with OpenCV when the native runtime loads, and falls back to the Skia path otherwise
- Fuses native, OCR, and vision hypotheses using the preference rules in the extraction pipeline
- Records indent, italic and underlined text, formulas, list markers, and legal sigils
- Builds embedding units from document structure, including a whole heading or legal subsection, and keeps each formula, list item, and message whole
- Computes lexemes for the 24 official EU languages, including English, and character trigrams that stay inside each structural element
- Calls a caller-supplied OpenAI-compatible embedding endpoint with text only

See [docs/execution.md](docs/execution.md) for the execution model, [docs/configuration.md](docs/configuration.md) for `helix.json`, and [docs/vision-contract.md](docs/vision-contract.md) for the vision response contract.

Dictionary sources and licenses are listed in `src/Helix.Adapters/Dictionaries/NOTICE.txt`.

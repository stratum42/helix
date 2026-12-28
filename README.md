# Helix

Helix is a multiplatform .NET library for extracting structured content from Word (`.docx`) and PDF documents. It prefers a usable native text layer, falls back to rasterization and programmatic OCR, and can call a caller-supplied OpenAI-compatible vision endpoint. Every successful call returns an immutable document with reading order, bounding boxes, confidence, and provenance. Failures return one typed error. Helix does not host models, persist results, or call a default cloud model provider.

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

var result = await extractor.ExtractAsync("invoice.pdf", config);
if (!result.Succeeded)
{
    Console.WriteLine($"{result.Error.Kind}: {result.Error.Message}");
    return;
}

foreach (var page in result.Document.Pages)
{
    foreach (var block in page.Blocks)
    {
        Console.WriteLine($"{block.ReadingOrder}: {block.Kind} {block.Text}");
    }
}
```

The primary vision endpoint is required only when a page needs recognition or figure interpretation. Born-digital pages with a reliable text layer do not call it. A secondary endpoint is optional and is used only when the primary result looks uncertain. Each endpoint has its own image size and format settings.

`ExtractResumableAsync` accepts a caller-held checkpoint. Helix does not write checkpoints to disk. If processing stops after some pages finish, the error includes a checkpoint that can be passed back.

## Sample CLI

```bash
dotnet run --project src/Helix.Cli -- invoice.pdf
dotnet run --project src/Helix.Cli -- scan.pdf --vision-url https://vision.example.internal/v1 --vision-model document-vision --vision-key "$HELIX_VISION_KEY"
```

## What Helix does

- Rejects zip bombs and PDF expansion attacks with streaming limit checks
- Disarms Word macros, ActiveX, and external relationships, and removes PDF JavaScript and launch actions
- Extracts Word and PDF text, tables, form fields, and embedded images
- Rasterizes PDF pages with a PDFium-free Skia renderer
- Runs PP-OCRv6 programmatic OCR, with optional Tesseract
- Fuses native, OCR, and vision hypotheses using documented preference rules

Tesseract is optional. Enable it only when `TessDataPath` points at language data and the platform native runtime is available.

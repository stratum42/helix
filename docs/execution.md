# Helix execution model

Each extraction creates one `ExecutionRuntime`. The runtime owns the CPU budget, the vision-request budget, page admission, pixel-buffer pool, cancellation, and diagnostics for that call.

## Data parallelism

Pixel kernels are selected once per invocation. The runtime selects Vector512, Vector256, Vector128, or scalar code according to hardware support. Vector128 also supports ARM64. Every vector kernel has a scalar reference implementation.

Large images are divided into contiguous row ranges. The calling worker already holds a CPU permit. Additional workers start only when another permit is immediately available, so a worker never waits for a permit held by itself. Small images run inline.

## Pipeline parallelism

Pages pass through six stages connected by bounded channels:

1. Load native content and render or decode the page.
2. Correct geometry and prepare color and OCR images. OpenCV performs perspective correction, deskew, contrast, ruled-line detection, and figure-region detection when its native runtime loads. The Skia path remains the fallback.
3. Run Tesseract and PaddleOCR when enabled, then handwriting analysis, vision, and layout detection.
4. Fuse the results.
5. Encode and interpret figures and recognize text in embedded images.
6. Assemble reading order and save the page checkpoint.

After every page is committed, Helix records indent from block positions, then builds embedding units from the fused structure, lexes each structural text, and generates trigrams. Chat and email screenshots are segmented into party-separated messages before those units are built. A formula, a list item, and a message stay whole. An emphasized short line or a legal sigil can open a subsection. A unit follows the source element or subsection and is split only when that text exceeds the embedding context limit, and then only on a line, sentence, or lexeme boundary. Embedding requests send those unit texts. They do not send image bytes.

`ExtractAsync` then reads those records back and returns the document. `ExtractStoredAsync` leaves the records in the store and returns a handle. The caller reads the collections from the handle and disposes it when finished.

A page must acquire a page slot and a memory reservation before entering the pipeline. It releases both after its checkpoint is saved or when processing fails. Backpressure stops the producer when downstream queues are full.

## Execution parallelism

OCR engines, handwriting variants, vision requests, and independent figures run as explicit fork-and-join operations. Vision requests use a separate limit and do not hold CPU permits while waiting for the network.

## Sequential operations

- The producer admits pages in document order to keep admission deterministic and bounded.
- Secondary vision starts only after the primary result has been compared with OCR.
- Final reading-order assembly uses recursive spatial cuts.
- Relationships between pages are linked after all pages are available, because they depend on adjacent pages.
- Failure handling waits for every worker before disposing the document and runtime.

## Diagnostics

Set `HelixConfiguration.Trace` to receive stage duration, queue time, and the number of active CPU workers. Trace events do not contain document content or credentials.

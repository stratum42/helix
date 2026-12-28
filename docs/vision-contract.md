# Helix vision contract

Helix accepts `helix.vision.v2` and `helix.vision.v3`. A v3 response may add block type `formula` and span fields `bold`, `italic`, `underline`, and `formula`. A v2 response is mapped with empty formatting.

Helix sends page or figure images to a caller-supplied OpenAI-compatible chat-completions endpoint. The model must return a single JSON object that matches this contract. Responses that omit required fields, use unknown properties, or use another contract version are rejected as vision-endpoint failures.

Helix never defaults to OpenAI, ChatGPT, or `api.openai.com`. The caller supplies the base URL, API key, and model name.

## Coordinates

Every `box` is `[x, y, width, height]` with values normalized to `0..1` relative to the encoded image that was sent. Helix converts those boxes to pixel coordinates of that encoded image. The extraction pipeline later maps the pixels back to the page.

A box is invalid when any value is outside `0..1`, when width or height is negative, or when the box extends past the right or bottom edge.

## Envelope

```json
{
  "contract": "helix.vision.v3",
  "modelVersion": "document-vision",
  "interpretation": "optional figure summary",
  "blocks": []
}
```

| Field | Required | Notes |
| --- | --- | --- |
| `contract` | yes | Must be `helix.vision.v2` or `helix.vision.v3`. |
| `modelVersion` | no | Copied into provenance when present. |
| `interpretation` | figure requests | Required for figure requests when `blocks` is empty. |
| `blocks` | transcription and handwriting | Hierarchical content. Nested content uses `children` or table cell `content`. |

Unknown properties are rejected. Markdown fences around the JSON object are stripped before validation.

## Blocks

Each block requires `type` and `box`. `confidence` is a number from `0` to `1`. When omitted, Helix records `0.5`.

`type` is one of:

- `paragraph`, `heading`, `orderedList`, `unorderedList`, `listItem`
- `header`, `footer`, `caption`, `annotation`
- `table`, `picture`, `chart`, `diagram`
- `form`, `formField`
- `formula` in a v3 response

Optional block fields:

| Field | Notes |
| --- | --- |
| `id` | Stable identifier when the model can supply one. |
| `text` | Plain text of the element. |
| `handwriting` | Optional. `printed` or `handwritten`. |
| `language` | Language code when known. Helix stores the primary subtag. |
| `level` | Heading level. |
| `lines` | Optional line and span breakdown. |
| `cells` | Required in practice for tables. |
| `chart` | Chart structure. |
| `diagram` | Nodes and edges. |
| `form` | Form fields. |
| `image` | Alternative text for pictures. |
| `children` | Nested blocks. Maximum depth is 8. |

## Lines and spans

```json
{
  "text": "Invoice 1842",
  "confidence": 0.93,
  "box": [0.10, 0.08, 0.40, 0.04],
  "spans": [
    { "text": "Invoice", "confidence": 0.95, "box": [0.10, 0.08, 0.18, 0.04], "bold": true }
  ]
}
```

A v3 span may include `bold`, `italic`, `underline`, and `formula`.

## Tables

```json
{
  "type": "table",
  "confidence": 0.9,
  "box": [0.08, 0.30, 0.84, 0.40],
  "cells": [
    {
      "row": 0,
      "column": 0,
      "rowSpan": 1,
      "columnSpan": 2,
      "isHeader": true,
      "text": "Quarter",
      "confidence": 0.92,
      "box": [0.08, 0.30, 0.84, 0.06]
    }
  ]
}
```

`row` and `column` are zero-based. `rowSpan` and `columnSpan` default to 1 and must be positive.

## Charts, diagrams, and forms

Charts include `chartType`, `title`, `xAxis`, `yAxis`, `legend`, and `series`. Each point may include `category`, `x`, `y`, `label`, `valueKind` (`exact`, `estimated`, or `unknown`), `confidence`, and `box`.

Diagrams include `nodes` with `id`, `label`, `box`, and `confidence`, and `edges` with `from`, `to`, optional `label`, `directed`, and `confidence`.

Forms include `name` and `fields`. Each field has `fieldType` (`text`, `checkbox`, `radio`, `choice`, `signature`, or `button`), `value`, `options`, `selected`, `isEmpty`, `box`, and optional `labelBox`.

## Request kinds

Helix selects the prompt from the request kind:

- transcription: full page hierarchy. The prompt asks for `helix.vision.v3` and accepts `helix.vision.v2`.
- figure: interpretation plus optional chart or diagram structure. The prompt asks for `helix.vision.v2`.
- handwriting: transcription with optional printed or handwritten labels and the caller or detected languages. The prompt asks for `helix.vision.v2`.

## Validation failures

Helix rejects the response when:

- the contract string is missing or is neither `helix.vision.v2` nor `helix.vision.v3`
- a required box or type is invalid
- a handwriting label is present and is not `printed` or `handwritten`
- a table span, diagram node id, or form field type is invalid
- the payload exceeds 4,000 blocks or 8 nesting levels
- transcription or handwriting responses contain no blocks

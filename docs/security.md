# Security: reading files you did not write

This page is for deciding whether to trust OneImage with untrusted files,
such as uploads. It collects what protects you and where the evidence is.

## In short

- **Managed, bounds-checked parsing.** No native code. `unsafe` is confined to
  SIMD kernels that run on already-validated buffers and never parse.
- **Limits are on by default,** and declared sizes are checked before the
  memory they describe is allocated.
- **Bad input raises typed errors.** Anything else is a bug: please
  [report it](#reporting-a-vulnerability).
- **Fuzzed.** The decoders and parsers have fuzz targets, and the
  [campaign figures](#published-campaign-figures) are published, from the
  1.0 release campaign over the core codecs to later per-format runs.
- **Before you expose it:** the default limits are generous. Set your own,
  pass a `CancellationToken` with a timeout, and read
  [what to plan for](#what-to-plan-for).

## What untrusted input can and cannot do

A file can make the library spend memory and time, up to the limits below, and
can make a load or a later read fail with a typed error.

It should not be able to read or write outside a buffer, crash the process,
overflow the stack through deep nesting, or raise an undocumented exception.
Any of these is a bug, as is getting past a limit
([security policy](../SECURITY.md)).

- Container parsing, entropy decoding, metadata and ICC parsing are safe C#
  with explicit length checks and checked arithmetic on sizes from input.
- The only `unsafe` code is in `src/OneImage/Kernels/`.
- The library calls no native code of its own. Packages that handle fonts use
  `RecursiveAI.OneFont`; the PDF package uses `RecursiveAI.OnePdf`.
- SVG documents cannot make the library open a file or URL; `<!DOCTYPE>` and
  custom entities are refused ([SVG](svg.md)).

## Limits that are on by default

Going past a limit throws `ImageLimitException`, except where a row says the
content is skipped or reduced.

### All images: `ImageLimits`

| Limit | Default |
|---|---|
| Pixels per frame (`MaxPixelsPerFrame`) | 2²⁸ (2²⁶ in the browser) |
| Width or height (`MaxDimension`) | 65,535 |
| Frames (`MaxFrames`) | 1,000 |
| Pixels over all frames (`MaxTotalPixels`) | 2³⁰ (2²⁷ in the browser) |
| Metadata (`MaxMetadataBytes`) | 16 MB |
| Inflate/LZW output vs. input (`MaxExpansionRatio`) | 1,100 |

Change them per call with `LoadOptions.Limits`, or globally with
`ImageConfiguration.Default.Limits` ([guide](guide.md#limits)). They apply to
the add-on formats too, on top of each package's own limits.

### AVIF headers

`Identify` reads AVIF descriptions under `ImageLimits` and fixed bounds on
box sizes and counts ([AVIF](avif.md#limits)).

### Photoshop files: `PsdLimits`

Pass to `new PsdFormat(limits)` or set `PsdReadOptions.PsdLimits`
([PSD](psd.md)).

| Limit | Default |
|---|---|
| Layers / group nesting | 20,000 / 64 |
| One opaque block / all blocks | 64 MiB / 256 MiB |
| Decoded channel bytes, total / one channel | 16 GiB / 1 GiB |
| Descriptor depth / items | 32 / 65,536 |
| Effects drawn per layer | 32 (the rest are not drawn) |

### SVG: `SvgLimits`

Pass to `new SvgFormat(limits)` ([SVG limits](svg.md#limits)).

| Limit | Default |
|---|---|
| Document, also after gzip decompression | 32 MiB |
| Elements / nesting depth | 500,000 / 256 |
| Attributes per element / name length / namespaces | 512 / 256 / 256 |
| Root tag scan | 1 MiB |
| Instantiated elements / reference depth / layer depth | 500,000 / 32 / 32 |
| Path segments / text characters | 4,000,000 / 1,000,000 |
| CSS bytes / rules / selector match steps | 2 MiB / 20,000 / 100 million |
| Embedded images: depth / each / total | 3 / 16 MiB / 64 MiB |
| Filter pixels / primitives / nesting | 64 × 2²⁰ / 256 / 4 |
| Pattern tile pixels | 16 × 2²⁰ (larger is drawn coarser) |

### PDF: `PdfRenderLimits`

Set `PdfRenderOptions.Limits` and pass the options to `new PdfFormat(options)`
([PDF limits](pdf.md#limits)). OnePDF's own limits bound parsing.

| Limit | Default |
|---|---|
| File size (`MaxFileBytes`) | 1 GiB |
| One image (`MaxImagePixels`) | 2²⁶ pixels (a larger one is skipped) |
| Image pixels decoded per read (`MaxDecodedImagePixels`) | 2²⁹ |
| Pictures cached per page (`MaxCachedPixels`) | 2²⁶ pixels (dropped or reduced) |
| Group, mask and pattern nesting / clip depth | 24 / 4,096 |
| Pattern tile side / copies | 2,048 px (drawn coarser) / 64 (rest not drawn) |
| Stream filter chain (`MaxFilterChain`) | 16 |

### Web middleware

The defaults assume a public endpoint. Change them in `OneImageOptions`
([security defaults](web.md#security-defaults)).

| Setting | Default |
|---|---|
| Output width and height / pixels | 4,096 / 16,777,216 |
| Source file (`MaxSourceBytes`) | 64 MiB |
| Source decoding (`SourceLimits`) | 2²⁷ pixels per frame, 2²⁸ total, 500 frames |
| Query string (`MaxQueryLength`) | 1,024 characters |
| Request signing (`HmacSecretKey`) | **off** until you set a key |

With a key, every request that carries commands needs a valid HMAC over its
path and query (SHA-256 by default, or SHA-384/512), compared in constant time,
or gets 403. Tokens do not expire; rotate the key to revoke them. Without a key,
anyone can create cache entries, so sign requests or allow presets only on a
public site.

### Other formats

- Metafiles: `MetafileLimits`, for example 256 MiB per file, 4,000,000 records
  and a total work budget ([metafiles](metafile.md)).
- JPEG 2000 and JBIG2 inside PDFs: fixed bounds ([JPEG 2000](jpx.md),
  [JBIG2](jbig2.md)).
- Fonts and text: bounded tables, nesting and work ([text](text.md)).

## What to plan for

- The default frame limit allows 2²⁸ pixels, hundreds of MiB once decoded.
  Set limits that match what your service accepts.
- `ImageLimits.Unrestricted` removes the configurable bounds (engine caps of
  2²⁴ per dimension and 2²² tiles per frame remain). Never use it on untrusted
  input.
- A refusal is not always cheap. For example, SVG text multiplied through `use`
  allocates about 1.2 GiB over 1.4 s before it is refused
  ([SVG limits](svg.md#limits)).
- **PDF:** a page whose images were left out renders without them. From 1.14.0,
  `PdfRenderOptions.OmittedContent` can report them and
  `ThrowOnOmittedContent` can fail the read instead
  ([PDF](pdf.md#images-that-are-left-out)).
- Codecs you register yourself run outside these protections.

## Errors

| Exception | A hostile file raises it when |
|---|---|
| `ImageFormatException` | the data is unrecognized or damaged (fonts raise the derived `FontFormatException`) |
| `ImageLimitException` | a limit is exceeded |
| `ImageOperationException` | the request cannot be done with this image |
| `ImageSourceChangedException` | a file loaded by path changed before its pixels were read |

All four derive from `ImageException`. I/O exceptions and `OperationCanceledException` pass
through.

Loading is lazy: a damaged file can load and then fail when pixels are read,
for example at `Save`. To fail up front, load with
`new LoadOptions { Validate = true }` (costs a full decode). `TryLoad` and
`TryIdentify` return `false` for format and limit errors
([errors](guide.md#errors)).

## Fuzzing

The targets use libFuzzer with SharpFuzz. Any exception other than the
documented ones, a hang or a memory blow-up counts as a finding.
[fuzz/README.md](../fuzz/README.md) describes each target and how to run it.

- Images: `jpeg`, `png`, `gif`, `webp`, `tiff`, `bmp`, `ico`, `psd`, `jpx`,
  `jbig2`
- Vector and documents: `svg`, `svg-xml`, `svg-render`, `pdf`, `emf`, `wmf`
- Compression and metadata: `inflate`, `lzw`, `brotli`, `icc`, `exif`
- Fonts and text: `font`, `sysfont`, `breaking`, `bidi`, `complex`, `richtext`

### Published campaign figures

These are the runs recorded in this repository, on the code of their time. They
are not a claim about every release.

| Target | Duration | Executions | Findings | Record |
|---|---|---|---|---|
| `jpeg` | 10 min | 1.9 million | none | 1.0 release campaign |
| `png` | 10 min | 14.3 million | none | 1.0 release campaign |
| `gif` | 10 min | 246,000 | none | 1.0 release campaign |
| `webp` | 10 min | 688,000 | none | 1.0 release campaign |
| `tiff` | 10 min | 3.7 million | none | 1.0 release campaign |
| `bmp` | 10 min | 14.9 million | none | 1.0 release campaign |
| `ico` | 10 min | 15.4 million | none | 1.0 release campaign |
| `inflate` | 10 min | 11.7 million | none | 1.0 release campaign |
| `lzw` | 10 min | 22.9 million | none | 1.0 release campaign |
| `icc` | 10 min | 177,000 | none | 1.0 release campaign |
| `exif` | 10 min | 24.8 million | none | 1.0 release campaign |
| `svg-xml` | 10 min | 7.2 million | see below | [SVG](svg.md#limits) |
| `svg-render` | 10 min | 1.1 million | see below | [SVG](svg.md#limits) |
| `svg` (path data) | 10 min | 3.7 million | see below | [SVG](svg.md#limits) |
| `font` | 5 min | 193,000 | see below | [SVG](svg.md#limits) |
| `pdf` | 10 min | 85,718 | none | [PDF](pdf.md#fuzzing) |
| `psd` | several 10 min runs | 2,716 to 61,770 per run | two, fixed | [PSD](psd.md) |
| `jpx` | 10 min | not recorded | none | [changelog](../CHANGELOG.md) |

- The four SVG-page runs together found three problems, all fixed: two
  documents with an oversized font size that raised an untyped exception, and a
  skewed pattern that took 69 seconds to draw.
- The PSD findings were a hue/saturation value out of range and a contour point
  that was not a number. Both raised an untyped exception.
- Also recorded in the [changelog](../CHANGELOG.md): `emf`/`wmf` fuzzing found
  three ways to raise an untyped exception while drawing, and a fuzz-found font
  cost seconds to shape. All are fixed.
- The 1.0 release campaign ran the eleven core targets for 10 minutes each with
  no crash, hang or out-of-memory. An earlier first campaign over the same
  targets found two memory problems, both fixed before 1.0: an ICC transform
  cache without a size bound (now a byte-bounded cache) and memory kept after
  repeated GIF decodes (a long-running test now checks steady memory).
- No campaign figures are published for the remaining targets (`jbig2`,
  `brotli`, `emf`/`wmf` beyond the findings above, `sysfont`, `breaking`,
  `bidi`, `complex`, `richtext`).

## Regression files and conformance tests

Limits and hostile inputs have tests, many of which build their files in code
(for example the [PSD](psd.md), [SVG](svg.md#limits), [PDF](pdf.md#limits) and
[JBIG2](jbig2.md#limits) limit tests). Committed damaged and fuzz-found files
include:

| Files | Test that reads them |
|---|---|
| `tests/testdata/edgecases/` | `MalformedAndEdgeCaseTests` |
| `tests/testdata/gif/` | `GifTestdataTests` |
| `tests/testdata/fuzz/jpeg-staged-tail-damage.bin` | `JpegStagingTests` |
| `tests/testdata/metafile/fuzz-*` | `TestDataTests` (metafile) |
| `tests/testdata/psd/fuzz-*` | `HostileFileTests` |
| `tests/testdata/svg/` | `SvgLimitsTests` |
| `tests/testdata/svgpath/` | `PathTests` |
| `tests/testdata/breaking/fuzz-*` | `LineBreakingTests` |

Public conformance work checks that valid input is read correctly. It is
evidence of correctness, not of safety.

- **[resvg test suite](svg.md):** 1,513 of 1,706 files passed (88.7%) at the SVG
  package's first release ([changelog](../CHANGELOG.md)), with the exclusions
  and tolerance stated there and in the SVG page.
- **[psd-tools test files](psd.md):** 315 of 316 load; the other is a
  multichannel file, which is not supported.
- **[PDF spec-truth tests](pdf-spec-truth.md):** generated pages whose correct
  pixels follow from the PDF specification.

## Reporting a vulnerability

Report it privately, as described in the [security policy](../SECURITY.md).
Please do not open a public issue.

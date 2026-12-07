# OneImage

**A pure-managed .NET image library: one-line thumbnails, crops and
conversions, and lazy, tiled, streaming load, edit and render on the
same engine.** PNG, JPEG, WebP, GIF, TIFF, BMP and ICO, with ICC color
management. Pure C# with no dependency beyond .NET itself; untrusted
files are read through bounds-checked managed code. It also includes
vector drawing and a layered document model (`OneImage.Layers`: pixel,
group, fill and adjustment layers, masks, clipping and blend modes,
rendered on demand).

How many times faster OneImage is than ImageSharp 3.1.12 on each
benchmark task (log scale, higher is better; slower tasks and ties are
marked):

![Bar chart: how many times faster OneImage is than ImageSharp on each benchmark task, log scale, higher is better. Almost every bar is a win; one task is a tie and one, where ImageSharp skips the ICC color conversion, is slower.](https://raw.githubusercontent.com/recursive-ai-oss/oneimage-csharp/v1.11.8/docs/img/oneimage-hero-light.svg)

[Full results, with memory, the losses and the method](https://github.com/recursive-ai-oss/oneimage-csharp/blob/v1.11.8/docs/performance.md)

## Install

```sh
dotnet add package RecursiveAI.OneImage
```

The package is `RecursiveAI.OneImage`; the namespace is `OneImage`
(`using OneImage;`).

Target framework `net10.0`.

## Quick start

```csharp
using OneImage;

// A 400 px wide thumbnail, upright, in sRGB, without EXIF/GPS, written as WebP.
Image.Thumbnail("in.jpg", 400).Save("thumb.webp");

// Load, edit, save. Nothing is decoded until Save.
Image.Load("in.jpg")
    .Resize(width: 1200)
    .Rotate(90)
    .Save("out.png");

// Format and quality.
Image.Load("in.png").Save("out.jpg", new SaveOptions { EncoderOptions = new JpegEncoderOptions { Quality = 85 } });
```

The format of `Save` follows the file extension. For streams and buffer
writers, name it: `image.Save(stream, PngFormat.Instance)`.

## What is new in 1.11.8

- **Fixed: `BokehBlur(components: 1)`** drew dark square halos around bright points; it is now a soft blob. Other component counts are unchanged. (1.11.7 carried this fix but was not published.)

## What was new in 1.11.6

Features for hosts that render HTML and SVG, and a stroke fix.

- **Fixed: strokes wider than the curve they follow** (an arc stroked wider than its radius) cover everything the pen sweeps, with no holes near the center. Ordinary strokes are unchanged.
- **New: `SrcOverArithmetic.Shift`**, an opt-in 8-bit source-over that matches browser canvases bit for bit.
- **New in the SVG package:** bounding boxes of every element (`SvgElementBounds`), drawing outside the viewport for `overflow: visible` (`SvgOverflowRender`), font-family aliases and host font faces, and `baseline-shift` keywords and percentages.

## What was new in 1.11.5

Drawing and decoding fixes.

- **Fixed: antialiased edges no longer depend on where a shape is drawn or what else is in its path.** The same shape moved by a whole number of pixels, or drawn alone instead of inside a longer path (a glyph in a line of text), gives identical pixels. Edge pixels of drawings and text change by at most one level on most pixels compared with 1.11.4.
- **Fixed: GIF frames without a color table** decode as in browsers instead of throwing.
- **New: SVG `display: contents`.**
- Faster tile rasterization on most drawing rows; the changelog lists the two rows that are slower.

## What was new in 1.11.4

A correctness release: more than a hundred behaviors that differed from the specifications or from this library's own documentation are fixed. The full list is in the changelog.

- **Hostile input:** a PDF page whose content names a filter thousands of times is refused at once (`PdfRenderLimits.MaxFilterChain`), and an APNG whose frames would pass the total pixel limit is refused when its animation header is read.
- **New pixel format `GrayAlpha16`:** 16-bit gray with alpha, read and written by PNG and TIFF (16-bit gray+alpha TIFFs used to be refused).
- **Metadata and codecs:** PNG `eXIf` orientation is reported and kept on save; EXIF tags with the wrong type read as null; stricter APNG, WebP and ICO structure checks; BMP v3 bitfield alpha.
- **Color:** conversions through lookup-table ICC profiles are closer to exact evaluation (table profiles are interpolated trilinearly, on a finer RGB grid), half-float to 16-bit rounds as documented, and the first CMYK conversion in a process is faster.
- **PDF:** nested non-isolated transparency groups, soft-mask transfer functions, shading-pattern graphics state, ICC profiles named "sRGB" that are not sRGB, per-format decoder settings, and `PdfImageCodecs.RegisterDefaults()` is public. Very long strokes take far less memory.
- **SVG:** variable fonts, color fonts (COLR v1, OpenType SVG, CBDT, sbix), CSS font matching, Arabic spacing and `dx`, vertical text, and bounding boxes for filters, clips and hidden elements.
- **Metafile, ops, web:** EMF text records and EMF+ pixel-offset modes per the specifications, case-insensitive font substitution, lower-case snake_case graph descriptors, `Threshold(linear: true)` as documented, and `rmode=stretch` as `fit=stretch`.
- `RecursiveAI.OneImage.Text` now requires `RecursiveAI.OneFont` 1.6.0 or later.

## What was new in 1.11.2

- **Fixed: a small PDF could exhaust memory while a page was drawn** (`RecursiveAI.OneImage.Pdf`). Every decoded image stayed alive until the page ended, so an inline image inside a form or Type 3 glyph drawn thousands of times, or many large images on one page, could take gigabytes. Each image is now decoded once per page read and its samples released as soon as its picture is built, and the new `PdfRenderLimits.MaxDecodedImagePixels` refuses a page that would decode more than 2^29 image pixels in one read.

## What was new in 1.11.1

- **Fixed: crafted metafiles could throw `OverflowException`.** An EMF pen record with an extreme width, and a few other extreme integer fields in EMF, EMF+ and WMF records, threw an untyped exception instead of drawing or reporting a damaged object. They are now handled as Windows does, and damaged data fails with the library's typed errors.

## What was new in 1.11.0

- **New package: `RecursiveAI.OneImage.Metafile`.** Reads Windows metafiles (EMF, EMF+ including dual files, and WMF) as images drawn at the requested size, and exposes each picture as a documented, device-independent stream of drawing commands for vector output. Checked against renders from Windows GDI and GDI+.
- **Browser (WebAssembly):** work always runs on the calling thread there, so raising the degree of parallelism no longer fails, and the default pixel limits are lower in the browser. See the browser page in the docs.
- The PDF package required OnePDF 1.18.0 or later, and the text package OneFont 1.4.0 or later (from 1.11.4 the text package requires OneFont 1.6.0 or later).

## What was new in 1.10.5

- **Fixed: large PNGs failed in the browser (WebAssembly) runtime.** Decoding a PNG of one megapixel or more, and region reads, crops or thumbnails of a decoded frame of 16 MiB or more (such as a 600 dpi scan), threw `PlatformNotSupportedException` there, because the decoder waited on background work and the browser runtime has a single thread. The browser now decodes these in order; the pixels are the same and other platforms are unchanged. A browser smoke test now runs in CI.

## What was new in 1.10.4

- **Fixed: 16-bit and floating-point images in linear light could still differ by one bit between platforms.** The remaining color transfer tables and functions (16-bit decode, linear-to-8-bit, sRGB for 16-bit and float pixels, gamma, levels, ICC curves, the Lab cube root) no longer use the platform math library; they use my own correctly rounded power and cube root, so results are the same on every platform. Tables keep their 1.10.3 values; 16-bit and float results change on x64 by at most one unit in the last place in 0.002% of values, where the old math library rounded wrongly.

## What was new in 1.10.3

- **Fixed: linear-light results on 8-bit images could differ by one bit between platforms.** The sRGB tables used by resizes, blurs and other linear-light operations were computed at startup with the platform math library, which rounds slightly differently on macOS arm64. They are now stored as data, so these operations give the same bytes on every platform. Results on x64 are unchanged.

## What was new in 1.10.2

- **Fixed: a blur much wider than the image could crash the process.** `GaussianBlur`, `BoxBlur` and `Sharpen` on an image only a few pixels across compared with sigma or radius recursed until the stack overflowed. They now blur such images directly with the documented kernel, and any finite sigma is accepted. Every blur that finished before gives the same bytes.

## What was new in 1.10.1

- **Fixed: valid PNG files could fail to decode** (every release since 1.0.0). The deflate decoder could go out of step on compressed data that uses long codes, which some optimizing encoders produce, and the read then failed with a format error. TIFF Deflate, PSD ZIP, SVGZ and WOFF use the same decoder. In tests, whole-image reads of affected files always failed rather than returning wrong pixels. A crop, region or band read could, rarely, return wrong pixels in its last rows. See the changelog for the measurements.
- Complete reads of deflate data now verify the checksum when it is present: a wrong checksum is an error, while a missing or cut-short one after complete data is still accepted. Reads of part of a PNG cannot verify it and are covered by the chunk CRCs only.
- Fixed: an image loaded from a `Stream` could have its compressed bytes recycled while a decode was still reading them.

## What was new in 1.10.0

- **Text builds on [OneFont](https://github.com/recursive-ai-oss/onefont-csharp).** `RecursiveAI.OneImage.Text` now uses `RecursiveAI.OneFont` 1.2 or later for font parsing, OpenType shaping, bidi and line breaking instead of its own copy. Rendering is byte for byte the same, measuring a paragraph allocates about 40% less, and the public API is unchanged.
- Fixed: `TextShaping.ShapeRun` clusters no longer leave gaps when the shaper drops characters, and a character mapped past the font's glyph count is drawn as the missing glyph.

## What was new in 1.9.0

- **Give back decoded pixels per frame.** `ImageFrame.ReleaseDecodedPixels()` is public, and releasing now also clears the cached tiles of operations above the decode and of TIFF decodes, and reaches the region plane through `frame.ToImage()`.
- **Region reads without the plane, per call.** `CopyPixelsTo(destination, rect, useRegionCache: false)` reads a band or region of a large JPEG or PNG holding only the decoder's few tile rows, without changing the process-wide `ImageEngine.RegionCacheBytes`.
- Output is byte for byte the same as 1.8.1.

## What was new in 1.8.1

- **Color to gray is about 5x faster, with identical output.** Reading an 8-bit RGB or RGBA image as `Gray8`, `Gray16` or gray with alpha uses an integer vector path that gives exactly the bytes of the previous float path (checked over every RGB value and every alpha). An A4 JPEG read as `Gray8` takes 11.5 ms instead of 58 ms (10 ms as `Rgb24`).

## What was new in 1.8.0

- **Repeated region reads no longer decode again.** From the second `CopyPixelsTo` of a sub-rectangle of a large JPEG or PNG, the rows read so far are kept in a bounded per-image plane in the requested format, so further band and region reads are copies. Load plus 20 random region reads of an A4 page: JPEG 47 to 26 ms, PNG 94 to 42 ms, with peak memory 31 to 10 MB above baseline. `ImageEngine.RegionCacheBytes` (64 MiB per frame, 0 turns it off) bounds it and `Image.ReleaseDecodedPixels()` gives it back.
- **The first `Load` costs less memory.** The first PNG load in a process adds 2.3 MB instead of 11 MB, and the first JPEG load 2.5 MB instead of 6.1 MB.
- Output is byte for byte the same as 1.7.0.

## Learn more

- [Guide](https://github.com/recursive-ai-oss/oneimage-csharp/blob/v1.11.8/docs/guide.md): the lazy model, errors, operations,
  `Canvas`, metadata, color, animation, limits, AOT and trimming.
- [Layers](https://github.com/recursive-ai-oss/oneimage-csharp/blob/v1.11.8/docs/layers.md): layered documents that render on demand, with
  incremental re-rendering and an optional disk-spill store. Photoshop files
  load into them through the separate `RecursiveAI.OneImage.Psd` package
  ([PSD page](https://github.com/recursive-ai-oss/oneimage-csharp/blob/v1.11.8/docs/psd.md)).
- [Migrating from ImageSharp and System.Drawing](https://github.com/recursive-ai-oss/oneimage-csharp/blob/v1.11.8/docs/migrating.md)
- [How OneImage compares](https://github.com/recursive-ai-oss/oneimage-csharp/blob/v1.11.8/docs/comparison.md), including where the
  others are the better fit
- [Benchmarks and the method](https://github.com/recursive-ai-oss/oneimage-csharp/blob/v1.11.8/docs/performance.md)
- [Changelog](https://github.com/recursive-ai-oss/oneimage-csharp/blob/v1.11.8/CHANGELOG.md) and
  [security policy](https://github.com/recursive-ai-oss/oneimage-csharp/blob/v1.11.8/SECURITY.md)

## License

Licensed under either of [MIT](https://github.com/recursive-ai-oss/oneimage-csharp/blob/v1.11.8/LICENSE-MIT) or
[Apache-2.0](https://github.com/recursive-ai-oss/oneimage-csharp/blob/v1.11.8/LICENSE-APACHE) at your option.

Copyright (c) Recursive AI, LLC.

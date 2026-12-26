# Changelog

All notable changes are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions follow [Semantic Versioning](https://semver.org/).

## [Unreleased]

### Known faults

- **Saving a picture onto the file it was loaded from fails and deletes that file.** `Image.Load("photo.jpg").Resize(width: 50).Save("photo.jpg")` throws `IOException`, and photo.jpg is gone; `SaveAsync` does the same. An existing file can also be deleted when saving over it fails for another reason. Confirmed in 1.0.0, 1.4.0, 1.10.2, 1.15.0 and 1.16.0. Until a fix is out, save under a new name and then replace the old file ([guide](docs/guide.md#known-fault-a-failed-save-can-destroy-the-existing-file)).
- **`RecursiveAI.OneImage.Psd`: a `PsdFile.Save(path)` that fails or is cancelled leaves an existing file overwritten and incomplete.** Confirmed in 1.4.0, 1.10.2, 1.15.0 and 1.16.0. The same workaround applies.

## [1.16.0] - 2026-12-26

### Added

- `ImageEngine.ReleaseCachedMemory()` gives back the pooled buffers and caches that the library and its companion packages keep only to make later calls faster. In a test that decoded pictures and rendered text, SVG and PDF, 257 MB of live memory became 14 MB. The memory is free for the garbage collector afterwards; the process shrinks when .NET next collects.
- `Canvas.AsImage()`: a view of a canvas that copies nothing, for compositing or encoding a layer that is disposed or redrawn right after. Reading it after the canvas is written or disposed throws `ImageOperationException`. A composited layer that took 305 KB of allocations with `Snapshot()` took 12 KB.
- `CopyPixelsTo(Span<byte>, ...)` on `Image` and `ImageFrame`: straight-alpha RGBA, 4 bytes a pixel.
- `FontCollection.AddWithoutCopy(byte[])` reads a font the caller already holds in memory without copying it.
- `FrameInfo.Refusal` and `ImageFrame.Refusal`: why one page of a file was refused.
- **`RecursiveAI.OneImage.Pdf`:** `PdfRenderLimits.MaxDocumentCacheBytes` (default 128 MiB) bounds what one loaded document keeps between draws.

### Changed

- **`RecursiveAI.OneImage.Pdf`: a page that is refused no longer fails the load.** A page over the size limits is loaded as a 1 x 1 frame with a `Refusal`; reading its pixels throws `ImageLimitException` or `ImageFormatException`. A format that holds only one picture (JPEG, BMP) still saves the first page. The load fails if no page is usable. If your code relied on `Load` to reject such a file, check `Refusal`. **A page can still be missing without a `Refusal`:** a page whose page object is missing or can't be read is left out of the frame count, and the pages after it move up. A page object nested deeper than 256 levels fails the whole load.
- **`RecursiveAI.OneImage.Pdf`: PDF bytes passed as `ReadOnlyMemory<byte>` (or `byte[]`) are now read where they are. Don't change or reuse them while the image is in use.** Before, they were copied.
- **`RecursiveAI.OneImage.Pdf`:** pages drawn longest ago are dropped when a document is over `MaxDocumentCacheBytes`, and drawn again from the file, with the same pixels, when needed. `ReleaseDecodedPixels()` on a frame now frees what was kept for that page.
- Scratch arrays over 65,536 elements now come from the library's own pools instead of .NET's shared pool. They are let go by `ReleaseCachedMemory()`, or by a full garbage collection once they have been idle for 30 to 60 seconds.
- Filling and drawing on a `Canvas` allocate less: a strip of text went from 44-47 KB to 2-4 KB.

### Fixed

- **`RecursiveAI.OneImage.Pdf`: memory when drawing many pages.** Paging through a 200-page scanned file of about 130 MB, the process reached 2.1 GB and stayed there; it now peaks at 1.1 GB and holds about 0.7 GB after the last page, or 0.9 and 0.6 GB if you call `ReleaseDecodedPixels()` after each page. Each drawn scan page leaves about 33 MB for the garbage collector instead of 55 MB.
- **WebP: cancelling a lossless decode, or reading a damaged file, could throw `AggregateException`** instead of `OperationCanceledException` or `ImageFormatException`. This also affected lossy WebP with transparency. All versions from 1.0.0 to 1.15.0 are affected.
- Filling or clipping a `Canvas` with an image that turns out to be damaged could also throw `AggregateException`; it now throws the documented exception. Affected: 1.1.0 to 1.15.0.

## [1.15.0] - 2026-12-25

### Security

Files under 1 MB could take from many seconds to minutes, or gigabytes of memory, with the default limits. If you open files you did not write, update. Some files can still be costly inside the limits; those we measured are named below.

- **JPEG:** a progressive file with thousands of scans made the decoder go over the picture again for each one (70 KB: 17 seconds). The new `ImageLimits.MaxJpegScanPasses` (default 100; common files need under 10) stops such a file with `ImageLimitException`. Affected: 1.0.0 to 1.14.0.
- **Animated PNG and WebP:** making a thumbnail or saving a resized copy kept every frame decoded (500 frames in 33 KB: 2.7 GB). Frames are now let go in proportion to the size of the file, and decoded again when needed; that file still takes up to 1.1 GB. Affected: 1.14.0 and earlier.
- **ICO:** icons that share one PNG with a large color profile read that profile again for each entry, even in `Image.Identify` (31 KB: 16 seconds and over 6 GB; now 0.06 seconds and 38 MB). Affected: 1.0.0 to 1.14.0.
- **`RecursiveAI.OneImage.Svg`:** long attributes, hidden child elements and large style sheets were read again for every copy that `use` makes or every element they apply to; shapes could be painted over one another without end (under 1 KB: minutes); and embedded pictures were all kept decoded (96 pictures in under 3 MB: now refused; 16 large ones still take 9 seconds and 1.2 GB). New limits: `SvgLimits.MaxInstancedContent` (default 2^28), `SvgLimits.MaxPaintPasses` (1,000 times the picture, never less than 2^29 pixels) and `SvgLimits.MaxTotalImagePixels` (2^28). `SvgLimits.MaxCssMatchSteps` now counts applied declarations as well. Drawing just inside the paint limit can still take 40 seconds. Not fixed: SVG filters over large areas (7.5 KB) can still take over 45 seconds and 5 GB. Affected: 1.3.0 to 1.14.0.
- **`RecursiveAI.OneImage.Pdf`:** JPEG 2000 and JBIG2 pictures of under 1 KB to 1 MB could take from seconds to hours. Affected: 1.6.0 to 1.14.0.
- **`RecursiveAI.OneImage.Pdf`, pages:** a page under 50 KB could paint the same area, rebuild large patterns or make layers without end (over 60 seconds, up to 2.7 GB). The new `PdfRenderLimits.MaxPaintPasses` refuses such a page, in the measured cases within about 2 seconds and 0.5 GB. Not fixed: a stroked zigzag of 60,000 segments (122 KB) or 4,000 nested clips (20 KB) still take over 60 seconds, and 4,000 overlapping strokes in one path (578 bytes) 10 to 24 seconds. Affected: 1.6.0 to 1.14.0.
- **`RecursiveAI.OneImage.Pdf`, reading files:** OnePDF 1.29.0 limits the memory that reading takes. With the default limits a hostile file can still take about 1.5 GB (up to 4 MiB) or 4.5 GB (16 MiB or more), by OnePDF's measurements. For files from strangers, set a lower `MaxValues` in `PdfRenderOptions.DocumentLimits`.
- **TIFF:** strips, tiles and directories that pointed at the same bytes were decoded or read each time (under 1 MB: over 60 seconds, now refused or done in 0.1 seconds), and a huge tile behind a 1x1 image took 1 GB. A file of many pages or tiny tiles that stays inside the limits can still take about 7 seconds and 550 MB. Affected: 1.0.0 to 1.14.0.
- **EXIF:** many text tags pointing at one long value were decoded once each (1 MB, `Image.Identify`: 12 seconds; now 0.08 seconds). Affected: 1.0.0 to 1.14.0.
- **`RecursiveAI.OneImage.Psd`:** a few KB of vector masks, each as large as the canvas, took over 60 seconds and 4 GB; such a file is now refused, but only after up to 16 seconds and 1 GB. ZIP-compressed layers that unpack to far more than their file, and layers painted over one another, are now limited. Not fixed: 1,000 adjustment layers on an 8000x8000 canvas (58 KB) are inside the limit and take over 60 seconds. Affected: 1.4.0 to 1.14.0.
- **`RecursiveAI.OneImage.Metafile`:** repeated clips, fills and long text could take over 60 seconds from 24 KB to 815 KB; such files are now refused in under 0.2 seconds. Not fixed: four run-length bitmaps in 4.7 KB still take 2.1 GB, and a file inside the paint limit can still take many seconds. Affected: 1.11.0 to 1.14.0.
- **`RecursiveAI.OneImage.Text`, font files:** a WOFF2 collection of 182 KB ran out of memory at 6 GB (now 0.45 seconds and 395 MB), TrueType hinting could run for 17 seconds (now 0.2), and overlapping WOFF 1.0 tables were unpacked again and again (now refused). Painting of color glyphs is now bounded; a small font can still take several seconds there, and past the bound color glyphs are drawn as plain outlines. Not fixed: long text of very large composite glyphs (an 802 KB font) still takes 1.7 GB before it is refused. Affected: 1.2.0 to 1.14.0.
- **Fonts, through OneFont:** OneFont 1.10.1 also fixes small hostile fonts (1 MB or less) that could take minutes or gigabytes while loading, shaping or measuring. This reaches fonts loaded through `RecursiveAI.OneImage.Text`, and so SVG text. Affected: 1.10.0 to 1.14.0 running a OneFont older than 1.10.1 (earlier versions read fonts with their own code, which was not checked for these faults).
- **Drawing:** a long dashed stroke used gigabytes of memory (4,000 segments: 2.2 GB, now 122 MB, though it still takes about 10 seconds), and a cancellation was noticed only after the whole path. A stroke of 1,000 segments that cross each other went from about 2 GB to 61 MB. An outline that crosses itself more than 65,536 times can now get slightly different edge pixels. A solid stroke of 4,000 segments still takes about 16 seconds of processor time. Measured on 1.11.6 to 1.14.0.

### Added

- **AVIF sizes and properties.** `Image.Identify` and `Image.TryIdentify` now recognize AVIF files and report the size as displayed, the pixel format, the ICC profile, and the frames, delays and loop count of sequences. The first part of a file is enough, as long as its description is complete. AVIF pictures can't be decoded: `Image.Load` still throws `ImageFormatException` and `Image.TryLoad` still returns `false`. See [docs/avif.md](docs/avif.md).
- **Limits against costly files**, each raising `ImageLimitException`. Raise them if a file of yours is refused.
  - `ImageLimits.MaxJpegScanPasses`: 100.
  - `SvgLimits.MaxInstancedContent`: 2^28 characters of element content; `SvgLimits.MaxTotalImagePixels`: 2^28 pixels of embedded pictures.
  - `PsdLimits.MaxLayerExpansionRatio`: 100 times the file, for ZIP-compressed layers over 1 GiB.
  - `SvgLimits`, `PsdLimits`, `MetafileLimits` and `PdfRenderLimits` `.MaxPaintPasses`: 1,000 times the picture, never less than 2^29 pixels.

### Fixed

- **`RecursiveAI.OneImage.Pdf`: some fax-compressed images in PDFs were drawn wrongly**, with rows missing, moved or black, and no warning (in 1.14.0, `PdfRenderOptions.OmittedContent` could report it). All versions from 1.6.0 to 1.14.0 are affected. The fault was in OnePDF, so the package now needs OnePDF 1.29.0 or later. It concerns `CCITTFaxDecode` images in Group 3 (`/K` 0 or more):
  - with `/K 0` and fill bits before the end-of-line codes, unless the file also set `/EndOfLine true`;
  - with `/EncodedByteAlign true` and no end-of-line codes, where rows start with very long white runs (1,792 pixels or more).
- **Reading a rotated photo piece by piece could decode it once more than needed.** This affects JPEG and PNG images of about 16 to 128 MiB decoded, with EXIF orientation 3 to 8, when several regions are read from the same `Image` (`CopyPixelsTo` with a rectangle). The pixels were right. With few threads, the second such read can now hold the decoded image in memory, as other reads of rotated photos already did. All versions from 1.8.0 to 1.14.0 are affected.

### Changed

- **`RecursiveAI.OneImage.Pdf` needs OnePDF 1.29.0 or later** (before: 1.18.0). Some pages look different:
  - Default color spaces (`/DefaultGray`, `/DefaultRGB`) are honored.
  - The mark of a check box is drawn when the file gives only its character code.
  - A page whose object is so damaged that nothing of it can be drawn is no longer returned as an empty page. A file with no other page then fails to load with `ImageFormatException`.
  - A page with more than 2^19 glyphs or 2^21 drawing calls is drawn only up to that point, without an exception.
- **`RecursiveAI.OneImage.Text` needs OneFont 1.10.1 or later** (before: 1.6.0). Some text is drawn differently:
  - A variation selector no longer keeps a ligature from forming (for example `fi`, or a keycap emoji).
  - In fonts that don't classify their glyphs, combining marks no longer take up width, so missing marks leave no extra boxes or gaps.
  - `dist` adjustments now apply to Arabic, Thai and other horizontal text (narrower Urdu spaces in Nastaliq fonts), and `ja` and `ko` select the font's Japanese and Korean forms.
  - Emoji sequences that a font builds with a leading joiner are no longer dropped.
- **`RecursiveAI.OneImage.Metafile`:** large bitmaps drawn scaled can differ from 1.14.0 where a sample falls exactly between two source pixels, and by one level with smooth scaling.
- **Update if you verify PDF signatures.** OnePDF 1.4.0 to 1.28.3 can report a changed PDF as validly signed ([security advisory](https://github.com/recursive-ai-oss/onepdf-csharp/security/advisories/GHSA-4xxm-mr33-5crv)). OneImage itself doesn't verify signatures, but an application that does so with the OnePDF version this package brings in was affected. OnePDF 1.29.0 has the fix.

## [1.14.0] - 2026-12-23

### Added

- `RecursiveAI.OneImage.Pdf`: `PdfRenderOptions.OmittedContent` records the images left out of a page or drawn incompletely, and `PdfRenderOptions.ThrowOnOmittedContent` makes rendering fail on a left-out image instead. Each entry gives the page, the reason (over `MaxImagePixels` or another limit, damaged data, no decoder for the filter, or data that decoded only partly and was drawn as far as it went), the filter, the declared size and the object number. Without either option a page whose images were left out still renders without them, as before, which for a scanned page can mean a blank page; the defaults draw exactly as 1.13.0 did. With either option set, running out of memory while an image is decoded is thrown as `OutOfMemoryException` instead of leaving the image out. See the "Images that are left out" section of `docs/pdf.md`.

### Documentation

- [docs/security.md](docs/security.md) collects what protects you when reading untrusted files: the default limits per package, typed errors, the fuzz targets and published campaign figures, and the regression files with the tests that pin them. SECURITY.md now names the right target frameworks and dependencies.
- The SVG conformance total matches its category rows, and the PDF limits table lists `MaxFilterChain`.

## [1.13.0] - 2026-12-17

### Added

- `Image.FromFrames` (from `ImageFrame`s or from images), `Image.RemoveFrame` and `Image.SelectFrames` build, trim and reorder multi-frame images lazily, so a page can be dropped from a multi-page TIFF and the rest saved as TIFF; GIF and animated WebP save the same way.

## [1.12.0] - 2026-12-13

### Added

- `RecursiveAI.OneImage`, `RecursiveAI.OneImage.Psd` and `RecursiveAI.OneImage.Web` target `net8.0` as well as `net10.0`. Output is the same on both. The Text, Svg, Metafile and Pdf packages stay `net10.0` only for now; see `docs/frameworks.md`.

## [1.11.8] - 2026-12-07

The library is the same as 1.11.7, which was tagged but never published to NuGet: its release build stopped on a test whose time limit the build machine could not meet. 1.11.8 carries the 1.11.7 fix below.

### Fixed

- `BokehBlur(components: 1)` no longer draws dark square halos around bright points (from 1.11.7, below).
- Tests: robustness tests no longer fail on slow machines; their time limits became work budgets.
- Tests: pool and cache count checks measure only their own work.

## [1.11.7] - 2026-12-07 (not published)

### Fixed

- `BokehBlur(components: 1)` drew hard, nearly black square halos around bright points: the published one-component fit has negative lobes (12% of its mass) that the highlight exponent amplifies and the final clamp turns black. One component is now a positive Gaussian-like blob; two to six components are unchanged.

## [1.11.6] - 2026-12-06

### Added

- `SrcOverArithmetic` (`Rounded` by default, `Shift`): an opt-in integer form of 8-bit Normal source-over, `out = round(c*sa/255) + ((dst*(256-sa)) >> 8)` on premultiplied values, that matches a browser's 8-bit canvas bit for bit. Chosen per call (`Image.Composite(overlay, SrcOverArithmetic.Shift, ...)`, `Image.Fill(..., SrcOverArithmetic.Shift, ...)`), per `Canvas` (`Canvas.SrcOverArithmetic`, fills and strokes) or per `Document` (`DocumentOptions.SrcOverArithmetic`). The default output is unchanged. See "8-bit source-over arithmetic" in docs/drawing.md.
- SVG: `SvgOverflowRender` draws any rectangle of the output pixel space, so a root `svg` with `overflow: visible` (or a caller who forces it) paints outside its viewport; it reports the painted bounds. Loading an `Image` is unchanged.
- SVG: `SvgElementBounds` gives the bounding box of every rendered element (shapes, `path`, `image`, `g`, `a`, `switch`, `use`, nested `svg`, and `text`, `tspan`, `textPath` as SVG 2 text cells) in the element's user space and in the outermost viewport, looked up by `id` or element index, for hosts that implement `getBBox()` and `getBoundingClientRect()`. Fill geometry only; hidden and opacity-0 elements have boxes, `display: none` has none.
- SVG: `SvgFontOptions.FamilyAlias`, a hook that maps a family name in the document (for example "Arial") to a family the host has; and `SvgFontOptions.AddFace`, which adds faces by family, weight and style the way `@font-face` does.
- SVG: `baseline-shift` accepts `top`, `bottom` and `center` (aligned with the line box), percentages of `line-height` and font-relative lengths; `line-height` is read, including from the `font` shorthand. Vertical writing modes treat the keywords as `baseline`.

### Fixed

- Strokes wider than the radius of curvature of the path (an arc of radius 50 stroked 200 wide) now cover the whole region the pen sweeps, including around the center, instead of leaving holes where the inner edge folds over. Strokes narrower than the curve are unchanged, byte for byte. Figures over 65,536 segments and single sharp corners keep the previous outline.

## [1.11.5] - 2026-12-06

### Fixed

- Filling the same path a whole number of pixels away gives the same pixels, bit for bit, shifted by that distance (first shipped in 1.11.5-preview.1, below).
- A shape's pixels no longer depend on the other shapes in the same path. Flattened points were stored as floats relative to the path's corner, so their rounding changed with how far the path reached; a glyph drawn inside a whole line of text could come out one level different from the same glyph drawn alone. Flattened points are now rounded to a fixed 1/4096 px grid first (an edge moves by at most 1/8192 px). Together with the fix below, antialiased edge pixels of drawings and text change by at most one level on most pixels compared with 1.11.4, and by two levels on a few single pixels.
- GIF: a frame with neither a local nor a global color table now decodes instead of throwing, as in browsers: its transparent index and any pixel its data does not reach are transparent, every other index is opaque black.

### Added

- SVG: `display: contents` (CSS Display Level 3). On `g`, `a`, `switch`, `use`, a nested `svg`, `tspan` and `textPath` the element's own box is dropped and its children draw in its place, without its opacity, blending, filter, mask, clip, transform or layout attributes; on any other element it acts like `display: none`.

### Performance

- The tile rasterizer does less work per row (edges left of a tile, empty cell runs, carried row crossings); output is unchanged. Against 1.11.4 most drawing rows are flat or 5-12% faster. Two rows are slower: rendering the 3,000-shape SVG illustration benchmark takes 14.6 ms against 12.4 ms (+17%), and stroking 300 circles on an `Image` 6.5 ms against 6.1 ms (+5%). Allocation is unchanged.

## [1.11.5-preview.1] - 2026-12-05

### Fixed

- Filling the same path a whole number of pixels away now gives the same pixels, bit for bit, shifted by that distance. Before, antialiased edges could differ by one level depending on where the shape sat, because edge positions and coverage were computed in single precision at absolute canvas coordinates and edges were cut at the image and tile borders. Coverage is now computed relative to an integer origin taken from the path, edges are no longer cut, and cell areas are summed in fixed point; linear gradients are evaluated relative to their start point. This holds for fills, strokes and clips moved through the transform, and for paths built at the new place with exactly representable coordinates (see "Position independence" in docs/drawing.md). Antialiased edges of fills and text change by at most one level on most pixels (two levels on a few single pixels).

## [1.11.4] - 2026-12-04

### Added

- `ShapedCluster.GetUprightOutline(float baselineBelowTop)` in `RecursiveAI.OneImage.Text`: the upright outline of a cluster with its pen a given distance below the top of its cell, for callers that place vertical text by their own rule.
- `PdfRenderLimits.MaxFilterChain` (default 16): the longest `/Filter` chain a stream may name.
- `PdfImageCodecs.RegisterDefaults()` is public: it puts OneImage's JPEG, JPEG 2000 and JBIG2 decoders into OnePDF's shared `PdfImageDecoderRegistry.Default` (never replacing a decoder the application registered), for code that reads PDFs through OnePDF directly.
- SVG text uses variable fonts: the `wght`, `wdth`, `ital`, `slnt` and `opsz` axes follow `font-weight`, `font-stretch`, `font-style` (`oblique <angle>`) and the font size, as CSS Fonts 4 maps them, and `font-variation-settings` (and `font-optical-sizing`) is applied on top. `font-stretch` is now parsed (keywords, percentages, `wider` and `narrower`). Outlines and advances vary through `fvar`, `gvar`, `avar`, `HVAR` and `MVAR`.
- SVG text draws color fonts: COLR version 1 glyphs, OpenType `SVG ` glyph documents (rendered by the package's own renderer under its limits) and CBDT and sbix bitmap glyphs now replace the plain outline. Fonts that are only pictures (CBDT or sbix without outlines, the usual Noto Color Emoji bitmap build) load.
- `PixelFormat.GrayAlpha16` and the `GrayAlpha16` pixel struct: 16-bit gray with straight alpha. PNG colour type 4 at 16 bits now decodes to it (it was widened to `Rgba16`; reading as `Rgba64` gives the same values) and encodes from it, and TIFF reads and writes it.

### Changed

- `RecursiveAI.OneImage.Text` requires `RecursiveAI.OneFont` 1.6.0 or later (was 1.4.0). OneFont 1.6.0 shapes Myanmar text differently from 1.4.0.
- A `font-family` list in SVG text with no available family now uses the generic `serif` family before the `FallbackFamilies`, as an unknown family does in a browser.
- Graph descriptors (`DescribeGraph`) use lower-case snake_case: `auto_level(sync_channels)`, `adaptive_threshold`, and lower-case enumerated values (`dither=bayer4x4`, `alpha=full`, `quantizer=octree`, `intent=perceptual`, convert and channel values, profile ids such as `srgb#...`). Text that parsed descriptor strings must use the new spelling.
- `Threshold(level, linear: true)` compares linear-light values with the level as given; before, the level was itself converted to linear light, which matched comparing the sRGB-encoded luminance. Results of `linear: true` thresholds change; the default is unchanged.
- `RecursiveAI.OneImage.Web`: `rmode=stretch` is now the same command as `fit=stretch` (it no longer enlarges on its own; the `up` flag follows the configured default like any `fit`). Its cache key changes, so cached results of `rmode=stretch` requests are recomputed once; other commands keep their keys. With `UseImageSharpDefaults` (enlarging on) nothing changes.

### Fixed

- Color conversion through table-based ICC profiles (lut8, lut16, lutAToB/lutBToA, RGB and CMYK) is more accurate in 8- and 16-bit data and agrees with LittleCMS to within two steps on the test profiles, where it was 3 to 9 steps off near the edge of the gamut. Profile lookup tables are now evaluated with trilinear interpolation (before: tetrahedral), the RGB lookup grid has 49 points per axis (before 33), and the black point of a version 4 CMYK output profile is found through a round trip that includes the fixed version 4 perceptual black point, which moves the black point compensation of conversions from such profiles slightly. Float conversions through lookup tables change by a few thousandths because of the interpolation. Converting into a pure power-curve profile (for example gamma 2.4) is exact near black; its tabulated encoding curve was up to two steps off there, and its table is now sampled at evenly spaced square roots.
- Converting half-float pixels to 16 bits rounded values such as 0.501953125 up by one step (32896 where half up of the exact product is 32895), because the product with 65535 was formed in single precision. The product is now formed in double precision for half-float sources; other 16-bit results are unchanged.
- The first conversion with a table-based profile in a process builds its lookup grid in parallel and with fully optimized code from the start: the first CMYK to sRGB conversion of a single pixel takes about 150 ms where it took about 230 ms (the grid and the pixels are unchanged).
- A stroke of a very long path no longer costs memory in proportion to the whole path when only part of it is seen. `Image.Draw`/`Canvas.Draw` with a pen, and every 128 px cell of a PDF page, now build the outline of a long stroke (over 4,096 outline commands) only where it comes within reach of the image or cell, instead of in full each time; the pixels are unchanged. A page stroking one path of 250,000 segments took about 830 MB at peak and one of 1,000,000 segments 2.5 GB, and now they take about 240 MB and 690 MB, in half the time.
- SVG text layout (`RecursiveAI.OneImage.Svg`):
  - The bounding box of a text element (what a filter region, `clip-path` or `mask` in `objectBoundingBox` units, and a gradient measure against) is its line box, the font's ascent plus descent tall and each cluster as wide as its advance, not the ink of the letters.
  - Vertical text: upright characters (ideographs, kana, upright letters) sit where the em square centered in the font's ascent-and-descent box puts them, which moves them about 0.017 em lower than the font's `vmtx` origin did; `lengthAdjust="spacingAndGlyphs"` stretches the glyphs along the column.
  - Arabic and other cursive scripts: `letter-spacing` is not applied between their letters (CSS Text 3), a `dy`, `dx` or `rotate` on one letter no longer breaks the joins of the word, a `dy` on the first letter of a right-to-left word moves the whole word, and spacing added to a right-to-left run (`letter-spacing`, `textLength`) lies on the left of each letter.
  - The `transform-origin` of a shape that a `textPath` refers to is applied with its `transform`.
  - A `dx` list is summed in logical order and added to each character's own place, so in a right-to-left word it moves the letters it names (and those after them in reading order) instead of the ones drawn first (SVG 2, text layout algorithm).
  - An underline, overline or line-through takes its position from the decorating element's first available font (CSS Text Decoration 3), so a character drawn from a fallback face no longer breaks the line; down a vertical column it is one bar, on the column's left edge one descent from the baseline.
- SVG patterns: a tile of a non-whole pixel size is made rounded up to whole pixels and repeats at that size, as other renderers draw it (a 25-unit tile at a scale of 1.5 repeats every 38 pixels instead of every 37.5), and its size follows the rows of the pattern matrix, so a skewed pattern is sized as the reference sizes it. Patterns whose tile size is a whole number of pixels draw as before.
- SVG filters: a filter region starts at the pixel its corner falls in and is as large as its rectangle rounded up, instead of reaching the pixel its far corner falls in; regions at fractional offsets are a pixel smaller than before.
- PNG: the orientation in an `eXIf` chunk is now reported in `ImageMetadata.Orientation`, as for JPEG, TIFF and WebP. With auto-orientation off, saving to PNG, JPEG, WebP or TIFF keeps that orientation in the saved EXIF, so a viewer still turns the unrotated pixels upright (it was reset to 1).
- `ExifData`: Orientation, the image dimensions and the IFD and GPS altitude-reference tags are read only with the types EXIF 2.32 gives them; an Orientation stored as LONG now reads as `null`.
- TIFF: 16-bit gray with an alpha extra sample (associated or unassociated) is decoded and identified instead of refused.
- APNG: `fcTL` and `fdAT` chunks whose sequence numbers are not 0, 1, 2, ... in file order are refused (`ImageFormatException`), as the PNG specification asks.
- WebP: a VP8X file whose animation flag is set but that has no `ANIM` chunk is refused (RFC 9649, section 2.7.1.1).
- BMP: a 56-byte `BITMAPV3INFOHEADER` with `BI_BITFIELDS` applies its alpha mask (the pixels were opaque).
- ICO: a directory entry whose size runs past the end of the file is refused; before, the data that was there was decoded.
- `RecursiveAI.OneImage.Pdf`: setting `PdfImageCodecs.Jbig2` or `PdfImageCodecs.Jpx` to `null` now takes effect for every `PdfFormat` created afterwards, even in a process where another format had already registered the decoder in OnePDF's shared registry. Each format draws with its own copy of the registry.
- `RecursiveAI.OneImage.Pdf`: an ICCBased RGB space whose profile merely has "sRGB" in its name (a linear-light sRGB profile, or a matrix profile with a sampled transfer curve) is converted through the profile instead of being drawn as DeviceRGB.
- `RecursiveAI.OneImage.Pdf`: `PdfRenderOptions.Dpi` above 100,000 no longer throws `ArgumentOutOfRangeException` from the `PdfFormat` constructor; a resolution that makes the page too large fails with `ImageLimitException` when the image is loaded, as documented.
- `RecursiveAI.OneImage.Pdf`: a shading whose type 4 function is longer than `PdfLimits.MaxType4Operations` is left out of the page instead of being drawn with the colours of a half-run program.
- `RecursiveAI.OneImage.Pdf`: nested non-isolated transparency groups with a constant alpha showed their backdrop through twice and came out too faint (0.5^3 instead of 0.5^2 for two nested groups at 0.5); the backdrop is now taken out of a group's colour before it is composited (ISO 32000-2 11.4.8).
- `RecursiveAI.OneImage.Pdf`: a soft mask's transfer function (`/TR`) is applied (before it was treated as the identity), and a shading pattern's `/ExtGState` alpha (`ca`, `CA`) and blend mode are applied while the pattern paints.
- `RecursiveAI.OneImage.Pdf`: a page whose content stream (or a form or image XObject reachable from its resources) named a filter 100,000 times kept the reader busy for minutes, because decoding a chain costs more than linear time and memory in its length. Such a page now fails at once with `ImageLimitException`; real files use one to four filters.
- APNG: an animation whose frame count times its canvas size exceeds `ImageLimits.MaxTotalPixels` is refused when the `acTL` chunk is read, before any later chunk is parsed.
- The `font` shorthand was applied as an SVG attribute (`<text font="bold 64 Noto Sans">`); like browsers it is now honored only as a CSS property (`style`, style sheets).
- Metafile: `EMR_POLYTEXTOUTA`/`W` are read from the offsets of [MS-EMF] (strings after the 32-byte header, so their text and reference points are right); `EMR_SMALLTEXTOUT` with `ETO_OPAQUE` fills its bounds and honors `ETO_CLIPPED`; glyph-index (`ETO_GLYPH_INDEX`) and vertical-advance (`ETO_PDY`) text give the diagnostics the page lists; EMF+ `SetPixelOffsetMode` follows [MS-EMFPLUS] (HighQuality is half-pixel, None is not; they were swapped); `MetafileFontOptions.Substitutions` compares face names ignoring case for EMF, EMF+ and WMF text, as documented; `MaxPlusObjectBytes` also bounds an object held in a single record. A file that ends with `SaveDC` states still open no longer gets balancing `restore` commands appended (a `RestoreDC` beyond the saved states already changed nothing).
- `RecursiveAI.OneImage.Svg`: a shape that is hidden, fully transparent or unpainted, and hidden text, now count in the object bounding box that `clipPathUnits="objectBoundingBox"`, masks and filters are resolved against (SVG 1.1 7.11); `image` honors `clip-path`, `mask` and `filter` (a clip on a sliced image used to be ignored); `feImage` follows `image-rendering`; and a filter primitive subregion that sets a fraction under `primitiveUnits="objectBoundingBox"` is placed as in the reference renderings (see `docs/svg.md`). Documents that used these get different pixels.

### Documentation

- `FontCollection.Add` on a TrueType Collection adds every face and returns the first face's family; the documentation said it added only the first.
- Drop shadow, inner shadow and glow `Spread`/`Choke` take their share of `Size` for the shape and blur with the rest (Photoshop's behavior, already what the code did); the documentation said the blur stayed at the full size.

## [1.11.3] - 2026-12-03

### Fixed

- Stroking a long path that keeps doubling back on itself in small steps (a plotted line digitized as a fine staircase, a curve drawn there and back) took time and memory far beyond its size: the stroke outline is merged into a union so that overlapping contours count once, and the union's cost follows the number of crossings between the contours, which here is tens of times their number. A 6,000-point staircase took 16 s and 420 MB, one of 12,000 points 40 s and 1 GB, and a page of a real file 118 s and 4 GB. Overlapping stroke outlines of more than 4,096 commands are no longer merged; the rasterizer takes the union at pixel level instead, from 16 sub-scanlines per pixel row with the exact horizontal extent of each non-zero stretch, so the work follows the edges, not the overlaps. The same files now draw in well under a second in a few tens of megabytes. Coverage differs from the exact union by at most 1/16 of a pixel in the height of near-horizontal edges (a few levels of 255); shorter strokes are merged exactly as before and draw the same pixels.

## [1.11.2] - 2026-11-23

### Added

- `PdfRenderLimits.MaxDecodedImagePixels` (default 2^29, about 537 million pixels): the most image pixels one read of a page may decode in total. A page that shows more fails with `ImageLimitException` instead of spending minutes decoding, and normal documents are far below it.

### Changed

- `RecursiveAI.OneImage.Pdf`: the picture of one image on a page is now at most half of `PdfRenderLimits.MaxCachedPixels` (32 million pixels by default), so every part of the page shares a single decode of it. A very large image drawn at an extreme resolution therefore comes out slightly softer than before; raise `MaxCachedPixels` (to more than twice the image's size on the page, in pixels) to draw it at full resolution.

### Fixed

- `RecursiveAI.OneImage.Pdf`: a small PDF could exhaust memory while one page was drawn, because every decoded image stayed alive until the page ended. An inline image inside a form or Type 3 glyph that is run thousands of times was decoded again for every run and every copy was kept (files of a few KB reached several GB); twelve different 6000 x 6000 images on one page also reached about 4 GB. Images are now decoded once per page read and shared by all their draws (an XObject by its object, an inline image by its bytes and dictionary), their decoded samples are released as soon as the picture is built, and large images drawn small are reduced while they are converted. Drawing the cases above now takes under 100 MB, or 1 GB for the twelve large images, and pixels are unchanged.
- `PdfRenderLimits.MaxCachedPixels` now bounds what its documentation says: the pictures a page keeps. Before, pictures beyond the budget were still held through the page's display list. When the pictures of a page exceed it, the least recently used is dropped and rebuilt on demand, and a single image picture larger than half the budget (for example a very large image at a high dpi) is built at a reduced size, so it is slightly softer but decoded once and shared instead of once per 128-pixel cell.
- An image that is left out because it exceeds the document's `MaxDecodedStreamBytes` was decoded up to the limit again by every 128-pixel cell of the page, so a low limit made drawing slower and allocate far more than a high one; the failure is now remembered for the page read.

## [1.11.1] - 2026-11-06

### Fixed

- `RecursiveAI.OneImage.Metafile`: a crafted EMF could make `MetafileDocument.Parse` throw an untyped `OverflowException` (a `CREATEPEN` record whose width is `int.MinValue`, because `Math.Abs` of an `int` throws for it). The width is now taken as a magnitude, as GDI does. An audit of every record handler for the same class of bug fixed the same pattern in EMF+ bitmap strides, and removed other arithmetic that could overflow or throw on hostile input: the bitmap size computation in the DIB decoder, bit-mask scaling, the isotropic mapping-mode sign, WMF window extents and arc segment counts.

## [1.11.0] - 2026-11-06

### Added

- `RecursiveAI.OneImage.Metafile`, a new package for Windows Enhanced Metafiles (EMF): `MetafileFormat` registers `.emf` as an image format drawn at the requested size, and `MetafileDocument` interprets a file into a public stream of device-independent drawing commands (paths with brushes and pens, bitmaps, gradients, text, clips) that other renderers can walk. All records of the format are dispatched; EMF+ records (GDI+ drawing, including dual files) are interpreted into the same stream. What is not interpreted (`WidenPath`, a few rarely used GDI records, and the EMF+ gaps: special and custom line caps, compound pens, image effects and color matrices, path gradient blend ramps) is reported as diagnostics. Sizes are checked against `MetafileLimits` before allocation. See `docs/metafile.md`.
- `WmfFormat` and WMF support in `MetafileDocument`: placeable and non-placeable Windows Metafiles are translated to EMF records and played by the same interpreter, and files that embed an EMF play that EMF (`MetafileReadOptions.PreferEmbeddedEmf`, `MetafileLimits.MaxEmbeddedEmfBytes`). Fixes found while comparing with Windows: region frames paint inside the region, non-copy raster operations keep the brush out from under a wide pen, halftone stretching smooths only when shrinking.
- EMF+ images that hold a Windows metafile (WMF, plain or placeable) are now played through the WMF path instead of being skipped. Fuzzing the interpreter and renderer with new `emf` and `wmf` targets found three ways hostile files made drawing throw an untyped argument exception, now fixed: infinite or NaN pen widths and dash values, bitmap and brush transforms that cannot be inverted, and EMF+ paths with NaN points.
- `docs/browser.md` describes WebAssembly support: what runs sequentially, the memory limits, what CI tests and the known gaps.

### Changed

- `RecursiveAI.OneImage.Pdf` now requires `RecursiveAI.OnePdf` and `RecursiveAI.OnePdf.Fonts` 1.18.0 or later, and `RecursiveAI.OneImage.Text` requires `RecursiveAI.OneFont` 1.4.0 or later. The packages are built and tested against these versions; the earlier minimum of 1.2.0 let a new project resolve releases that are much older than anything the packages were checked with.
- In the browser (WebAssembly) runtime the default `ImageLimits.MaxPixelsPerFrame` is 2²⁶ (8192 × 8192) and `MaxTotalPixels` is 2²⁷, instead of 2²⁸ and 2³⁰, because frames of 16 MiB or more are decoded whole there and a tab has far less memory than a server. Other hosts are unchanged; pass your own `ImageLimits` to change it. See `docs/browser.md`.
- British spellings in the documentation and XML comments are now American (color, behavior, neighbor).

### Fixed

- In the browser runtime every call now runs with degree 1, whatever `ImageEngine.MaxDegree` or a per-call degree asks for. With a degree above 1, GIF animation encoding, lossy WebP encoding with alpha and other paths queued work to the thread pool and waited for it, which the single-threaded browser runtime does not allow (`PlatformNotSupportedException`). Other hosts are unchanged.

## [1.10.5] - 2026-11-05

### Fixed

- Decoding a PNG of one megapixel or more failed in the browser (WebAssembly) runtime with `PlatformNotSupportedException: Cannot wait on monitors on this runtime`. The decoder inflated the next batch of rows on a pool task while unfiltering the current one, and the browser runtime has a single thread, so the task never ran and waiting for it is not allowed. The browser now decodes the batches in order; the pixels are the same, and other hosts are unchanged.
- Region reads, crops and thumbnails of a large PNG (a decoded frame of 16 MiB or more, such as a 600 dpi scan) failed in the browser runtime with `PlatformNotSupportedException`, because the streaming window starts a decoder thread. In the browser such frames are now decoded once into tiles, like smaller ones. The pixels are the same; memory use there is no longer bounded by the window. Other hosts are unchanged.

### Added

- A browser smoke test for WebAssembly (`tests/OneImage.WasmSmoke`, run by the `wasm` CI job in headless Chrome, trimmed Release and Debug on the Mono interpreter). It renders scanned-style PDF pages to RGBA, converts color, applies tone operations and draws an SVG with filters on the browser-wasm runtime, and fails on any exception or runtime assertion.

## [1.10.4] - 2026-10-30

### Fixed

- Color transfer curves no longer depend on the platform math library, so 16-bit and floating-point input, linear-light resizes and tone operations give the same bytes on Linux, Windows, macOS, arm64 and WebAssembly as on x64. 1.10.3 fixed the 8-bit decode table and the float encode table, but the 16-bit decode table, the linear-to-8-bit table and the single-value sRGB functions (used for 16-bit and float pixels) were still computed with `Pow`, whose last bit differs between math libraries (about 1 in 40,000 results, and `MathF.Cbrt` on some Linux versions). They now use a power and cube-root implementation made only of IEEE arithmetic that returns the correctly rounded result; the tables keep the exact values of 1.10.3 on Linux x64, and the single-value functions differ from the old Linux results in 0.002% of inputs (one unit in the last place; the old library was the one rounding wrongly). The same functions are used for gamma and levels, ICC parametric and gamma curves, the Lab cube root, layer-mask and gradient color conversion, PDF CalRGB/CalGray, and the SVG filter color-space and gamma transfer functions. Float images in linear light are a few times slower per sample in these functions (about 30 ns instead of 4 ns).

## [1.10.3] - 2026-10-30

### Fixed

- The sRGB linear-light tables are now identical on every platform. They were computed at startup with the platform math library, which rounds `Pow` differently on some systems (on macOS arm64, two of the 256 8-bit decode entries and entries of the encode table were one unit in the last place off). They are now stored as data with the bits that Linux x64 produced, so resizes, blurs and other linear-light operations on 8-bit input give the same bytes on macOS and arm64 as on x64. Results on x64 are unchanged.

## [1.10.2] - 2026-10-26

### Fixed

- `GaussianBlur`, `BoxBlur` and `Sharpen` could recurse without end and end the process with a stack overflow when the image was small compared with the blur: a Gaussian sigma above about 16 times an image side, or a box radius above about 48 times the longer side (for example a 1-pixel-wide image with sigma 20). The wide-blur approximation could not make such an axis any smaller, so it asked for the same blur again. Those axes are now blurred directly with the documented kernel and edge mode (exact up to 127 pixels, within 0.1 level at 8 bits beyond), and any finite sigma is accepted. Results for every blur that finished before are byte for byte the same. Layer mask feathering, which uses the Gaussian blur, is fixed by the same change.

## [1.10.1] - 2026-10-25

### Fixed

- Valid PNG files could fail to decode, in every release from 1.0.0 to 1.10.0. The deflate decoder's fast loop could read a length/distance pair from bits it had not yet loaded when the pair followed a literal with a long code, which happens in files whose compressed data uses long codes for rare literals and for far, long matches (some optimizing encoders produce this; zlib and this library's own encoder did not in any test file). The stream then went out of step, and the read failed with "Invalid DEFLATE block type", "Stored block length check failed", "Invalid literal/length code", "Invalid scanline filter type", an Adler-32 mismatch, or an `ArgumentOutOfRangeException` from the data reader. The same decoder reads TIFF Deflate strips and tiles, PSD ZIP channels, SVGZ, WOFF tables and PNG `iCCP`/`zTXt` text, so those formats could fail the same way. The decoder now reloads its bits before such a pair.
- Wrong pixels without an error were possible for unusual compressed data, though rare in practice. The damaged bytes were caught only by the Adler-32 checksum or by the PNG scanline-header check, never by the decoder itself. In tests on the old decoder, using data that did trigger the bug, a whole-image read of a PNG, TIFF or PSD never returned wrong pixels: all of them failed (the six reported PNGs, 72 generated PNGs with the pattern at three densities, 40 generated streams each as TIFF and as PSD). Reading only part of a PNG could: a crop, region or band that ends inside the damaged data and before the next scanline header could return wrong pixels in its last rows with no error (1 of 956 partial reads of the reported files, in 1 of the 6 files; 43 of 11,448 partial reads of the generated files, in 29 of 72). Ordinary compressors (zlib at every level and strategy, and this library's own encoder) did not produce the pattern in any of about 200 test files; the six reported files came from an encoder that emits long codes for rare literals and for far, long matches.
- Complete reads of deflate data now check the checksum at the end of the stream, which an earlier release did only when the four trailer bytes happened to arrive with the last rows (about one PNG in ten thousand missed it). What is checked: a PNG read of every row, a TIFF Deflate strip or tile, a PSD ZIP channel, a WOFF table and a gzip-compressed SVG each verify the zlib Adler-32 (gzip: CRC-32 and size) and fail with a format error when a trailer that is present in full does not match. What is tolerated, as in earlier releases: a file that ends right after the last row or byte, or after 1 to 3 trailer bytes (gzip: fewer than the 8), is accepted and its pixels are returned unchanged; deflate data that ends before everything was produced is still an error. `iCCP` profiles and compressed XMP with a bad or missing trailer are dropped without failing the image. What is not checked: a read of only part of a PNG (a crop, a region, a streaming window) holds only part of the stream, so it cannot verify the checksum; only the chunk CRCs of the chunks it read cover it.
- A decode started from an image loaded with `Image.Load(Stream)` or `LoadAsync(Stream)` could read overwritten bytes if the `Image` became unreachable while the decode was still running (for example `Image.Load(stream).Save(...)` or `.ToArray<T>()` on a temporary). The compressed bytes of such an image live in a pooled buffer that is handed back to the pool when the image is collected, and the stream the decoder reads from did not keep that buffer alive; another thread could rent and overwrite it mid-read. Formats with checksums or strict structure (PNG, GIF, WebP, TIFF compression) then failed with a format error such as "Invalid DEFLATE block type", "Too many length or distance codes" or an Adler-32 mismatch; for data without redundancy (raw or lightly compressed pixels, JPEG coefficients) wrong pixels without an error were possible in principle. Present since 1.0.0. The stream now holds the buffer's owner. Loading from a file path or from memory you pass in (`ReadOnlyMemory<byte>`) is not affected by this.

## [1.10.0] - 2026-10-24

### Changed

- `RecursiveAI.OneImage.Text` is built on [`RecursiveAI.OneFont`](https://github.com/recursive-ai-oss/onefont-csharp) 1.2 or later for font parsing and shaping, instead of carrying its own copy: the sfnt, CFF and TrueType outline readers, the GSUB/GPOS engine and the script shapers, the bidirectional algorithm, line breaking and grapheme segmentation, and the Unicode tables. WOFF, WOFF2, hinting, color glyphs, vertical metrics, word-breaking modes and the layout stay here. The public API of `OneImage.Text` is unchanged and drawing and measuring are byte-identical to 1.9.0 over the test fonts, the complex-script case files and the SVG text tests. `OneFont` is the package's one new dependency; `RecursiveAI.OneImage` itself gains none.

### Fixed

- `TextShaping.ShapeRun` returns clusters that start at offset 0 and meet without gaps even when the shaper drops characters: a leading zero width non-joiner before a Kannada letter now belongs to the first cluster, and text of only joiners gives one empty cluster instead of none.
- A glyph id that the font does not have (a character map or shaping result pointing past the glyph count) is drawn and measured as the missing glyph instead of taking the last glyph's advance.

## [1.9.0] - 2026-10-24

### Added

- `ImageFrame.ReleaseDecodedPixels()` is public, so one frame of a multi-frame image can give its decoded pixels back.
- `CopyPixelsTo(destination, rect, useRegionCache: false)` on `Image` and `ImageFrame`: one region or band read that builds no region plane and counts toward none, whatever `ImageEngine.RegionCacheBytes` says. Bands read from the top down decode the image once and hold only the decoder's few tile rows; a read that has to go back above them decodes again for that call and keeps nothing afterwards. Pixels are identical.

### Fixed

- `ReleaseDecodedPixels()` now gives back everything decode-derived: it also clears the cached tiles of every operation above the decode (a gray conversion, a resize) and of a random-access decode (TIFF), where before only the region plane and sequential-decode rows went. Releasing through `frame.ToImage()` (or the image the frame came from) now frees the frame's region plane; planes used to belong to the frame object, so a single-frame image made from it had its own empty set.

## [1.8.1] - 2026-10-24

### Changed

- Reading an 8-bit RGB or RGBA image as `Gray8`, `Gray16` or gray+alpha (`CopyPixelsTo`, `ToArray`, direct decodes, region reads) is several times faster: the RGB-to-gray conversion now runs in integer SIMD (AVX2, 128-bit, scalar) instead of through float32 rows. A pixel whose exact value lies close to a rounding boundary is recomputed with the float expression, so every output byte is identical to before (checked for all 2^24 RGB triples and every alpha). A 4 MP-class page read as `Gray8` now costs about the same as the `Rgb24` read.

## [1.8.0] - 2026-10-24

### Added

- `ImageEngine.RegionCacheBytes` (default 64 MiB per frame, 0 = off) and `Image.ReleaseDecodedPixels()`: repeated `CopyPixelsTo` region reads (bands, random rectangles) of a large JPEG or PNG no longer decode the image again. See the guide's pixel-access section.

### Changed

- Region reads of large JPEG/PNG frames: from the second region read on, the rows read are kept in a plane in the requested pixel format (at most `RegionCacheBytes` per frame, released by `ReleaseDecodedPixels()` or when the image is collected). Reading 44 Gray8 bands or 20 random rectangles of an A4 page now costs about one decode instead of up to three, and a rotated (EXIF) image no longer restarts decoding for each output row. The price is memory: a Gray8 plane of an A4 page is about 8.7 MB and an Rgb24 plane about 26 MB, kept while the image is alive. Set `RegionCacheBytes = 0` for the previous behavior. Pixel values are unchanged.
- The first `Image.Load` of a PNG or JPEG costs less resident memory (about +2.5 MB instead of +6 to +11 MB): the header parsers are split so the JIT compiles small methods instead of one large one.

## [1.7.0] - 2026-10-23

### Added

- `PixelResizer`: an allocation-free resize from a span to a span (`Resize<TPixel>` for the pixel structs, `ResizeRaw` for any `PixelFormat` with up to four channels, and `PixelResizer.GetSize` for the size `Image.Resize` would scale to). Output is byte for byte what `Image.Resize(w, h, Fit.Stretch, ...)` gives for every filter and mode (checked against 2,500 hashes captured from 1.6.0, on the scalar, AVX2 and AVX-512 paths). The resizer keeps its buffers, so after a warm-up it allocates nothing per call even when every call has a new size; `ScratchBytes`, `maxScratchBytes` and `Trim()` bound and release them. Calls with enough pixels split their output rows over up to `maxDegree` threads without allocating. On 2300x60 gray lines to height 32 (Lanczos3, linear light) it takes 70 us at the default degree (255 us on the calling thread alone) against 255 us for 1.6.0 `Image.Resize`, and allocates nothing per call against 6 KB (same size) or 140 KB (a new width each call). See the guide.

### Changed

- `Image.Resize` allocates less when it meets a size it has not seen: the tap tables are built in per-thread scratch and only their exact size is allocated (140 KB to 77 KB per call for 2300x60 to height 32 with a new width each time). The 8-bit gray conversions are faster (255 to 205 us for the same-size case). Output is unchanged.

## [1.6.0] - 2026-10-23

### Added

- JPEG 2000 decoding (internal, decode-only), for the PDF bridge: JP2 files and raw codestreams, all progression orders, tiles, precincts, layers, every code-block style, the 5-3 and 9-7 wavelets, palettes, channel definitions, sYCC, reduction levels and regions; lossless streams are bit-exact and lossy ones agree with OpenJPEG within one level at 8 bits. Passes ITU-T T.803 Class 1 (52 of 52 components), refuses hostile headers before allocating (limits in `docs/jpx.md`), and was fuzzed for 10 minutes without findings. Tiles decode in parallel with deterministic output; a 12-bit 2048x2048x3 stream with 256 tiles takes 319 ms instead of 539. It is not in the default `ImageConfiguration`.
- `RecursiveAI.OneImage.Pdf` (new package): PDF pages as an image format on OnePDF 1.2 display lists. Each page is a frame, drawn in 128 px cells on demand (a region is byte for byte the same as that part of a whole render, at any degree), at the requested size when resized. Paths, strokes, clips, text, images (JPEG, JPEG 2000 and JBIG2 decoded by OneImage; damaged JPEG 2000 and JBIG2 images are left out), shadings, tiling patterns, transparency groups (isolated, non-isolated and knockout), text and fill-and-stroke knockout, soft masks, blend modes, and form and markup annotations through OnePDF's generated appearances (`PdfRenderOptions.GenerateAppearances`). `PdfRenderLimits` bound files, images, nesting, clips and pattern tiles, with a hostile-file test each, and `fuzz/run.sh pdf` fuzzes the whole path. Rendering is checked against PDFium, MuPDF and pdf.js as a signal: 26 of 307 pages of OnePDF's test set are flagged for review against ISO 32000-2 (24 ambiguous, 2 where the renderer follows the specification and the references do not, none wrong), with a verdict and section for each. Known gap: soft-mask `/TR` is treated as identity. See [docs/pdf.md](docs/pdf.md).
- JBIG2 decoding (internal, decode-only), for the PDF bridge: generic, refinement, symbol dictionary, text, pattern dictionary and halftone regions, MMR, custom and standard Huffman tables, striped and unknown-height pages, standalone files and PDF-embedded streams with globals. Bounded by `Jbig2Limits` (one crafted-stream test per limit) and fuzzed (`fuzz/run.sh jbig2`). Checked against T.88 Annex H and 2327 streams from public PDFs (1925 identical to `pdfimages`, 402 the exact inverse because of `/Decode [1 0]` or `/ImageMask`, none different). See [docs/jbig2.md](docs/jbig2.md).
- `OneImage.Layers`: layer styles draw gradient overlays, pattern overlays and bevel and emboss. `GradientOverlayEffect` and `EffectGradient`/`EffectGradientFill` (linear, radial, angle, reflected, diamond; midpoints, opacity stops, smoothness, reverse, scale, offset, align), `PatternOverlayEffect` with `EffectPattern`/`EffectPatternFill` (scale, link with layer, phase), `BevelEmbossEffect` (inner and outer bevel, emboss, pillow emboss and stroke emboss; smooth, chisel hard and soft; depth, size, soften, up or down, angle and altitude, highlight and shadow mode, color and opacity, gloss contour) and gradient or pattern paint for `StrokeEffect` (and a shape burst gradient) and a gradient for the outer and inner glow. `LayerStyle.AlignBox` sets the rectangle that aligned gradients and patterns are laid out on. The new effects have language-neutral `Describe()` names and bounded parameters, and are drawn per tile with the same dirty-rectangle reach as the other effects.
- `RecursiveAI.OneImage.Psd`: gradient and pattern overlays, bevel and emboss, gradient and pattern strokes and gradient glows are read from `lfx2`/`lmfx` and drawn, and are written when a style is created or edited (a pattern that the document does not hold is added to its pattern resources). 8 more sample files are fully modeled; the files that use these effects are 1.5 to 20 levels closer to their stored composite, and the files that were modeled are unchanged. Bevels, pattern phase on text and linear dodge/burn are approximations (see the PSD page).
- `RecursiveAI.OneImage.Psd`: `PsdFile.Save` writes layer styles and gradient and pattern fills that are created or edited in the model. A style that differs from the one read is written as a new effects block (`lfx2`) from the model, keeping the items of the original block that the model has no field for (gradient and pattern overlays, bevel and emboss, gradient strokes and glows, grain, and so on) and writing unchanged effects back as they were; an untouched style is still written back byte for byte. A new or replaced linear or radial gradient, bitmap pattern or hatch brush on a fill layer is written as `GdFl`/`PtFl` settings (patterns go to the document's pattern resources) beside its raster, and a brush with no such equivalent is written as a pixel layer instead of making `Save` throw. Disabled effects are now read as disabled `LayerEffect`s instead of being left out of the style. See [docs/psd.md](docs/psd.md#writing-fills).

### Changed

- WebP lossless encoding of small images uses less memory, with byte-identical output: the match-search hash table of an image of up to 16384 pixels (the picture and the predictor, color-transform and palette maps of a file) is sized to the image instead of a 1 MiB array per entropy-coded image. A 400x300 lossless encode allocates 4.9 MB instead of 12 MB and a 2000x1500 one 44 MB instead of 54 MB. The lossy encoder is unchanged: its 2000x1500 source planes are needed in full, and the thumb-webp gate row's excess over native encoders is one-time JIT cost (see [docs/performance.md](docs/performance.md#small-and-medium-encodes)). `gate-peak` takes an optional `GATE_WARMUPS=N` to show that cost; the default stays one warm-up.
- Progressive JPEG decoding is much faster, with identical output. Refinement scans read their correction bits through a mask of the nonzero coefficient positions instead of one coefficient at a time, and the scans of a progressive Huffman file of 1 MP or more decode side by side, each waiting only for the rows of earlier scans it depends on; rows reach the transform while the last scan is still running. On a 24 MP file: 389 to 68.5 ms (noisy) and 199 to 62.3 ms (smooth) at full size, 38.5 to 12.8 ms at 1/8 scale (ImageSharp 3.1.12: 432 and 210 ms; NetVips: 404 and 257 ms). A progressive file that fails in a late scan may now deliver some rows to the destination before the exception, as the streaming decoders already do; the exception is the same as before.

### Fixed

- `RecursiveAI.OneImage.Text`: hinting no longer lets a hostile font throw out of the interpreter: `ABS`, the cut-in compares of `MIAP`/`MIRP`/`MDRP` and the other absolute values no longer overflow on the most negative integer, and `ISECT` divides in 128 bits. The twilight zone is now kept as the control value program leaves it (each glyph starts from a copy), so fonts whose `prep` places twilight points hint as intended. All programs of one top-level glyph share a budget of 2^20 instructions; a composite that exceeds it is drawn unhinted instead of costing up to 2^18 per component.
- `RecursiveAI.OneImage.Psd`: a pattern channel whose rectangle claims more data than the file holds is refused before its buffer is allocated, and the linear-light interpolation of a gradient glow is written and read back like that of other gradients.
- `OneImage.Layers`: an edit of a layer's pixels now also recomputes the tiles that an inner effect (inner shadow, inner glow, inside stroke) draws from the edited shape, not only the ones outer effects reach. The pixels were correct after a fresh render; an incremental render could leave a stale tile next to the edit.
- `RecursiveAI.OneImage.Psd`: an effect contour with a point that is not a number, or two points a hair apart that become one float, is skipped and counted in `EffectsNotDrawn` instead of throwing an argument exception (found by fuzzing).

## [1.5.0] - 2026-10-23

### Added

- `RecursiveAI.OneImage.Psd`: gradient and pattern fill layers (and shape layers filled with them) are drawn from their settings as `FillLayer`s instead of loading as stored pixels. Gradients cover linear, radial, angle, reflected and diamond styles with midpoints, opacity stops, smoothness, reverse, scale, offset and linear-light interpolation; patterns come from the document resources. Where Photoshop stored a raster the colors are taken from it (alpha stays the drawn one); noise or perceptual gradients, scaled or rotated patterns, boxes under 16 px and malformed descriptors fall back to the stored pixels. Unchanged fills are written back from their original block. `PsdReadOptions.DrawFills` (default true) restores the old behavior. The median error over the 152 previously modeled sample files stays 0.134 levels; 160 files are now fully modeled (median 0.108), and `gradient-fill.psd` goes from 8.3 to 0.0 levels. See [docs/psd.md](docs/psd.md#gradient-and-pattern-fills).
- Photoshop-style options on three tone operations, with the existing overloads unchanged: `Image.Posterize(levels, linear, PosterizeMode.Buckets)` (equal input bins rounded down), `Image.Curves(points, channel, linear, CurveInterpolation.Natural)` (a natural cubic spline) and `Image.BrightnessContrast(brightness, contrast, linear, BrightnessContrastMode)` with `PhotoshopLegacy` (exact) and `PhotoshopSmooth` (an approximation of the current mode). `Adjustment.Posterize`, `Curves` and `BrightnessContrast` have the same overloads. They fuse with other tone steps like the rest.
- `OneImage.Layers`: layer styles. `Layer.Style` takes a `LayerStyle` of drop shadows, inner shadows, outer and inner glows, strokes (outside, inside, center), color overlays and satin, each with blend mode, opacity, color, size, distance, spread or choke and an optional `EffectContour`. Effects are drawn from the layer's shape when the document is composited, with exact signed-distance strokes and Gaussian blurs, and an edit recomputes only the tiles the effects reach. See [docs/layers.md](docs/layers.md#layer-styles).
- `RecursiveAI.OneImage.Psd`: layer effects (`lmfx`/`lfx2`) are read into `Layer.Style` and drawn; `PsdLimits.MaxEffectsPerLayer` (32) bounds them, and `PsdLayerInfo.EffectsNotDrawn` / `EffectsApproximated` count what is not reproduced (gradient and pattern overlays and strokes, gradient glows, bevel and emboss, random grain). The effects block is written back byte for byte; saving a layer with a changed style throws `ImageOperationException`. Against the stored composites of the sample files, 10 more files are fully modeled (170, median 0.111 levels); the stroke files went from 15-40 levels to 0.00-0.16, and layer_effects from 108 to 4.6. See [docs/psd.md](docs/psd.md#layer-effects).

### Changed

- JPEG decoding is faster, with identical output. Full size: the per-row transform is split in two (inverse DCT; then upsampling, color conversion and delivery) and, with three or more cores, each runs on its own thread beside the entropy decoder; with two cores the entropy thread does the inverse DCT itself, and progressive or multi-scan frames overlap the delivery with the transform. A 24 MP 4:2:0 photograph decodes into a reused buffer in 32 ms (was 44-55 on the same loaded worker; ImageSharp 82-97); noisy 8.9 MB files stay entropy-bound at 43 ms, and a smooth 2 MB one goes from 34 to 20 ms on a desktop host. The entropy decoder may now fail on data past the last row a request needs without failing the request, as the single-threaded path never read it. Restart markers: the restart intervals of baseline Huffman scans (1 MP or more) are entropy-decoded on worker threads at the per-call degree, then delivered in order; damaged files give the same rows and the same exception as before. A 24 MP 4:2:0 file with one interval per MCU row decodes in 25.5 ms instead of 32.3 ms at full size and in 9.0 ms instead of 27.0 ms at 1/8 (thumbnail 400 px: 9.0 ms instead of 27.1 ms); files without restart markers are unchanged. Reduced sizes: the 4x4 and 2x2 inverse DCTs of 1/2 and 1/4 scale decoding run on 128-bit vectors (SSE/AVX2 hosts and ARM64 AdvSimd) with scalar references, for 8-bit and 12-bit samples; a 4x4 block takes 26 ns instead of 72 and a 2x2 block 20 ns instead of 32, and a 24 MP decode at 1/2 goes from 38.9 to 31.9 ms (the entropy floor of that file, so 1/4 and 1/8 do not change). 128-bit transforms: the full-size inverse DCT and the forward DCT with quantization have an SSE2/SSE4.1 and AdvSimd path between AVX2 and scalar, bit-identical to both. With AVX2 turned off, a 24 MP decode takes 47 ms (was 79) and a q90 encode 179 ms (was 225); AVX2 times are unchanged. Decode hashes of the sample corpus and of 24 MP files at every scale and hardware setting are the same as before. `tools/JpegHash` writes the test files and prints decode hashes for comparing two builds.
- JPEG encoding is faster, with byte-identical output. Color conversion and chroma averaging use vector kernels, quantized blocks are reordered by placing only their non-zero values, and without restart markers each worker takes the next MCU row and does all of its work (so there is no barrier between stages, and symbol counts are gathered in the same pass as the transform). Finished rows are appended to the output by whichever worker is free. A 24 MP q90 4:2:0 encode with optimized tables takes 51.7 ms at the default degree (was 82.8; ImageSharp 101.7, NetVips 53.3), the gate peak memory went from 4.9 to 3.1 MiB, and a 3 MP encode from 7.3 to 5.2 ms.
- TIFF reading is faster, with identical pixels at every degree and hardware path. Whole-frame reads of a frame of 1 Mpixel or more (`CopyPixelsTo`, `ToArray`) decode strips and tiles in parallel straight into the caller's buffer instead of through 128×128 tiles; blocks are handed out one at a time and returned to the pool as soon as they are converted, so memory stays at a few blocks per thread. MSB-first LZW strips (the usual TIFF kind) go through a whole-block decoder that holds short strings inline, and the 8-bit horizontal predictor is undone with a vector prefix sum; on a corrupt block whose output is already full, a trailing bad code is now ignored, as libtiff does. The 10-page 2000×1500 LZW read takes 46.9 ms at the default degree (was about 60 before the LZW work and 49.9 after it) and allocates 92 KB (was 965); at 8 threads 32.0 ms and on all cores 27.1 ms (NetVips 26), measured on the benchmark worker under load from other jobs. Smaller frames, region reads and frames with a strip over 16 MiB of raw samples keep the tile path. The tile-to-buffer copy of a computed image was measured at 1.9 times a contiguous copy of the same bytes (6.1 ms for 24 MP Rgba32 at the default degree) and left as it is; see [docs/performance.md](docs/performance.md#whole-frame-copy-out).
- WebP encoding needs much less working memory, with byte-identical output. A lossy still image is converted to the encoder's YUV planes strip by strip instead of through a whole-frame RGBA copy (alpha is gathered, one byte per pixel, only if some pixel is translucent); the lossless encoder packs its 32-bit pixels band by band the same way. The lossy encoder no longer keeps whole reconstructed planes (only the last line of each macroblock row and the row being coded), stores the quantized levels compactly (about 1/4 of their former size on a noisy photograph), writes its partitions in 64 KiB chunks instead of doubling arrays, and the file is written to the destination chunk by chunk rather than assembled first. Peak working memory of a 24 MP lossy q75 encode went from 304 to about 101 MB (SkiaSharp 87, Magick.NET 173, NetVips 237, ImageSharp 1450); a 3 MP lossy encode from 22 to 5 MB; a 24 MP lossless encode from 1055 to 851 MB (and to 377 MB by the lossless-state work below). See [docs/performance.md](docs/performance.md#webp-encode-memory).
- The lossless WebP encoder needs less than half the working memory, with byte-identical output. Its transforms run in place on the packed pixels, matches are stored instead of one token per pixel, hash chains cover only the last 2^20 pixels, and the output is written into one array of its exact size. Peak working memory of a 24 MP lossless encode went from 852 to 377 MB (SkiaSharp 663, Magick.NET 737) and a 3 MP one from 107 to 46 MB; time did not change beyond noise (24 MP: 1.07 s to about 0.96 s on the benchmark worker). See [docs/performance.md](docs/performance.md#lossless-encoder-state).
- `RecursiveAI.OneImage.Psd`: posterize, curves and brightness/contrast layers read from PSD files use Photoshop's formulas, and brightness/contrast in Photoshop's current mode is read from its `CgEd` descriptor (it was read as no adjustment). Against the stored composites of 19 sample files the median mean error went from 10.5 to 0.005 levels, and the median over the 152 fully modeled files from 0.275 to 0.134. A model-built posterize, curves or brightness/contrast adjustment saved to PSD reads back with those formulas. See [docs/psd.md](docs/psd.md#adjustment-formulas).

### Fixed

- `RecursiveAI.OneImage.Psd`: a hue/saturation adjustment with saturation or lightness outside -100..100 (found by fuzzing) is kept and not reproduced instead of throwing an argument exception when the file is loaded.
- `bench/gate.sh --skip-peak` no longer crashes while writing its report.

### Known limitations

- Known limitations of the PSD package: saving a PSD after a layer style was edited or added throws `ImageOperationException`, and so does saving after a gradient or pattern fill's brush was replaced; writing layer styles from the model is not built yet. A style or fill left unchanged is written back byte for byte. See [docs/psd.md](docs/psd.md#known-limitations).

## [1.4.0] - 2026-10-23

### Added

- `OneImage.Layers`: a layered document that renders on demand. `Document` holds pixel layers (a `Canvas` at an offset), pass-through and isolated groups, fill layers (solid or gradient brush) and adjustment layers (`Adjustment.Levels`, `Curves`, `HueSaturation`, `ColorMatrix`, ...), each with visibility, opacity, fill opacity, any `BlendMode`, a raster mask (density, feather, outside value), clipping to the layer below and lock flags. `Document.Render()` is a lazy `Image`; a stack of layers renders to exactly the bytes of the equivalent chain of `Composite` calls. `Snapshot()` takes O(layers) and finds the tiles that changed by comparing canvas tile tables, so a re-render after an edit recomputes only the dirty tiles. Layers and documents have serializable descriptions with language-neutral names. See [docs/layers.md](docs/layers.md).
- `DocumentOptions.Spill`: an opt-in disk-spill tile store for a document. Cold tiles move to a temporary file (unlinked on Unix, delete-on-close on Windows) under a byte budget and come back on demand.
- `RecursiveAI.OneImage.Psd` (new package, namespace `OneImage.Psd`): Photoshop PSD and PSB. `PsdFormat` reads the merged image (gray, RGB, indexed, bitmap, CMYK, Lab; 8, 16 and 32 bits; raw, RLE and ZIP channels) as an ordinary `Image` and writes flat documents; `PsdFile` loads the layer tree into an `OneImage.Layers.Document` (pixel layers with offsets, groups, blend modes, opacity and fill opacity, raster and vector masks, clipping, solid fills, levels/curves/hue-saturation/brightness-contrast/exposure/invert/threshold/posterize adjustments) and writes it back, keeping what the model cannot express as blocks (text, smart objects, layer effects, gradient and pattern fills and vector strokes render from their stored pixels and are written back untouched; multichannel documents are refused). Limits for every size read from the file, a `psd` fuzz target and a crafted file per limit. See [docs/psd.md](docs/psd.md).

### Changed

- Layers: rendering is fast and bounded in memory. A layer is composited onto a tile by reading its tiles in place and writing into a tile the render owns, with no per-tile nodes or descriptors, and the disk-spill store reuses an evicted tile's memory as soon as no reader can still hold a span of it, without forcing garbage collections. A cold flatten of 10 full-size 24 MP layers takes 77 ms at the default per-call degree of 4 threads and 34 ms at degree 32, and 50 layers take 361 and 129 ms, allocating 0.25 MB; ImageSharp 3.1.12 takes 72 and 297 ms using every core, so at the default degree this is slower than ImageSharp on those rows (published as an exception in [docs/performance.md](docs/performance.md#layer-flatten-exception)). With AVX2 only, 115 and 544 ms. A 100-layer 24 MP document renders in 1.4 s at about 540 MB peak resident under a 256 MiB spill budget. A pass-through group clipped to a layer below draws its layers onto the clip surface one after another, as if each were clipped to the base. See [docs/layers.md](docs/layers.md).
- `Image.Composite` of 8-bit RGBA onto 8-bit RGBA with the Normal blend mode and source-over runs a vector kernel with bit-identical output to the float path, at about a fifth of the CPU time. The kernel converts through signed integers (AVX2 has no unsigned conversions, so the old code emulated them) and skips the alpha work over an opaque backdrop, which makes it 6.8 times faster on CPUs with AVX2 but without AVX-512 (12.2 to 1.8 ns per pixel).
- Vector kernels no longer lean on conversions that CPUs without AVX-512 have to emulate. Error-diffusion dithering (`Dither`, `Quantize` with a dither), the luma step of `HistogramEqualization`, the 8-bit color-matrix kernel (`ColorMatrix`, `Sepia`, ...) and the float-path RGBA `Composite` kernel converted unsigned 32-bit lanes to float and back, which AVX2 and SSE do not have; they now go through signed lanes and the non-saturating conversion where the range is known. Output is byte-identical on every hardware path (checked by hash under default, AVX-512 off, AVX2 off and intrinsics off). Per pixel on one thread with AVX-512 off: error-diffusion Floyd-Steinberg 60.8 to 18.5 ns (3.3 times), the equalization luma step 0.35 to 0.18 ns, the color-matrix kernel 2.6 to 1.5 ns, the float RGBA composite kernel 2.15 to 1.12 ns. The color matrix also has a four-pixel path for CPUs with 128-bit vectors only (3.7 to 3.1 ns RGBA, 3.8 to 2.5 ns RGB).
- JPEG entropy decoding is faster, with identical output. AC symbols of images of 256 K pixels or more resolve their Huffman code and magnitude bits with one lookup in a 12-bit table; the bit buffer is topped up once per symbol without a branch on its fill level; and progressive AC scans keep the buffer in locals. At a reduced scale where a component contributes only its DC coefficient (the luma of a 4:2:0 image at 1/8), that component's AC data is read past without being stored, and progressive AC scans of such a component are skipped (before, only images where every component was DC-only did this). A 24 MP 4:2:0 photograph decodes at 1/8 scale in 28 ms (was 38), and a 24 MP CMYK file in 90 ms (was 111) on one host; a 24 MP thumbnail (`thumb-jpeg`) takes 27-28 ms (was 38-40) on the benchmark machine. Full-size 4:2:0 decodes are bound by the transform thread, not by entropy decoding, and are unchanged. Decoded pixels are identical to before at every scale and mode (checked by hash over the test corpus with and without hardware intrinsics, and by a test that compares the lookahead path with the plain tables on good and damaged files).
- Resize costs less CPU, with identical output: a box pre-reduce of 8-bit RGB/RGBA now converts and averages in one pass instead of writing a float row first, the horizontal pass computes four output pixels at a time and the vertical pass four vectors at a time (both hide add latency; every sum keeps its tap order). On a decoded 24 MP image at the default degree, 24 MP to 400 px takes 8.8 ms (was 11.5) and a 3x reduction 25.3 ms (was 30.0).
- `RecursiveAI.OneImage.Svg`: filter speed. Gaussian blur and the 8-bit/float/linear-light conversions of filters run on AVX kernels with scalar references and byte-identical output (a 1024 px blur of 400 shapes 10.7 ms against 33.5, a 4096 px blur 156 ms against 491, a drop shadow 17.8 ms against 44.1); the blur works in place without a second buffer, skips empty lines and runs in parallel bands.

## [1.3.0] - 2026-10-22

### Added

- `AlphaComposition.Plus` (descriptor name `plus`): the Porter-Duff plus operator, CSS `plus-lighter`. Premultiplied color and alpha of overlay and backdrop add and clamp at 1; an empty overlay leaves the backdrop, and an opaque backdrop stays opaque.
- `OneImage.Text`: right-to-left text. The Unicode Bidirectional Algorithm (UAX #9, Unicode 17) runs per paragraph, lines are reordered after wrapping, and `TextOptions.TextDirection` (`Auto`, `LeftToRight`, `RightToLeft`) sets the base direction. `TextAlignment.Start` and `End` follow the paragraph direction. Left-to-right text without right-to-left characters skips the algorithm.
- `OneImage.Text`: an Arabic joining shaper (also used for Syriac and N'Ko) with per-glyph form features, and Hebrew with points and cantillation marks.
- `OneImage.Text`: complex-script shaping. An Indic shaper (Devanagari, Bengali, Gurmukhi, Gujarati, Oriya, Tamil, Telugu, Kannada, Malayalam: syllables, reph, half forms, pre-base matras, split vowels, dotted circle for broken clusters), a Universal Shaping Engine shaper (Khmer, Myanmar, Sinhala, Tibetan, Balinese, Javanese and the other USE scripts) and Thai/Lao shaping (SARA AM). Unicode property tables for them are generated by `tools/gen_unicode_tables.py`. Syllable length, reordering and run size are bounded. Line breaking for Thai, Lao, Khmer and Myanmar stays UAX #14 without dictionaries. Against SixLabors.Fonts 2.1.3 on 1,042 cases in 17 Noto subsets, 897 match exactly, 119 differ deliberately (listed with reasons in `docs/text.md`) and the reference throws on 26. A Devanagari paragraph measures in 1.4 ms against 4.0 ms and draws in 2.5 ms against 10.2 ms; a Khmer paragraph 0.53 against 2.8 ms and 1.4 against 7.0 ms (local smoke, loaded host). A `complex` fuzz target covers the shapers.
- `OneImage.Text`: vertical and bottom-to-top layout (`TextOptions.LayoutMode`, with the members of SixLabors.Fonts' enum), from `vhea`, `vmtx`, `VORG`, the `vert`/`vrt2` features and the UAX #50 orientation property; TrueType hinting (`TextOptions.HintingMode.Standard` runs the font's instructions at the drawing size, y positions only, under hard limits; measuring is unchanged); and COLR version 1 paint graphs (gradients, transforms, clips, composite modes) painted by `DrawText`. Compared with SixLabors.Fonts 2.1.3 (vertical: 296 of 296 measurement cases; hinting: mean 0.45 against 1.47 levels unhinted at 9-16 px) and SkiaSharp (COLR v1: mean 0.36 levels). `fuzz/run.sh font` covers hinting and paint graphs. See `docs/text.md`.
- Tests run the official `BidiTest.txt` and `BidiCharacterTest.txt` in full and compare glyphs and layout with SixLabors.Fonts 2.1.3; a `bidi` fuzz target covers mixed-direction text.
- `RecursiveAI.OneImage.Svg` (new package): SVG and gzip `.svgz` as an image format, registered with `new ImageConfiguration().Add(SvgFormat.Instance)` (not part of `ImageConfiguration.Default`, so it trims away when unused). It is drawn directly at the size you ask for, one region at a time (see `DecoderCapabilities.RenderAtSize` below), as 8-bit sRGB RGBA. It draws shapes and paths with fills and strokes (caps, joins, dashes, `paint-order`), linear and radial gradients (focal point, `spreadMethod`, `href` inheritance) and patterns, markers, opacity, `mix-blend-mode` with every CSS blend mode and `isolation`, transforms and `transform-origin`, nested `svg`, `use` and `symbol`, `clipPath` and `mask`, `<style>` sheets (type, class, id, attribute, combinator and structural selectors, specificity, `!important`), `switch` with `systemLanguage`, `data:` images (any raster format the library reads, and nested SVG), all filter primitives and the CSS filter functions, and text (`tspan`, `textPath`, per-character positioning, bidirectional and vertical text, decorations, fallback, paint servers on text, text as a clip) with fonts from `SvgFontOptions` (files, bytes, streams, generic families, installed fonts; `DefaultFontSize` is 16, the CSS `medium` size). It never does I/O: external references, `@font-face`, scripts, SMIL animation and `foreignObject` are not loaded or run, and the XML parser (our own, iterative) refuses DTDs and entity declarations. Documents are untrusted: `SvgLimits` bounds document size, elements, nesting, attributes, style sheets and matching work, path segments, `use` fan-out and reference depth, layers, pattern tiles, embedded images, filter size and text, a document that exceeds one fails with `ImageLimitException` before the memory is allocated, and every limit has a hostile-document test. The XML, path-data and render fuzz targets ran clean. Against the public test collection of the resvg project (its files and reference PNGs only; a test passes at no more than 0.25% of pixels differing by more than 24 of 255 over white), 1,513 of 1,706 files pass (88.7%): shapes 128 of 133, painting 277 of 307, structure 197 of 230, paint-servers 146 of 154, masking 91 of 93, filters 395 of 406 (97.3%), text 279 of 383 (72.8%; variable and color fonts are not supported). Edge-only failures come from exact-area anti-aliasing against the reference's supersampling. An icon at 256 px renders in 141 µs including the load and a 3,000-shape illustration at 1024 px in 25 ms, against 363 µs and 79 ms for Svg.Skia 5.2.3. See `docs/svg.md`.
- `OneImage.Text`: `TextShaping` (`GetBidiLevels`, `GetVisualOrder`, `ShapeRun`, `IsUprightInVerticalText`), `ShapedCluster` (advance, outline, `VerticalAdvance`, `GetUprightOutline`), `ShapingOptions` (including `Vertical`) and `FontFaceInfo`, for callers that lay text out themselves: shaped clusters with their advances and outlines, one bidirectional paragraph at a time, upright or rotated in a vertical column.
- `OneImage.Text`: subtables the shaping engine cannot use now count against a run's work budget, so a font with lookups of tens of thousands of them no longer costs seconds per run (a fuzz-found font that took 3.5 s per 1,200 glyphs now takes milliseconds; shaping results are unchanged).
- `Brush.LinearGradient(..., Matrix3x2 transform, ...)` places a gradient through an affine transform; `Brush.RadialGradient(center, radius, focalCenter, focalRadius, ...)` is a two-circle (focal) gradient with an optional transform; `Brush.FromImage(source, ImageSampling.Bilinear, ...)` reads an image brush with bilinear sampling on premultiplied color (new `ImageSampling` enum). The existing brushes are unchanged.
- `DecoderCapabilities.RenderAtSize` and `DecodeRequest.TargetWidth`/`TargetHeight`: a vector decoder is asked for the frame at its final size when a resize sits directly on the load, so nothing is scaled as a raster.
- `Image.ApplyMask(mask, channel, x, y, linear)` and `MaskChannel`: multiplies an image's coverage by a per-pixel mask taken from another image (its alpha, or its luminance times alpha), lazily and tile by tile; everything outside the mask becomes transparent. This is the layer-mask operation the SVG renderer composites masked groups with.

### Changed

- Tiles replaced by a write after `Canvas.Snapshot()` are reference counted. When a snapshot's tile table has outlived a collection, its tiles go back to the tile pool once the last snapshot reading them is collected, instead of being left to the garbage collector; `Canvas.Dispose` and `Image.FromPixels` do the same at once. Ten whole-frame draws on a 24 MP canvas, each after a dropped snapshot, allocate about 400 MB instead of about 940 MB, and in-place draws after a snapshot on a 2000 x 2000 canvas allocate a third less. Snapshots that are dropped within one collection are not tracked, so small edits cost what they did.
- `Resize` with `Fit.Cover` pushes its crop down to a decoder that can produce a region.
- Drawing and SVG rendering cost less per shape: a `Canvas` fill reuses its flattened path, edge table and buckets from one fill to the next on a thread, the tile rasterizer sums and clears only the accumulator cells an edge touched, tile workers no longer share one scratch bag, and 8-bit/float RGBA row conversion skips its temporary float rows. Output is unchanged. In `RecursiveAI.OneImage.Svg`, opacity and blend layers are read in place and give their tiles back to the pool, which cuts the allocation of a blend-heavy drawing from 65 MB to 7 MB per render; an icon at 256 px renders in 118 µs (298 µs before) and the 3,000-shape illustration in 11.5 ms (25.2 ms).
- Packaging: `RecursiveAI.OneImage.Text` and `RecursiveAI.OneImage.Svg` use internals of the packages they build on, so they now depend on the exact version they were built with (`[x.y.z]` of `RecursiveAI.OneImage`, and of `RecursiveAI.OneImage.Text` for Svg) instead of "x.y.z or later"; upgrading the core package alone can no longer end in a `MissingMethodException`. `RecursiveAI.OneImage.Web` keeps its range.

## [1.2.0] - 2026-10-22

### Added

- `RecursiveAI.OneImage.Text`, a separate package for fonts and text: `FontCollection` loads TrueType, OpenType/CFF, TrueType Collections and WOFF 1.0 (own inflate); `TextOptions` (origin, wrapping, line spacing, tab width, dpi, horizontal, vertical and text alignment, kerning), `TextMeasurer` (advance, ink bounds, lines, character boxes), `TextBuilder.GeneratePath` (text as a `Path`) and `DrawText` on `Image` and `Canvas` with a brush and/or pen. Outlines, advances, kerning, line counts and bounds match SixLabors.Fonts 2.1.3; rendering agrees with ImageSharp.Drawing 2.1.7 DrawText to coverage differences. See `docs/text.md`. A fuzz target `font` covers the parsers.
- OpenType shaping in `RecursiveAI.OneImage.Text`: GDEF glyph classes and mark filtering sets, GSUB lookup types 1-8 and GPOS types 1-9 with all lookup flags, so ligatures (`fi`, `ffl`), `ccmp` compositions, language forms (`locl`), contextual alternates, pair kerning and mark positioning on bases, ligatures and other marks work for Latin, Greek and Cyrillic. `TextOptions.Features` (`FontFeature.On("smcp")`, `Off("liga")`, alternates by value) and `TextOptions.Language` choose features and language forms; `KerningMode.None` is the `kern` feature off. Lookups are bounded in depth, work and growth, and damaged layout tables are ignored. Glyph ids and origins match SixLabors.Fonts 2.1.3 on Noto Sans; measuring and drawing a ligature-heavy paragraph is 8x and 19x faster. See `docs/text.md`.
- Unicode text segmentation in `RecursiveAI.OneImage.Text`: wrapping now ends lines at the break opportunities of the Unicode line breaking algorithm (UAX #14, Unicode 17.0: spaces, hyphens, soft hyphen, zero width space, no-break space and word joiner, quotation marks and brackets, numbers, East Asian text, Korean syllables, emoji sequences, flags), and never inside an extended grapheme cluster (UAX #29): `GetCharacterBounds` returns one box per cluster. New `TextOptions.WordBreaking` (`Standard`, `BreakAll`, `KeepAll`, `BreakWord`) and `TextOptions.TextJustification` (`None`, `InterWord`, `InterCharacter`), with ImageSharp's names and behavior. The property tables (72 KB) are generated from the Unicode Character Database by `tools/gen_unicode_tables.py`; `LineBreakTest.txt` (19,338 cases) and `GraphemeBreakTest.txt` (766 cases) pass in full. Ordinary text wraps at the same places as SixLabors.Fonts 2.1.3 (1,590 cases, none different), and justification matches it to 0.0001 px; text with break opportunities inside words differs, and `docs/text.md` lists why.
- Rich text, font fallback, text on a path and installed fonts in `RecursiveAI.OneImage.Text`. `TextOptions.TextRuns` (`TextRun`: its own font and size, `TextAttributes` super- and subscript, `TextDecorations` underline, strikeout and overline at the font's positions and thicknesses, brush, pen and per-decoration pens) works through layout, measuring, `TextBuilder.GeneratePath` and `DrawText`; lines mix sizes and faces. `TextOptions.FallbackFontFamilies` shapes characters a font lacks in the first fallback family that has them. `TextOptions.Path` lays text along a `Path`, rotating each glyph to the tangent, with open paths continued straight and closed ones wrapped. `SystemFonts` / `SystemFontSet` find installed fonts by scanning the standard directories of Windows, macOS and Linux, reading only name tables until a family is requested. Glyph ink boxes, advances, line counts and decoration segments match SixLabors.Fonts 2.1.3 to 0.01 px or better and text on a path matches ImageSharp.Drawing 2.1.7 to 0.001 px on lines; the differences (wrapping with fallback, nested runs, one reference kerning quirk, closed-path edges) are listed in `docs/text.md`. Run counts (16,384), fallback families (32), scan depth and file counts are bounded. Color glyphs (COLR v0) work inside runs and in fallback faces: a run's brush fills the foreground layers, layers with their own color keep it, and the pens draw last. New fuzz targets `richtext` and `sysfont`.

### Changed

- Strokes whose outline lies on itself along an edge (a path that doubles back, a closed two-point figure, a cusp) are drawn with the coverage of the union, not the sum: their edge pixels were up to twice as dense. The outline is merged only when such a turn (sharper than about 172 degrees) occurs, so other strokes are unchanged in output and time (stroke benchmark rows within noise).
- `Canvas.Fill(..., linear: true)` (and `Draw` with `linear: true`) no longer reads the canvas through a public snapshot: without an outside snapshot it swaps in fresh pooled tiles and returns the replaced ones, and it gives back the tiles its one-shot graph cached, which used to fill the shared tile cache (up to its 256 MiB budget) until the canvas was collected. A linear-light fill of a circle on a 2000 x 2000 canvas allocates 65 MB instead of 82 MB, with identical output. The color for a linear-light solid fill is now computed without leaving a pooled tile behind.
- Linear-light fills and strokes (`linear: true`) on 8-bit gray and RGB images and canvases without an embedded profile now decode, blend and encode only the covered pixels instead of converting whole tiles to float. On a 2000 x 2000 Rgba32 image a solid circle fill took 74 ms and allocated 52 MB, and on a canvas 242 ms and 65 MB; now both take about 2 ms (encoded: 1.9 and 1.3 ms) and allocate 24 KB. Gradient, Multiply and stroke fills are within 1.5x of their encoded cost. Output agrees with the whole-tile conversion path to 1 level at 8 bits (untouched pixels are now never rewritten). Other formats and images with an embedded profile keep the whole-tile path.
- `Canvas.Clip` no longer copies tiles through a public snapshot: it swaps in fresh pooled tiles and returns the replaced and cached ones to the pool. A blur clipped to a circle on a 2000 x 2000 canvas allocates 88 KB instead of 9.6 MB, at the same speed and with identical output.

- WOFF 2.0 fonts in `RecursiveAI.OneImage.Text`: `FontCollection.Add` and `AddCollection` read single fonts and collections, with the transformed `glyf`/`loca` and `hmtx` tables, on the package's own Brotli decoder (RFC 7932, safe managed code; the BCL decoder is native and is not used). Declared sizes and expansion are bounded before anything is allocated. Faces, outlines, advances, kerning and shaping equal the source fonts'. A fuzz target `brotli` joins `font`. See `docs/text.md`.
- Color glyphs in `RecursiveAI.OneImage.Text`: `TextOptions.ColorFontSupport` (`MicrosoftColrFormat` by default, as in SixLabors.Fonts; `None` turns it off) and `ColorPaletteIndex` make `DrawText` on `Image` and `Canvas` paint COLR version 0 layers with CPAL palette colors or the brush (palette index 0xFFFF); `Font.ColorPaletteCount` and `Font.HasColorGlyph`. Matches ImageSharp.Drawing 2.1.7 to a mean of 0.07 levels on a layered test font. COLR version 1 glyphs draw as their plain outline. Text as a path stays monochrome.

## [1.1.0] - 2026-10-22

### Added

- Vector drawing foundation (`OneImage.Drawing`): `Path`, `PathBuilder` (lines, quadratic and cubic Béziers, SVG elliptical arcs), shape factories (rectangle, rounded rectangle, ellipse, circle, polygon, regular polygon, star, combine), transforms, reverse, length, bounds, flattening, and strict bounded SVG path-data parsing (`Path.TryParseSvg`). `Image.Fill`, `Image.Clear`, `Canvas.Fill` and `Canvas.Clear` fill paths with a solid `Brush`: exact-area anti-aliasing (or none), non-zero and even-odd rules, blend modes, Porter-Duff operators, opacity, a transform, and linear-light blending. `Image` fills are lazy and a run of fills computes in one pass; `Canvas` fills draw in place in parallel with identical bytes. See `docs/drawing.md`. A fuzz target `svg` covers the path parser.
- Strokes: `Image.Draw` / `Canvas.Draw` with a `Pen` (any brush, width, `StrokeJoin` Miter/Round/Bevel/Square with a miter limit, `StrokeCap` Butt/Round/Square, dash patterns with offset, presets Dash/Dot/DashDot/DashDotDot) or a color and width; helpers `DrawLine`, `DrawPolyline`, `DrawPolygon`, `DrawBeziers`, `DrawRectangle`, `DrawEllipse`; and `Path.GenerateOutline` returning the stroke as a `Path`. Overlapping parts of one stroke are painted once, so translucent pens are even. 6 to 7 times faster than ImageSharp.Drawing on strokes with a fifth to a quarter of the allocation; see `docs/drawing.md`.
- Brushes for fills (`OneImage.Drawing.Brush`): linear, radial and elliptic gradients with color stops and the repetition modes none, repeat, reflect and dont-fill; a path gradient; pattern brushes with the hatch presets (horizontal, vertical, forward and backward diagonal, 10%, 20%, min); an image brush with region, offset, transform and tiling; and a recolor brush. Gradients interpolate premultiplied colors in encoded values by default and blend in linear light with `linear: true`, which now works with every brush. `Brush` is public to derive from: implement `FillRow` (and `ReadsBackdrop` for brushes that read the existing pixels). Opaque brush colors over fully covered pixels are written directly, through a vector kernel for 8-bit RGBA. Agrees with ImageSharp.Drawing 2.1.7 to rounding on every brush and mode; see `docs/drawing.md` for the differences.
- `Image.Composite(..., blend:, alpha:)`: all 24 Photoshop/W3C blend modes (`BlendMode`: Multiply, Screen, Overlay, Darken, Lighten, Color Dodge/Burn, Hard/Soft/Vivid/Linear/Pin Light, Hard Mix, Difference, Exclusion, Add, Subtract, Linear Burn, Divide, Hue, Saturation, Color, Luminosity) and the twelve Porter-Duff operators (`AlphaComposition`). Normal source-over output is unchanged.
- `Image.Perspective`: a projective (perspective) transform from a `ProjectiveMatrix`, a `ProjectiveTransformBuilder` (taper, rotation, scale, skew, translation, matrices, with `Append` and `Prepend` forms) or four corner points. `ProjectiveMatrix` also builds quad-to-quad maps.
- `Fit.BoxPad` and `Fit.Min` (ImageSharp's `ResizeMode.BoxPad` and `Min`), the aliases `Fit.Max` and `Fit.Crop`, and `Image.ResizeInto` for resizing into a rectangle of a canvas (`ResizeMode.Manual`).
- Resampling filters `Hermite`, `Lanczos5`, `Lanczos8`, `Robidoux`, `RobidouxSharp`, `Spline` and `Welch`, with the aliases `Bicubic` and `Triangle`, in `Resize` and in the rotate, affine and perspective samplers.
- Neighborhood effects, matching ImageSharp 3.1.12: `Pixelate`, `OilPaint`, `Vignette`, `Glow`, `BokehBlur`, `GaussianSharpen`, `DetectEdges` (`EdgeDetector`: Sobel, Prewitt, Scharr, RobertsCross, Kayyali, Laplacian3x3/5x5, LaplacianOfGaussian, Kirsch, Robinson) and `EntropyCrop`. `OilPaint` centers its window, where ImageSharp's is shifted; see the migration guide.
- Color matrix: `Image.ApplyColorMatrix(ColorMatrix)` with a public `ColorMatrix` (ImageSharp's 5x4 layout), and the looks built on it: `Sepia`, `BlackWhite`, `Kodachrome`, `Lomograph`, `Polaroid`, `ColorBlindness(ColorBlindnessMode)` and `Opacity`. `Lomograph` and `Polaroid` include ImageSharp's vignette and glow; `ColorMatrix.Lomograph` and `.Polaroid` are the plain matrices. They fuse with the other color ops into one pass per tile, and a color chain directly on a decode now runs on rows as they are decoded when the whole frame is read at once.
- `Image.HistogramEqualization`: global, adaptive tile interpolation and adaptive sliding window equalization with histogram clipping, luminance levels and tile count, matching ImageSharp 3.1.12 within 1 level at 8 bits (`HistogramEqualizationMethod`). The luminance is mapped and written to all color channels, as in ImageSharp.
- `RecursiveAI.OneImage.Web`, a separate package with ASP.NET Core middleware for on-the-fly image processing (`AddOneImage()` / `UseOneImage()`): URL commands for size, fit, anchor and focal point, filter, background, format, quality and orientation, with ImageSharp.Web query names accepted too; presets and a presets-only mode; web root, folder, `IFileProvider` and custom providers; a disk cache with configurable layout, ETag and Last-Modified validators with 304 answers, source-change invalidation and single processing of concurrent identical requests; HMAC-signed URLs with a signer and a Razor tag helper; request hooks; and size, source and concurrency limits. See `docs/web.md`.
- Histograms, thresholds and dithering, matching ImageSharp 3.1.12: `Image.AutoLevel`, `Image.AdaptiveThreshold`, and a public `Image.Dither(palette, dither, scale, fastMatch)` (`fastMatch` defaults to true: ImageSharp's order-dependent cell matching, bit-identical to its output; `false` matches each pixel exactly) and `BinaryDither`. The `Dither` enum gains Atkinson, Burkes, JarvisJudiceNinke, Sierra2, Sierra3, SierraLite, StevensonArce, Stucki, Bayer2x2, Ordered3x3, Bayer4x4, Bayer8x8 and Bayer16x16 (they also work in `Quantize` and the GIF encoder). `Quantizer` (Wu, Octree, WebSafe, Werner) selects the palette builder in `Quantize` and `GifEncoderOptions.Quantizer`, and `KnownPalettes.WebSafe` and `KnownPalettes.Werner` are public. Existing GIF and indexed-PNG output is unchanged.
- Boolean operations on paths: `PathBoolean` (`path.Boolean(BooleanOperation, other, ...)`, `Union`, `Intersect`, `Subtract`, `Xor`, `UnionAll`, `Resolve`, `Offset`) with exact integer geometry on a 1/256 px grid, per-operand non-zero or even-odd rules, and polygon results without overlaps. `Image.Clip(path, operations)` / `Canvas.Clip` run any operations only inside a path with anti-aliased edges, and `Fill` / `Draw` take `clip:` to limit a shape to a clip path. A 200-circle union takes 7 ms against ImageSharp.Drawing's 11 ms with one seventh of the allocation, and a Gaussian blur clipped to a circle on 2000 x 2000 takes 12-13 ms against 56 ms; see `docs/drawing.md`.

## [1.0.0] - 2026-10-22

First release, published on NuGet as `RecursiveAI.OneImage` (namespace `OneImage`).

### Added

- Lazy, immutable `Image` and mutable tiled `Canvas` on one engine, with O(1) snapshots.
- Codecs: PNG (including APNG and indexed output), JPEG (baseline, progressive, arithmetic, 12-bit, CMYK, shrink-on-load), WebP (lossy, lossless, animation), GIF (animation, quantizing, dithering), TIFF (including BigTIFF, CCITT and multi-page), BMP and ICO.
- ICC color management (v2 and v4 profiles, built-in profiles, a generic CMYK profile), resampling in linear light, geometry, tone and filter operations, analysis, and normal-mode compositing.
- `Image.Thumbnail`, which applies EXIF orientation, converts to sRGB and strips EXIF, XMP and IPTC by default.
- Size limits on by default, checked from headers before allocation; typed exceptions; a fuzz target for every decoder and parser.
- Depends only on the .NET base class library; NativeAOT- and trim-compatible.
- Documentation: a guide, a migration guide from ImageSharp and System.Drawing, a comparison with other libraries, and a [performance page](https://github.com/recursive-ai-oss/oneimage-csharp/blob/v1.0.0/docs/performance.md) with the benchmark method and every loss.

[Unreleased]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.16.0...HEAD
[1.16.0]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.15.0...v1.16.0
[1.15.0]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.14.0...v1.15.0
[1.14.0]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.13.0...v1.14.0
[1.13.0]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.12.0...v1.13.0
[1.12.0]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.11.8...v1.12.0
[1.11.8]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.11.6...v1.11.8
[1.11.7]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.11.6...v1.11.7
[1.11.6]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.11.5...v1.11.6
[1.11.5]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.11.4...v1.11.5
[1.11.5-preview.1]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.11.4...v1.11.5-preview.1
[1.11.4]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.11.3...v1.11.4
[1.11.3]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.11.2...v1.11.3
[1.11.2]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.11.1...v1.11.2
[1.11.1]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.11.0...v1.11.1
[1.11.0]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.10.5...v1.11.0
[1.10.5]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.10.4...v1.10.5
[1.10.4]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.10.3...v1.10.4
[1.10.3]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.10.2...v1.10.3
[1.10.2]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.10.1...v1.10.2
[1.10.1]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.10.0...v1.10.1
[1.10.0]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.9.0...v1.10.0
[1.9.0]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.8.1...v1.9.0
[1.8.1]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.8.0...v1.8.1
[1.8.0]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.7.0...v1.8.0
[1.7.0]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.6.0...v1.7.0
[1.6.0]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.5.0...v1.6.0
[1.5.0]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.4.0...v1.5.0
[1.4.0]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.3.0...v1.4.0
[1.3.0]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.2.0...v1.3.0
[1.2.0]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.1.0...v1.2.0
[1.1.0]: https://github.com/recursive-ai-oss/oneimage-csharp/compare/v1.0.0...v1.1.0
[1.0.0]: https://github.com/recursive-ai-oss/oneimage-csharp/releases/tag/v1.0.0

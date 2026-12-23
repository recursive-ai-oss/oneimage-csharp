# AVIF

OneImage reads **what an AVIF file says about its picture**, not the picture.
`Image.Identify`, `TryIdentify` and `IdentifyAsync` work on AVIF in the default
configuration. There is no AV1 decoder yet: every `Load`, `TryLoad` and
`Thumbnail` of an AVIF file fails at once with `ImageFormatException` (or returns
`false`), and AVIF is not written.

```csharp
ImageInfo info = Image.Identify("photo.avif");
Console.WriteLine($"{info.Width}x{info.Height} {info.Frames[0].Format}, {info.Frames.Count} frame(s)");
```

A file is AVIF when its `ftyp` box lists the brand `avif` or `avis`, as the
major brand or a compatible one. HEIC files are not taken for AVIF.

## What is reported

| Property | Source |
|---|---|
| `Width`, `Height` | The size **as displayed** (below) |
| Pixel format | Gray or RGB, with alpha if there is an alpha image; 8 bits, or 16 for 10- and 12-bit files |
| `Metadata.IccProfile` | The ICC profile of the primary image (of its first tile if a grid has none) |
| `Frames`, `Delay`, `LoopCount` | Image sequences |

Still images, grids (the size of the whole grid), sequences, 8, 10 and 12 bits,
4:0:0 to 4:4:4 and alpha (including one alpha image per grid tile) are
understood.

### Size

The size is the one a web browser gives for the file, so it can be used for page
layout:

1. the image's spatial extent (`ispe`; the track size for a sequence);
2. then the clean aperture (`clap`), **only if it starts at the top-left corner**
   and lies inside the image. The AVIF specification allows no other crop on its
   own, and browsers ignore any other one;
3. then the rotation (`irot`);
4. mirroring (`imir`) leaves the size alone.

The three are applied in that order, which is the one the specifications require,
even if a file lists them differently. A file that does not mark one of them as
essential is refused. `Metadata.Orientation` is always 1.

This differs from JPEG, where `Identify` reports the stored size with the EXIF
orientation beside it. An EXIF orientation inside an AVIF file is ignored, as
browsers ignore it.

### Sequences

A file whose major brand is `avis` reports one frame per sample, each with its
delay. `LoopCount` is 0 (for ever) when the edit list repeats and the track has no
end, the number of plays when it has one, and 1 without a repeating edit list.
Other files report their primary image as a single frame.

## Partial files

Only the boxes that describe the image are read: `meta` for a still image, `moov`
for a sequence. The first part of a file is therefore enough once that box is
complete; picture data may be missing. A description that is itself cut off throws
`ImageFormatException`.

## Not read

- The picture data: no pixels, no thumbnails.
- EXIF and XMP items, and colour code points (`nclx`); only an ICC profile is
  reported.
- Depth maps, gain maps, sample transforms, entity groups and thumbnail items.
- Data in other files (`dref`).
- Properties a file marks as essential that this reader does not know make the
  file unreadable, as the format asks.

## Limits

[`ImageLimits`](guide.md#limits) apply to the reported size, to the coded size
before cropping, to every grid tile, to the number of frames and to the ICC
profile. Fixed bounds apply as well: a `meta` or `moov` box of 16 MiB, 4,096
top-level boxes, 131,072 items, 32,767 properties, 262,144 extents and references,
65,536 tiles and 256 tracks.

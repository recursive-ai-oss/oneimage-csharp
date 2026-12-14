# Target frameworks

| Package | Frameworks |
|---|---|
| `RecursiveAI.OneImage` | `net8.0`, `net10.0` |
| `RecursiveAI.OneImage.Psd` | `net8.0`, `net10.0` |
| `RecursiveAI.OneImage.Web` | `net8.0`, `net10.0` (ASP.NET Core 8 or 10 shared framework) |
| `RecursiveAI.OneImage.Text` | `net10.0` |
| `RecursiveAI.OneImage.Svg` | `net10.0` |
| `RecursiveAI.OneImage.Metafile` | `net10.0` |
| `RecursiveAI.OneImage.Pdf` | `net10.0` |

Text, Svg, Metafile and Pdf are `net10.0` only for now, because the font and PDF libraries they build on (`RecursiveAI.OneFont`, `RecursiveAI.OnePdf`, `RecursiveAI.OnePdf.Fonts`) ship for `net10.0` only. They move when those do.

The core, Psd and Web packages give the same results on both frameworks: decoders are bit-exact, encoders write the same bytes, and the float operations produce the same pixels. Where .NET 8 lacks a vector helper that .NET 10 has, the `net8.0` build uses a small internal stand-in with the same results, and `net10.0` keeps calling the framework's own method.

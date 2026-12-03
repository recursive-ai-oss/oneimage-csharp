# Third-party notices

## FOGRA39 characterization data

`data/FOGRA39.txt` is the unmodified FOGRA39 characterization data, copied from the ICC characterization data registry
(https://registry.color.org/cmyk-registry/chardata/FOGRA39.txt). Originator: Fogra, www.fogra.org.

Fogra's terms of use permit free use and redistribution of the characterization data, including as part of commercial and
non-commercial software, provided that the data are distributed unmodified and Fogra is identified as the source. The
designation FOGRAxx may be used solely to identify the respective reference data. Such use does not imply certification,
approval or endorsement by Fogra.

The library's generic CMYK profile is derived from this data by `tools/GenericCmyk`. It is this project's own profile, named
after this library; it is not a Fogra profile and Fogra has not certified, approved or endorsed it.

## ICC sRGB profiles (test data only)

`tests/testdata/icc/sRGB_v4_ICC_preference.icc` and `tests/testdata/icc/sRGB2014.icc` are published by the International
Color Consortium (https://registry.color.org/rgb-registry/srgbprofiles) under its general licensing terms for ICC profiles:
permission to use, copy and distribute the files for any purpose is granted without fee, provided the files are not changed
(including the ICC copyright notice tag) and the name of the ICC is not used in advertising or publicity. They are provided
"AS IS" with no express or implied warranty. They are used only by the test project and are not part of the shipped package.

## Noto font subsets (test data only)

The files in `tests/testdata/fonts/` are subsets of Noto Sans (Copyright 2015 Google LLC) and Noto Sans CJK (Copyright 2014-2021
Adobe), made by `tools/TextFonts/make-test-fonts.py`: fewer glyphs, hinting removed, and in one face a synthetic legacy `kern`
table. The fonts are licensed under the SIL Open Font License 1.1; the license text is `tests/testdata/fonts/OFL.txt`. They are
used only by the test and benchmark projects and are not part of the shipped package.

The `.woff2` files next to them are the same subsets converted with the reference WOFF2 compressor (`tools/TextFonts/make-woff2-fonts.py`; one also carries the optional `hmtx` transform), under the same license. `OneImageColorTest-V0.ttf` and `-V1.ttf` are fonts of geometric shapes drawn by `tools/TextFonts/make-color-fonts.py` (COLR and CPAL tables); they contain no third-party glyphs and are covered by this project's licenses.

`tests/testdata/fonts/NotoSans-Shaping-Subset.ttf` is a further Noto Sans subset (Copyright 2015 Google LLC, SIL Open Font License 1.1, same license text) made by `tools/TextFonts/make-shaping-fonts.py`: Latin, Greek, Cyrillic and the combining marks, hinting removed, with all of the font's GSUB, GPOS and GDEF layout kept. It is used only by the test and benchmark projects.

`tests/testdata/fonts/NotoSansArabic-Subset-Regular.ttf` (Noto Sans Arabic, Copyright 2015-2020 Google LLC) and `NotoSansHebrew-Subset-Regular.ttf` (Noto Sans Hebrew, Copyright 2019 Google Inc.) are subsets made with fontTools' `pyftsubset` (the needed letters, marks and digits, all layout features kept, hinting removed). `NotoSans-Bidi-Subset.ttf` merges those two and the Noto Sans subset into one font. All three are under the SIL Open Font License 1.1 (same license text) and used only by the test, benchmark and fuzz projects.

`tests/testdata/fonts/Noto{Sans,Serif}<Script>-Subset-Regular.ttf` for Balinese, Bengali, Devanagari, Gujarati, Gurmukhi, Javanese, Kannada, Khmer, Lao, Malayalam, Myanmar, Oriya, Sinhala, Tamil, Telugu, Thai (Noto Sans) and Tibetan (Noto Serif Tibetan) are subsets of the Noto script fonts (Copyright 2022 The Noto Project Authors, https://github.com/notofonts/<script>; Bengali Copyright 2025), made by `tools/TextFonts/make-complex-fonts.py` with the needed letters, signs and marks, all layout tables kept and hinting removed. They are under the SIL Open Font License 1.1 (same license text) and used only by the test, benchmark and fuzz projects.

`tests/testdata/fonts/NotoSans-Hinted-Subset.ttf` is a Latin subset of Noto Sans (Copyright 2015 Google LLC, SIL Open Font License 1.1, same license text) made by `tools/TextFonts/make-hinted-fonts.py` with its TrueType instructions (`fpgm`, `prep`, `cvt `, glyph programs) kept, for the hinting tests. Test and benchmark projects only.

`tests/testdata/fonts/ColrV1-TestGlyphs.ttf` is the static COLR version 1 test font of the googlefonts/color-fonts repository (https://github.com/googlefonts/color-fonts, `fonts/test_glyphs-glyf_colr_1.ttf`, built 2024-05-27), used unmodified under the Apache License 2.0 (https://www.apache.org/licenses/LICENSE-2.0) by the test project only.

`tests/testdata/fonts/RobotoFlex.subset.ttf` (Roboto Flex, a variable font, SIL Open Font License 1.1, `RobotoFlex-LICENSE-OFL.txt`), `NotoColorEmojiCBDT.subset.ttf` (bitmap glyphs; Apache License 2.0, `NotoColorEmojiCBDT-LICENSE_APACHE.txt`), `NotoColorEmojiCOLR.subset.ttf` (COLR version 1 and SVG glyphs; SIL Open Font License 1.1, `Noto-LICENSE-OFL.txt`), `TwitterColorEmoji.subset.ttf` (SVG glyphs; MIT, `TwitterColorEmoji-LICENSE-MIT.txt`) and `CFF-and-SBIX.otf` (sbix bitmaps; Apache License 2.0, `CFF-and-SBIX-LICENSE-APACHE.txt`) are the subset fonts the resvg project's text tests draw with, copied unmodified from that collection (commit 5192641d4fd67aef5c0c4d667d570e338da15361) for the SVG test project only.

## Unicode Character Database (generated tables and test data)

`src/OneImage.Text/Unicode/VerticalOrientationData.g.cs` (generated by `tools/gen_vertical_orientation.py`) holds the Vertical_Orientation data (UAX #50) of Unicode 17.0.0. The line break, grapheme, bidirectional and shaping property tables are in the `RecursiveAI.OneFont` package. `tests/testdata/unicode/` holds the unmodified conformance files `LineBreakTest.txt`, `GraphemeBreakTest.txt`, `BidiTest.txt` and `BidiCharacterTest.txt` of the same release, which only seed the fuzz targets. The data files are used under the Unicode License v3:

    UNICODE LICENSE V3

    COPYRIGHT AND PERMISSION NOTICE

    Copyright © 1991-2025 Unicode, Inc.

    NOTICE TO USER: Carefully read the following legal agreement. BY
    DOWNLOADING, INSTALLING, COPYING OR OTHERWISE USING DATA FILES, AND/OR
    SOFTWARE, YOU UNEQUIVOCALLY ACCEPT, AND AGREE TO BE BOUND BY, ALL OF THE
    TERMS AND CONDITIONS OF THIS AGREEMENT. IF YOU DO NOT AGREE, DO NOT
    DOWNLOAD, INSTALL, COPY, DISTRIBUTE OR USE THE DATA FILES OR SOFTWARE.

    Permission is hereby granted, free of charge, to any person obtaining a
    copy of data files and any associated documentation (the "Data Files") or
    software and any associated documentation (the "Software") to deal in the
    Data Files or Software without restriction, including without limitation
    the rights to use, copy, modify, merge, publish, distribute, and/or sell
    copies of the Data Files or Software, and to permit persons to whom the
    Data Files or Software are furnished to do so, provided that either (a)
    this copyright and permission notice appear with all copies of the Data
    Files or Software, or (b) this copyright and permission notice appear in
    associated Documentation.

    THE DATA FILES AND SOFTWARE ARE PROVIDED "AS IS", WITHOUT WARRANTY OF ANY
    KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
    MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT OF
    THIRD PARTY RIGHTS.

    IN NO EVENT SHALL THE COPYRIGHT HOLDER OR HOLDERS INCLUDED IN THIS NOTICE
    BE LIABLE FOR ANY CLAIM, OR ANY SPECIAL INDIRECT OR CONSEQUENTIAL DAMAGES,
    OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS,
    WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION,
    ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THE DATA
    FILES OR SOFTWARE.

    Except as contained in this notice, the name of a copyright holder shall
    not be used in advertising or otherwise to promote the sale, use or other
    dealings in these Data Files or Software without prior written
    authorization of the copyright holder.

## Brotli (static dictionary and test data)

`src/OneImage.Text/Compression/brotli-dictionary.bin` is the static dictionary of RFC 7932 (Appendix A, 122,784 bytes), and `BrotliTables.cs` holds the word transforms of its Appendix B and the context lookup tables of its section 7.1, all extracted from the RFC text by `tools/BrotliTables/gen.py`. The RFC is published by the IETF Trust under its license for code components; the dictionary is also distributed by the Brotli project under the MIT license below. The decoder itself is written from the RFC.

The files in `tests/testdata/brotli/` are test vectors from the Brotli project's `tests/testdata` (Copyright (c) 2009, 2010, 2013-2016 by the Brotli Authors), used under the MIT license whose text is in `tests/testdata/brotli/LICENSE`. They are used only by the test project.

## resvg test collection

`tests/testdata/resvg/` holds the SVG test files, reference PNGs and shared resources of the public test collection of the resvg project (https://github.com/linebender/resvg, `crates/resvg/tests`, commit 5192641d4fd67aef5c0c4d667d570e338da15361). The resvg repository is licensed under either the MIT license or the Apache License 2.0; the collection carries no separate terms. We use it under the MIT license (Copyright 2017 the Resvg Authors), whose text is in `tests/testdata/resvg/LICENSE-MIT` (the Apache text is next to it). Only the test project reads these files; none of resvg's code is used or copied. The fonts the text tests render with have their own licenses and are not copied here.

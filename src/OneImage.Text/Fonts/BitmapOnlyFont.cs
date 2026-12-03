namespace OneImage.Text.Fonts;

/// <summary>
/// Fonts that draw only bitmaps or SVG documents (a CBDT, sbix or SVG table and no outlines) have no <c>glyf</c> or CFF table, which
/// the outline reader requires. Such a font is given empty outlines (a <c>glyf</c> table with nothing in it and a matching <c>loca</c>)
/// so its character map, metrics and shaping tables load; the picture data is read from the original tables.
/// </summary>
internal static class BitmapOnlyFont
{
    /// <summary>
    /// Rebuilds a plain TrueType or OpenType file that has picture tables but no outlines with empty ones. Returns false for any other font
    /// (including collections), which the caller reports as it did before.
    /// </summary>
    public static bool TryAddEmptyOutlines(byte[] data, out byte[] sfnt)
    {
        sfnt = data;
        if (data.Length < 12)
        {
            return false;
        }

        uint magic = Be.U32(data, 0);
        if (magic is not (0x00010000u or 0x74727565u or 0x4F54544Fu))
        {
            return false;
        }

        int count = Be.U16(data, 4);
        if (count == 0 || count > FontFile.MaxTablesPerFace || 12L + (16L * count) > data.Length)
        {
            return false;
        }

        var tables = new Dictionary<uint, ReadOnlyMemory<byte>>(count);
        for (int i = 0; i < count; i++)
        {
            int e = 12 + (16 * i);
            uint tag = Be.U32(data, e);
            uint offset = Be.U32(data, e + 8);
            uint length = Be.U32(data, e + 12);
            if (offset > data.Length || length > data.Length - offset || length > FontFile.MaxTableBytes)
            {
                return false;
            }

            tables.TryAdd(tag, new ReadOnlyMemory<byte>(data, (int)offset, (int)length));
        }

        bool pictures = (tables.ContainsKey(Be.Tag("CBDT")) && tables.ContainsKey(Be.Tag("CBLC"))) || tables.ContainsKey(Be.Tag("sbix")) || tables.ContainsKey(Be.Tag("SVG "));
        bool outlines = tables.ContainsKey(Be.Tag("glyf")) || tables.ContainsKey(Be.Tag("CFF ")) || tables.ContainsKey(Be.Tag("CFF2"));
        if (!pictures || outlines || !tables.TryGetValue(Be.Tag("head"), out ReadOnlyMemory<byte> head) || head.Length < 54 || !tables.TryGetValue(Be.Tag("maxp"), out ReadOnlyMemory<byte> maxp) || maxp.Length < 6)
        {
            return false;
        }

        int glyphs = Be.U16(maxp.Span, 4);
        byte[] newHead = head.ToArray();
        newHead[50] = 0;
        newHead[51] = 0;
        tables[Be.Tag("head")] = newHead;
        tables[Be.Tag("loca")] = new byte[2 * (glyphs + 1)];
        tables[Be.Tag("glyf")] = new byte[4];
        sfnt = FontFile.BuildSfnt(tables);
        return true;
    }
}

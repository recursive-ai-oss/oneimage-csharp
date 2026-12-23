#!/usr/bin/env python3
"""Writes the small AVIF files under tests/testdata/avif.

Needs Pillow (with AVIF support) and ffmpeg (with libaom). The AV1 picture data comes from those encoders;
the files with grids, clean apertures, rotations, mirrors and alternative brands are assembled here, because
the encoders do not write them.

    python3 tools/make-avif-testdata.py
"""
import io
import os
import struct
import subprocess
import tempfile

from PIL import Image, ImageCms, ImageDraw

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "tests", "testdata", "avif")


# ---- reading what the encoders wrote ----

def boxes(data, start=0, end=None):
    end = len(data) if end is None else end
    while start + 8 <= end:
        size, kind = struct.unpack(">I4s", data[start:start + 8])
        header = 8
        if size == 1:
            size, header = struct.unpack(">Q", data[start + 8:start + 16])[0], 16
        elif size == 0:
            size = end - start
        yield kind, start + header, start + size
        start += size


def child(data, path, start=0, end=None):
    for kind, s, e in boxes(data, start, end):
        if kind == path[0]:
            if len(path) == 1:
                return s, e
            return child(data, path[1:], s + (4 if kind == b"meta" else 0), e)
    raise KeyError(path)


def coded_items(data):
    """Returns [(payload, av1C body)] for the items of a still file, in item order."""
    s, e = child(data, [b"meta", b"iloc"])
    version = data[s]
    assert version == 0 and data[s + 4] == 0x44 and data[s + 5] == 0
    count = struct.unpack(">H", data[s + 6:s + 8])[0]
    pos = s + 8
    payloads = {}
    for _ in range(count):
        item, _, extents = struct.unpack(">HHH", data[pos:pos + 6])
        pos += 6
        assert extents == 1
        offset, length = struct.unpack(">II", data[pos:pos + 8])
        pos += 8
        payloads[item] = data[offset:offset + length]
    s, e = child(data, [b"meta", b"iprp", b"ipco"])
    configs = [data[a:b] for kind, a, b in boxes(data, s, e) if kind == b"av1C"]
    return [(payloads[i], configs[n]) for n, i in enumerate(sorted(payloads))]


# ---- writing boxes ----

def box(kind, *parts):
    body = b"".join(parts)
    return struct.pack(">I4s", len(body) + 8, kind) + body


def full(kind, version, flags, *parts):
    return box(kind, struct.pack(">I", (version << 24) | flags), *parts)


def ftyp(major, *compatible):
    return box(b"ftyp", major, struct.pack(">I", 0), *compatible)


def ispe(w, h):
    return full(b"ispe", 0, 0, struct.pack(">II", w, h))


def pixi(*depths):
    return full(b"pixi", 0, 0, bytes([len(depths), *depths]))


def av1c(body):
    return box(b"av1C", body)


def nclx():
    return box(b"colr", b"nclx", struct.pack(">HHHB", 1, 13, 6, 0x80))


def prof(icc):
    return box(b"colr", b"prof", icc)


def auxc_alpha():
    return full(b"auxC", 0, 0, b"urn:mpeg:mpegB:cicp:systems:auxiliary:alpha\0")


def irot(quarter_turns):
    return box(b"irot", bytes([quarter_turns]))


def imir(axis):
    return box(b"imir", bytes([axis]))


def clap(width, height, dx=0, dy=0, denominator=1):
    return box(b"clap", struct.pack(">IIIIiIiI", width, 1, height, 1, dx, denominator, dy, denominator))


class Item:
    def __init__(self, item_id, kind, data, props, hidden=False, in_idat=False):
        self.id, self.kind, self.data, self.props, self.hidden, self.in_idat = item_id, kind, data, props, hidden, in_idat


def mux(items, primary=1, refs=(), brands=(b"avif", b"avif", b"mif1", b"miaf")):
    """refs: (type, from_id, [to_ids]). Properties are (box, essential) or a bare box."""
    table, associations = [], []
    for item in items:
        indices = []
        for prop in item.props:
            body, essential = prop if isinstance(prop, tuple) else (prop, prop[4:8] in (b"av1C", b"irot", b"imir", b"clap"))
            if body not in table:
                table.append(body)
            indices.append((table.index(body) + 1) | (0x80 if essential else 0))
        associations.append(struct.pack(">HB", item.id, len(indices)) + bytes(indices))

    idat = b"".join(i.data for i in items if i.in_idat)
    head = ftyp(*brands)

    def meta(mdat_start):
        locations, in_mdat, in_idat = [], mdat_start, 0
        for item in items:
            if item.in_idat:
                locations.append(struct.pack(">HHHHII", item.id, 1, 0, 1, in_idat, len(item.data)))
                in_idat += len(item.data)
            else:
                locations.append(struct.pack(">HHHHII", item.id, 0, 0, 1, in_mdat, len(item.data)))
                in_mdat += len(item.data)
        entries = [full(b"infe", 2, 1 if i.hidden else 0, struct.pack(">HH4s", i.id, 0, i.kind), b"\0") for i in items]
        parts = [
            full(b"hdlr", 0, 0, struct.pack(">I4sIII", 0, b"pict", 0, 0, 0), b"\0"),
            full(b"pitm", 0, 0, struct.pack(">H", primary)),
            full(b"iloc", 1, 0, bytes([0x44, 0]), struct.pack(">H", len(items)), *locations),
            full(b"iinf", 0, 0, struct.pack(">H", len(items)), *entries),
        ]
        if refs:
            parts.append(full(b"iref", 0, 0, *[box(kind, struct.pack(">HH", source, len(to)), *[struct.pack(">H", t) for t in to])
                                              for kind, source, to in refs]))
        parts.append(box(b"iprp", box(b"ipco", *table), full(b"ipma", 0, 0, struct.pack(">I", len(associations)), *associations)))
        if idat:
            parts.append(box(b"idat", idat))
        return full(b"meta", 0, 0, *parts)

    mdat = b"".join(i.data for i in items if not i.in_idat)
    start = len(head) + len(meta(0)) + 8
    return head + meta(start) + box(b"mdat", mdat)


# ---- pictures ----

def picture(w, h, mode="RGB"):
    """An asymmetric picture, so a wrong rotation or mirror is visible."""
    im = Image.new("RGB", (w, h), (30, 60, 200))
    d = ImageDraw.Draw(im)
    d.rectangle([0, 0, w // 3, h // 4], fill=(230, 40, 40))
    d.rectangle([w // 2, h // 2, w - 1, h - 1], fill=(40, 200, 80))
    if mode == "RGBA":
        im = im.convert("RGBA")
        im.putalpha(Image.linear_gradient("L").resize((w, h)))
    elif mode != "RGB":
        im = im.convert(mode)
    return im


def pillow(im, **options):
    out = io.BytesIO()
    im.save(out, "AVIF", quality=60, speed=6, **options)
    return out.getvalue()


def ffmpeg(im, pix_fmt):
    with tempfile.TemporaryDirectory() as tmp:
        source, target = os.path.join(tmp, "in.png"), os.path.join(tmp, "out.avif")
        im.save(source)
        subprocess.run(["ffmpeg", "-v", "error", "-i", source, "-pix_fmt", pix_fmt, "-c:v", "libaom-av1",
                        "-crf", "30", "-still-picture", "1", "-frames:v", "1", target], check=True)
        with open(target, "rb") as f:
            return f.read()


def write(name, data):
    with open(os.path.join(OUT, name + ".avif"), "wb") as f:
        f.write(data)


def coded(w, h, mode="RGB", subsampling="4:2:0"):
    return coded_items(pillow(picture(w, h, mode), subsampling=subsampling))


def color_props(w, h, config, *extra):
    return [ispe(w, h), pixi(8, 8, 8), av1c(config), nclx(), *extra]


def alpha_props(w, h, config, *extra):
    return [ispe(w, h), pixi(8), av1c(config), auxc_alpha(), *extra]


def grid(name, rows, cols, tw, th, width, height, alpha=None, extra=()):
    """alpha: None, "grid" (an alpha grid beside the colour grid) or "tiles" (an alpha image on every tile)."""
    payload = struct.pack(">BBBBHH", 0, 0, rows - 1, cols - 1, width, height)
    n = rows * cols
    data, config = coded(tw, th)[0]
    tiles = [Item(2 + i, b"av01", data, color_props(tw, th, config), hidden=True) for i in range(n)]
    items = [Item(1, b"grid", payload, [ispe(width, height), pixi(8, 8, 8), nclx(), *extra], in_idat=True), *tiles]
    refs = [(b"dimg", 1, [t.id for t in tiles])]
    if alpha:
        _, (adata, aconfig) = coded(tw, th, "RGBA")
        atiles = [Item(2 + n + i, b"av01", adata, alpha_props(tw, th, aconfig), hidden=True) for i in range(n)]
        items += atiles
        if alpha == "grid":
            agrid = Item(2 + 2 * n, b"grid", payload, [ispe(width, height), pixi(8), auxc_alpha(), *extra], in_idat=False)
            items.append(agrid)
            refs += [(b"dimg", agrid.id, [t.id for t in atiles]), (b"auxl", agrid.id, [1])]
        else:
            refs += [(b"auxl", a.id, [t.id]) for a, t in zip(atiles, tiles)]
    write(name, mux(items, refs=refs))


def exif_item_file(name, orientation):
    """An orientation recorded only in an Exif item, without irot or imir."""
    data, config = coded(48, 32)[0]
    exif = Image.Exif()
    exif[0x112] = orientation
    blob = exif.tobytes()
    blob = blob[6:] if blob.startswith(b"Exif\0\0") else blob
    items = [Item(1, b"av01", data, color_props(48, 32, config)), Item(2, b"Exif", struct.pack(">I", 0) + blob, [])]
    write(name, mux(items, refs=[(b"cdsc", 2, [1])]))


def patch_sequence(data, extra):
    """Appends boxes to the sample entry of the first track and fixes the sizes and chunk offsets."""
    path = [b"moov", b"trak", b"mdia", b"minf", b"stbl", b"stsd"]
    out = bytearray(data)
    stsd_start, _ = child(data, path)
    entry = stsd_start + 8
    insert_at = entry + struct.unpack(">I", data[entry:entry + 4])[0]
    headers, start, end = [], 0, len(data)
    for kind in path:
        start, end = child(data, [kind], start, end)
        headers.append(start - 8)
    for header in [*headers, entry]:
        struct.pack_into(">I", out, header, struct.unpack(">I", out[header:header + 4])[0] + len(extra))
    out[insert_at:insert_at] = extra
    mdat_start, _ = child(bytes(data), [b"mdat"])
    pos = 0
    while True:
        pos = out.find(b"stco", pos + 1)
        if pos < 0:
            return bytes(out)
        count = struct.unpack(">I", out[pos + 8:pos + 12])[0]
        for i in range(count):
            at = pos + 12 + 4 * i
            offset = struct.unpack(">I", out[at:at + 4])[0]
            if offset >= mdat_start:
                struct.pack_into(">I", out, at, offset + len(extra))


def main():
    os.makedirs(OUT, exist_ok=True)
    for name, sub in (("still-420", "4:2:0"), ("still-422", "4:2:2"), ("still-444", "4:4:4"), ("still-400", "4:0:0")):
        write(name, pillow(picture(37, 23, "L" if sub == "4:0:0" else "RGB"), subsampling=sub))
    write("still-10bit", ffmpeg(picture(38, 24), "yuv420p10le"))
    write("still-12bit", ffmpeg(picture(38, 24), "yuv444p12le"))
    write("still-gray-10bit", ffmpeg(picture(38, 24, "L"), "gray10le"))
    write("alpha", pillow(picture(40, 26, "RGBA")))
    write("alpha-gray", pillow(picture(40, 26, "RGBA").convert("LA")))
    icc = ImageCms.ImageCmsProfile(ImageCms.createProfile("sRGB")).tobytes()
    write("icc", pillow(picture(32, 20), icc_profile=icc))
    exif = Image.Exif()
    exif[0x112] = 6
    write("exif-orientation-as-irot", pillow(picture(48, 32), exif=exif))

    frames = [picture(36, 22), picture(36, 22).rotate(180), picture(36, 22, "L").convert("RGB")]
    sequence = pillow(frames[0], save_all=True, append_images=frames[1:], duration=[100, 200, 300])
    write("sequence", sequence)
    write("sequence-rotated", patch_sequence(sequence, irot(1)))
    write("sequence-clap", patch_sequence(sequence, clap(20, 14)))
    write("sequence-alpha", pillow(picture(36, 22, "RGBA"), save_all=True,
                                   append_images=[picture(36, 22, "RGBA").rotate(180)], duration=100))

    data, config = coded(48, 32, subsampling="4:4:4")[0]

    def transformed(name, *props, **options):
        write(name, mux([Item(1, b"av01", data, color_props(48, 32, config, *props))], **options))

    transformed("irot90", irot(1))
    transformed("irot180", irot(2))
    transformed("irot270", irot(3))
    transformed("imir-vertical-axis", imir(1))
    transformed("imir-horizontal-axis", imir(0))
    transformed("irot90-imir", irot(1), imir(1))
    transformed("clap", clap(30, 20))
    transformed("clap-offset", clap(24, 16, dx=-12, dy=-8))
    transformed("clap-irot-imir", clap(30, 20), irot(1), imir(0))
    transformed("irot-then-clap", irot(1), clap(20, 30))
    transformed("mif1-major", brands=(b"mif1", b"mif1", b"miaf", b"avif"))
    transformed("miaf-major", brands=(b"miaf", b"mif1", b"avif"))
    grid("grid-2x2", 2, 2, 64, 64, 120, 100)
    grid("grid-1x3", 1, 3, 64, 64, 190, 64)
    grid("grid-rotated", 1, 2, 64, 64, 128, 64, extra=(irot(1),))
    grid("grid-clap", 2, 2, 64, 64, 128, 128, extra=(clap(100, 80),))
    grid("grid-alpha", 2, 1, 64, 64, 64, 128, alpha="grid")
    grid("grid-tile-alpha", 1, 2, 64, 64, 128, 64, alpha="tiles")
    exif_item_file("exif-orientation-only", 6)


if __name__ == "__main__":
    main()

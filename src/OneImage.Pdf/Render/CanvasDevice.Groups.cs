using OneImage.Drawing;
using OnePdf;
using DrawingPath = OneImage.Drawing.Path;

namespace OneImage.Pdf.Render;

internal sealed partial class CanvasDevice
{
    private enum FrameKind
    {
        /// <summary>A group painted straight onto its parent; nothing to composite at the end.</summary>
        Passthrough,
        Group,
        Mask,
    }

    private sealed class Frame(FrameKind kind, Canvas? layer, Canvas parent, double opacity, BlendMode blend, int maskId)
    {
        public FrameKind Kind { get; } = kind;

        public Canvas? Layer { get; set; } = layer;

        public Canvas Parent { get; } = parent;

        public double Opacity { get; } = opacity;

        public BlendMode Blend { get; } = blend;

        public int MaskId { get; } = maskId;

        public PdfSoftMaskInfo Info { get; init; }

        public ClipState SavedClip { get; init; } = ClipState.None;

        public int SavedClipCount { get; init; }

        public bool Knockout { get; init; }

        /// <summary>For a non-isolated group painted on a copy of its backdrop: what the group's own objects cover (their union alpha).</summary>
        public Canvas? Shape { get; set; }
    }

    private void CheckNesting()
    {
        // Layers, masks and pattern cells being drawn at once, across the whole chain of devices.
        if (_frames.Count + _depth >= Limits.MaxNesting)
        {
            throw new ImageLimitException($"Transparency groups, soft masks and patterns are nested deeper than {Limits.MaxNesting}.");
        }
    }

    public void BeginGroup(in PdfGroupInfo group, in PdfGraphicsState state)
    {
        CloseTextKnockout();
        BlendMode blend = ParseBlend(state.BlendMode);
        bool maskKnown = state.SoftMaskId != 0 && _masks.ContainsKey(state.SoftMaskId);
        if (!group.Isolated && !group.Knockout && state.FillAlpha >= 1 && blend == BlendMode.Normal && !maskKnown)
        {
            _frames.Add(new Frame(FrameKind.Passthrough, null, _target, 1, BlendMode.Normal, 0));
            return;
        }

        CheckNesting();
        var layer = new Canvas(_w, _h, PixelFormat.Rgba8);
        Canvas? shape = null;
        if (!group.Isolated && !group.Knockout)
        {
            // 11.4.5: a non-isolated group starts from its backdrop, so blend modes inside it see the page. The group's own coverage is
            // tracked apart, and at the end only that part of the result is composited, so the backdrop is not counted twice (11.4.8).
            // An opaque backdrop is assumed; a translucent one is approximated.
            CopyBackdrop(layer, _target);
            shape = new Canvas(_w, _h, PixelFormat.Rgba8);
        }

        _frames.Add(new Frame(FrameKind.Group, layer, _target, state.FillAlpha, blend, maskKnown ? state.SoftMaskId : 0) { Knockout = group.Knockout, Shape = shape });
        _target = layer;
    }

    private void CopyBackdrop(Canvas layer, Canvas source)
    {
        var brush = new ImageBrush(source.View(), null, 0, 0, null, tile: false, pooled: true);
        try
        {
            layer.Fill(brush, DrawingPath.Rectangle(0, 0, _w, _h), antialias: false, opacity: 1f, blend: BlendMode.Normal, composition: AlphaComposition.Src);
        }
        finally
        {
            brush.Release();
        }
    }

    /// <summary>The coverage canvas of the non-isolated group being painted directly into the current target, if any.</summary>
    private Canvas? ShapeShadow => _frames.Count > 0 && _frames[^1] is { Kind: FrameKind.Group, Shape: { } s } f && ReferenceEquals(f.Layer, _target) ? s : null;

    /// <summary>Opens a knockout layer composited with the state's blend mode and soft mask (not its opacity: objects carry their own).</summary>
    private void BeginKnockoutLayer(in PdfGraphicsState state)
    {
        BlendMode blend = ParseBlend(state.BlendMode);
        bool maskKnown = state.SoftMaskId != 0 && _masks.ContainsKey(state.SoftMaskId);
        CheckNesting();
        var layer = new Canvas(_w, _h, PixelFormat.Rgba8);
        _frames.Add(new Frame(FrameKind.Group, layer, _target, 1, blend, maskKnown ? state.SoftMaskId : 0) { Knockout = true });
        _target = layer;
    }

    /// <summary>True while painting directly into the layer of a knockout group, where each object replaces what is under it.</summary>
    private bool InKnockoutGroup => _frames.Count > 0 && _frames[^1] is { Kind: FrameKind.Group, Knockout: true } f && ReferenceEquals(f.Layer, _target);

    public void EndGroup()
    {
        CloseTextKnockout();
        int last = _frames.Count - 1;
        if (last < 0 || _frames[last].Kind == FrameKind.Mask)
        {
            return;
        }

        Frame f = _frames[last];
        _frames.RemoveAt(last);
        if (f.Kind == FrameKind.Passthrough)
        {
            return;
        }

        _target = f.Parent;
        Canvas layer = f.Layer!;
        f.Layer = null;
        CompositeLayer(layer, f.Opacity, f.Blend, f.MaskId, f.Shape);
    }

    /// <summary>Composites a finished layer onto the current target with an opacity, blend mode and (known) soft mask, and releases it.</summary>
    private void CompositeLayer(Canvas layer, double opacity, BlendMode blend, int maskId, Canvas? shape = null)
    {
        ImageBrush? brush = null;
        try
        {
            Image content = layer.View();
            if (shape is not null)
            {
                RemoveBackdrop(layer, shape, _target);
                content = layer.View();
                content = content.ApplyMask(shape.View(), MaskChannel.Alpha);
            }

            if (maskId != 0 && _masks.TryGetValue(maskId, out Canvas? mask))
            {
                content = content.ApplyMask(mask.View(), MaskChannel.Alpha);
            }

            brush = new ImageBrush(content, null, 0, 0, null, tile: false, pooled: true);
            _target.Fill(brush, DrawingPath.Rectangle(0, 0, _w, _h), antialias: false, opacity: (float)Math.Clamp(opacity, 0, 1), blend: blend, composition: AlphaComposition.SrcOver);
            ShapeShadow?.Fill(brush, DrawingPath.Rectangle(0, 0, _w, _h), antialias: false, opacity: (float)Math.Clamp(opacity, 0, 1), blend: BlendMode.Normal, composition: AlphaComposition.SrcOver);
        }
        finally
        {
            brush?.Release();
            shape?.Dispose();
            layer.Dispose();
        }
    }

    /// <summary>
    /// 11.4.8: a non-isolated group's layer was painted over a copy of its backdrop, so its colour is the group mixed with the backdrop.
    /// Takes the backdrop back out, <c>C = Cn + (Cn - C0) * (a0 / ag - a0)</c>, where <c>ag</c> is what the group's own objects cover
    /// (<paramref name="shape"/>), so that compositing the group's colour at <c>ag</c> over the backdrop does not mix the backdrop in a
    /// second time. Without it a group inside a group shows the backdrop through twice and comes out too faint. The layer ends up opaque
    /// where it was changed; the shape supplies the alpha.
    /// </summary>
    private void RemoveBackdrop(Canvas layer, Canvas shape, Canvas backdrop)
    {
        int count = _w * _h;
        Rgba32[] l = System.Buffers.ArrayPool<Rgba32>.Shared.Rent(count);
        Rgba32[] s = System.Buffers.ArrayPool<Rgba32>.Shared.Rent(count);
        Rgba32[] b = System.Buffers.ArrayPool<Rgba32>.Shared.Rent(count);
        try
        {
            var rect = new ImageRect(0, 0, _w, _h);
            layer.CopyTo<Rgba32>(l, rect);
            shape.CopyTo<Rgba32>(s, rect);
            backdrop.CopyTo<Rgba32>(b, rect);
            for (int i = 0; i < count; i++)
            {
                int ag = s[i].A;
                if (ag == 0)
                {
                    continue;
                }

                Rgba32 cn = l[i], c0 = b[i];
                double a0 = c0.A / 255.0, k = (a0 * 255.0 / ag) - a0;
                l[i] = new Rgba32(Unmix(cn.R, c0.R, k), Unmix(cn.G, c0.G, k), Unmix(cn.B, c0.B, k), 255);
            }

            layer.CopyFrom<Rgba32>(l, rect);
        }
        finally
        {
            System.Buffers.ArrayPool<Rgba32>.Shared.Return(l);
            System.Buffers.ArrayPool<Rgba32>.Shared.Return(s);
            System.Buffers.ArrayPool<Rgba32>.Shared.Return(b);
        }
    }

    private static byte Unmix(byte cn, byte c0, double k) => (byte)Math.Clamp((int)Math.Round(cn + ((cn - c0) * k)), 0, 255);

    // ---- soft masks ----

    public void BeginSoftMask(in PdfSoftMaskInfo mask, in PdfGraphicsState state)
    {
        CloseTextKnockout();
        CheckNesting();
        var layer = new Canvas(_w, _h, PixelFormat.Rgba8);
        if (mask.Luminosity)
        {
            Rgba32 bc = Backdrop(mask.Backdrop);
            layer.Clear(bc);
        }

        // The mask is defined independently of the clip that happens to be in force where the mask is selected.
        _frames.Add(new Frame(FrameKind.Mask, layer, _target, 1, BlendMode.Normal, 0) { Info = mask, SavedClip = _clip, SavedClipCount = _clips.Count });
        _clip = ClipState.None;
        _target = layer;
    }

    public void EndSoftMask()
    {
        CloseTextKnockout();
        int last = _frames.Count - 1;
        if (last < 0 || _frames[last].Kind != FrameKind.Mask)
        {
            return;
        }

        Frame f = _frames[last];
        _frames.RemoveAt(last);
        _target = f.Parent;
        _clip = f.SavedClip;
        while (_clips.Count > f.SavedClipCount)
        {
            _clips.RemoveAt(_clips.Count - 1);
        }

        Canvas layer = f.Layer!;
        f.Layer = null;
        try
        {
            Canvas mask = BuildMask(layer, f.Info);
            if (_masks.Remove(f.Info.Id, out Canvas? old))
            {
                old.Dispose();
            }

            _masks[f.Info.Id] = mask;
        }
        finally
        {
            layer.Dispose();
        }
    }

    private Canvas BuildMask(Canvas layer, in PdfSoftMaskInfo info)
    {
        var pixels = new Rgba32[_w * _h];
        layer.CopyTo<Rgba32>(pixels, new ImageRect(0, 0, _w, _h));
        // 11.6.5.2: the transfer function (/TR) maps each mask value; OnePDF hands it over as a 256-entry table.
        byte[]? transfer = info.TransferTable is { Length: 256 } table ? table : null;
        for (int i = 0; i < pixels.Length; i++)
        {
            Rgba32 p = pixels[i];
            int v = info.Luminosity ? PdfColors.Luma(p) : p.A;
            if (transfer is not null)
            {
                v = transfer[v];
            }

            pixels[i] = new Rgba32(255, 255, 255, (byte)v);
        }

        var mask = new Canvas(_w, _h, PixelFormat.Rgba8);
        mask.CopyFrom<Rgba32>(pixels, new ImageRect(0, 0, _w, _h));
        return mask;
    }

    private static Rgba32 Backdrop(PdfArray? bc)
    {
        if (bc is null || bc.Count == 0)
        {
            return new Rgba32(0, 0, 0, 255);
        }

        Span<double> c = stackalloc double[4];
        int n = Math.Min(bc.Count, 4);
        for (int i = 0; i < n; i++)
        {
            c[i] = bc.GetDouble(i);
        }

        PdfColorSpace space = n switch { 1 => PdfColorSpace.Gray, 3 => PdfColorSpace.Rgb, 4 => PdfColorSpace.Cmyk, _ => PdfColorSpace.Gray };
        return PdfColors.ToRgba(space, c[..space.ComponentCount]);
    }
}

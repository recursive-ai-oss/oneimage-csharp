namespace OneImage;

public sealed partial class Image
{
    /// <summary>
    /// Assembles an image from frames (lazy: nothing is decoded or computed until the result is read or saved). The frames may come from
    /// different images and may differ in size and pixel format; each keeps its own <see cref="ImageFrame.Delay"/>, and
    /// <see cref="ImageFrame.Index"/> of the new frames is their position in <paramref name="frames"/>.
    /// The result carries no metadata (no ICC profile, EXIF, XMP or IPTC) and no <see cref="SourceFormat"/>, because the frames can
    /// come from sources with different profiles; frames are saved as untagged pixels. Use <see cref="SelectFrames(IEnumerable{int})"/> or
    /// <see cref="RemoveFrame"/> on a loaded image to keep its metadata.
    /// Saving: a multi-page TIFF stores every frame as its own page with its own size and format; GIF places frames of different sizes
    /// on a canvas as large as the largest; WebP animation needs equal sizes, and saving fails with <see cref="ImageOperationException"/>
    /// otherwise; formats whose encoder cannot hold several frames (JPEG, BMP, ...) write frame 0 only.
    /// </summary>
    /// <param name="frames">At least one frame, in display order. A frame may appear more than once.</param>
    /// <param name="loopCount">Animation loop count; 0 (the default) means forever. Ignored by TIFF.</param>
    /// <returns>The assembled image.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="frames"/> or one of its elements is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="frames"/> is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="loopCount"/> is negative.</exception>
    /// <exception cref="ImageLimitException">There are more frames than <see cref="ImageLimits.MaxFrames"/> allows by default.</exception>
    public static Image FromFrames(IEnumerable<ImageFrame> frames, int loopCount = 0)
    {
        ArgumentNullException.ThrowIfNull(frames);
        var nodes = new List<Node>();
        var delays = new List<TimeSpan>();
        foreach (ImageFrame f in frames)
        {
            ArgumentNullException.ThrowIfNull(f, nameof(frames));
            nodes.Add(f.Node);
            delays.Add(f.Delay);
        }

        return Assemble(nodes, delays, loopCount);
    }

    /// <summary>
    /// Assembles an image from the frames of several images, in order (lazy). A single-frame image contributes its one frame; an
    /// image with several frames contributes all of them. Delays are kept as they are (zero for stills); sizes and pixel formats may
    /// differ. Metadata, saving behavior and errors are as for <see cref="FromFrames(IEnumerable{ImageFrame}, int)"/>.
    /// </summary>
    /// <param name="images">At least one image.</param>
    /// <param name="loopCount">Animation loop count; 0 (the default) means forever. Ignored by TIFF.</param>
    /// <returns>The assembled image.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="images"/> or one of its elements is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="images"/> is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="loopCount"/> is negative.</exception>
    /// <exception cref="ImageLimitException">There are more frames than <see cref="ImageLimits.MaxFrames"/> allows by default.</exception>
    public static Image FromFrames(IEnumerable<Image> images, int loopCount = 0)
    {
        ArgumentNullException.ThrowIfNull(images);
        var nodes = new List<Node>();
        var delays = new List<TimeSpan>();
        foreach (Image image in images)
        {
            ArgumentNullException.ThrowIfNull(image, nameof(images));
            foreach (ImageFrame f in image._frames)
            {
                nodes.Add(f.Node);
                delays.Add(f.Delay);
            }
        }

        return Assemble(nodes, delays, loopCount);
    }

    /// <summary>
    /// Returns the image without one frame (lazy). Metadata, <see cref="LoopCount"/> and the other frames' delays are kept, and the
    /// remaining frames are renumbered.
    /// </summary>
    /// <param name="index">Zero-based index of the frame to remove.</param>
    /// <returns>An image with <see cref="FrameCount"/> - 1 frames.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/> is outside <c>0..FrameCount-1</c>.</exception>
    /// <exception cref="ImageOperationException">The image has only one frame, and an image cannot be empty.</exception>
    public Image RemoveFrame(int index)
    {
        if ((uint)index >= (uint)_frames.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(index), $"Frame index {index} is outside 0..{_frames.Length - 1}.");
        }

        if (_frames.Length == 1)
        {
            throw new ImageOperationException("The only frame of an image cannot be removed.");
        }

        var keep = new int[_frames.Length - 1];
        for (int i = 0, j = 0; i < _frames.Length; i++)
        {
            if (i != index)
            {
                keep[j++] = i;
            }
        }

        return SelectFrames(keep);
    }

    /// <summary>
    /// Returns an image of the chosen frames, in the order given (lazy). An index may repeat, and indices may be in any order, so this
    /// also reorders and duplicates frames. Metadata, <see cref="LoopCount"/> and each frame's delay are kept; frames are renumbered.
    /// </summary>
    /// <param name="indices">Zero-based frame indices; at least one.</param>
    /// <returns>An image with one frame per index.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="indices"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="indices"/> is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An index is outside <c>0..FrameCount-1</c>.</exception>
    public Image SelectFrames(IEnumerable<int> indices)
    {
        ArgumentNullException.ThrowIfNull(indices);
        var nodes = new List<Node>();
        var delays = new List<TimeSpan>();
        foreach (int i in indices)
        {
            if ((uint)i >= (uint)_frames.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(indices), $"Frame index {i} is outside 0..{_frames.Length - 1}.");
            }

            nodes.Add(_frames[i].Node);
            delays.Add(_frames[i].Delay);
        }

        if (nodes.Count == 0)
        {
            throw new ArgumentException("At least one frame must be selected.", nameof(indices));
        }

        return new Image([.. nodes], [.. delays], LoopCount, Metadata, SourceFormat);
    }

    /// <summary>Returns an image of the chosen frames; see <see cref="SelectFrames(IEnumerable{int})"/>.</summary>
    /// <param name="indices">Zero-based frame indices; at least one.</param>
    /// <returns>An image with one frame per index.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="indices"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="indices"/> is empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An index is outside <c>0..FrameCount-1</c>.</exception>
    public Image SelectFrames(params int[] indices) => SelectFrames((IEnumerable<int>)indices);

    private static Image Assemble(List<Node> nodes, List<TimeSpan> delays, int loopCount)
    {
        if (loopCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(loopCount), "The loop count cannot be negative.");
        }

        if (nodes.Count == 0)
        {
            throw new ArgumentException("At least one frame is required.");
        }

        int max = ImageLimits.Default.MaxFrames;
        if (nodes.Count > max)
        {
            throw new ImageLimitException($"The image would have {nodes.Count} frames; the limit is {max}.");
        }

        return new Image([.. nodes], [.. delays], loopCount, ImageMetadata.Empty, null);
    }
}

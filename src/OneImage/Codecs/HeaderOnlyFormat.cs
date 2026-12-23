namespace OneImage;

/// <summary>A format whose headers are understood but whose pictures cannot be decoded: it serves <c>Identify</c>, and loading for pixels fails.</summary>
internal interface IHeaderOnlyFormat : IImageFormat
{
    /// <summary>Gets the message of the <see cref="ImageFormatException"/> a load throws.</summary>
    string CannotDecodeMessage { get; }

    /// <summary>Parses headers only, under the same rules as <see cref="IImageDecoder.ReadInfo"/>.</summary>
    ImageInfo ReadInfo(Stream source, ImageLimits limits);
}

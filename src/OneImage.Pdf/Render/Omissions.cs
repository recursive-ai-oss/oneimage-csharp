using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using OnePdf;

namespace OneImage.Pdf.Render;

/// <summary>
/// Why this package's decoders last refused an image on this thread. The decoder contract only allows "no result", and a decode runs
/// synchronously on the thread that asked for it, so the reason travels beside the call.
/// </summary>
internal static class DecoderFailure
{
    [ThreadStatic]
    private static string? s_message;

    [ThreadStatic]
    private static bool s_overLimit;

    public static string? Message => s_message;

    public static bool OverLimit => s_overLimit;

    public static void Clear()
    {
        s_message = null;
        s_overLimit = false;
    }

    public static void Note(string message, bool overLimit = false)
    {
        s_message = message;
        s_overLimit = overLimit;
    }

    public static void Note(ImageException ex) => Note(ex.Message, ex is ImageLimitException);
}

/// <summary>Recording and reporting of the images a page leaves out. Nothing here runs unless the options ask for it.</summary>
internal sealed partial class PageRender
{
    private const int MaxRecordedPerPage = 4096;

    // Inline images have no object number, so their diagnostics can only be told apart by when they appear: one decode at a time per document.
    private static readonly ConditionalWeakTable<PdfDocument, object> s_inlineGates = new();

    // Outlives this object: a page that is dropped and drawn again does not report the same image twice.
    private readonly HashSet<(int Number, int Generation, string? Inline)> _recorded;

    private bool Tracking => _options.OmittedContent is not null || _options.ThrowOnOmittedContent;

    /// <summary>An image that is not drawn or is drawn incompletely, before it is tied to the page.</summary>
    private sealed record Omission(PdfOmittedReason Reason, string Filter, string Message);

    private static (int Number, int Generation, string? Inline) Identity(in PdfImage image)
    {
        if (!image.IsInline)
        {
            return image.Stream?.Reference is { } r ? (r.Number, r.Generation, null) : (0, 0, string.Empty);
        }

        (int w, int h) = DeclaredSize(image);
        return (0, 0, $"{w}x{h} {FilterName(image)} {Convert.ToHexString(SHA256.HashData(image.InlineData.Span))}");
    }

    private static (int Width, int Height) DeclaredSize(in PdfImage image)
    {
        PdfDictionary d = image.Dictionary;
        long w = d.GetInt("Width", d.GetInt("W", 0));
        long h = d.GetInt("Height", d.GetInt("H", 0));
        return ((int)Math.Clamp(w, 0, int.MaxValue), (int)Math.Clamp(h, 0, int.MaxValue));
    }

    /// <summary>The last filter of the image under its full name, or empty.</summary>
    private static string FilterName(in PdfImage image)
    {
        // In an XObject dictionary /F names an external file, not a filter.
        PdfObject? filter = image.Dictionary.Get("Filter") ?? (image.IsInline ? image.Dictionary.Get("F") : null);
        string? name = filter switch
        {
            PdfName n => n.Value,
            PdfArray { Count: > 0 } a => a.GetName(a.Count - 1),
            _ => null,
        };
        return name switch
        {
            null => string.Empty,
            "Fl" => "FlateDecode",
            "AHx" => "ASCIIHexDecode",
            "A85" => "ASCII85Decode",
            "LZW" => "LZWDecode",
            "RL" => "RunLengthDecode",
            "CCF" => "CCITTFaxDecode",
            "DCT" => "DCTDecode",
            _ => name,
        };
    }

    /// <summary>Records the image once for this page, then throws if the options say so and the image is not drawn.</summary>
    private void Report(in PdfImage image, Omission omission)
    {
        if (!Tracking)
        {
            return;
        }

        (int width, int height) = DeclaredSize(image);
        int number = image.Stream?.Reference?.Number ?? 0;
        if (_options.OmittedContent is { } log)
        {
            var identity = Identity(image);
            lock (_recorded)
            {
                if (_recorded.Count < MaxRecordedPerPage && _recorded.Add(identity))
                {
                    log.Add(new PdfOmittedContent(_pageIndex, omission.Reason, omission.Filter, width, height, number, omission.Message));
                }
            }
        }

        if (!_options.ThrowOnOmittedContent || omission.Reason == PdfOmittedReason.PartiallyDecoded)
        {
            return;
        }

        string where = number > 0 ? $"object {number}" : "inline";
        string filter = omission.Filter.Length > 0 ? omission.Filter : "unfiltered";
        string message = $"Page index {_pageIndex}: a {filter} image of {width}x{height} pixels ({where}) was left out ({omission.Reason}). {omission.Message}";
        throw omission.Reason == PdfOmittedReason.OverImageLimit ? new ImageLimitException(message) : new ImageFormatException(message);
    }

    /// <summary>Why a decode gave nothing that can be drawn.</summary>
    private Omission Undecoded(in PdfImage image, PdfImageData? data)
    {
        string filter = data?.EncodedFilter ?? FilterName(image);
        if (data is null)
        {
            return new Omission(PdfOmittedReason.Damaged, filter, "The image dictionary is not usable.");
        }

        if (data.EncodedFilter is { } codec
            && (codec is not ("DCTDecode" or "JPXDecode" or "JBIG2Decode") || !_decodeOptions.Decoders.TryGet(codec, out _)))
        {
            return new Omission(PdfOmittedReason.NoDecoder, filter, $"No decoder is available for the {codec} filter.");
        }

        return new Omission(
            DecoderFailure.OverLimit ? PdfOmittedReason.OverImageLimit : PdfOmittedReason.Damaged,
            filter,
            DecoderFailure.Message ?? "The image data could not be decoded.");
    }

    /// <summary>
    /// Decodes like <see cref="Decode"/> and, when a log is set, looks in the reader's diagnostics for signs that the samples are incomplete.
    /// A stream's damage is recorded once, when it is first read, so an XObject's diagnostics are searched by object number.
    /// </summary>
    private PdfImageData? DecodeAndCheck(in PdfImage image, long pixels, ReadBudget budget, out Omission? failure, out string? damage, CancellationToken ct)
    {
        damage = null;
        if (_options.OmittedContent is null)
        {
            return Decode(image, pixels, budget, out failure, ct);
        }

        if (image.IsInline)
        {
            lock (s_inlineGates.GetValue(Document, static _ => new object()))
            {
                int before = Document.Diagnostics.Count;
                PdfImageData? inline = Decode(image, pixels, budget, out failure, ct);
                damage = FindDamage(before, -1, -1, -1, DeclaredSize(image).Height);
                return inline;
            }
        }

        PdfImageData? data = Decode(image, pixels, budget, out failure, ct);
        if (data is { IsDecoded: true } && image.Stream?.Reference is { } r)
        {
            var soft = image.Dictionary.Get("SMask") as PdfStream;
            var mask = image.Dictionary.Get("Mask") as PdfStream;
            damage = FindDamage(0, r.Number, soft?.Reference?.Number ?? r.Number, mask?.Reference?.Number ?? r.Number, DeclaredSize(image).Height);
        }

        return data;
    }

    private string? FindDamage(int from, int first, int second, int third, int height)
    {
        IReadOnlyList<PdfDiagnostic> all = Document.Diagnostics;
        for (int i = from; i < all.Count; i++)
        {
            PdfDiagnostic d = all[i];
            if ((d.ObjectNumber == first || d.ObjectNumber == second || d.ObjectNumber == third) && MeansLoss(d.Message, d.ObjectNumber == first ? height : int.MaxValue))
            {
                return d.Message;
            }
        }

        return null;
    }

    // The reader has no structured code for these. Repairs that lose nothing (checksum, end marker, trailing bytes) are deliberately absent.
    private static readonly string[] s_lossMessages =
    [
        "Flate: stream is truncated",
        "CCITT data ends inside a row",
        "CCITT data had damaged rows",
        "CCITT data holds ",
        "CCITTFaxDecode /Columns",
        "RunLength: literal run is cut short",
        "RunLength: repeat run has no byte",
        "ASCIIHex: characters that are not",
        "ASCII85: invalid characters",
        "Predictor: ",
        "Image data holds ",
        "could not be decrypted cleanly",
        "A soft mask could not be decoded",
        "An explicit /Mask is not a decodable",
    ];

    private const string Group4Stop = "CCITT Group 4 data is invalid in row ";

    private static bool MeansLoss(string message, int height)
    {
        // Without /Rows the decoder reads on past the last row of the image, and what follows the data of many scans is not a valid row.
        // Stopping there loses nothing; stopping at or before the last row does.
        int at = message.IndexOf(Group4Stop, StringComparison.Ordinal);
        if (at >= 0)
        {
            ReadOnlySpan<char> rest = message.AsSpan(at + Group4Stop.Length);
            int digits = rest.IndexOfAnyExceptInRange('0', '9');
            if (digits <= 0 || !int.TryParse(rest[..digits], NumberStyles.None, CultureInfo.InvariantCulture, out int row) || row <= height)
            {
                return true;
            }
        }

        foreach (string s in s_lossMessages)
        {
            if (message.Contains(s, StringComparison.Ordinal))
            {
                return true;
            }
        }

        // Invalid Flate or LZW data reads "<filter>: <what> (after N bytes)".
        return (message.Contains("Flate: ", StringComparison.Ordinal) || message.Contains("LZW: ", StringComparison.Ordinal))
            && message.Contains(" (after ", StringComparison.Ordinal);
    }
}

using OnePdf;

namespace OneImage.Pdf.Render;

/// <summary>Refuses pages whose streams name an absurdly long filter chain, before OnePDF starts decoding them.</summary>
internal static class FilterChains
{
    // Bounds the walk itself: a hostile resource graph cannot make the check cost more than this many streams.
    private const int MaxStreamsVisited = 1 << 16;

    public static void Check(PdfPage page, int maxChain)
    {
        var seen = new HashSet<PdfStream>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<PdfDictionary>();
        pending.Push(page.Resources);
        foreach (PdfStream content in page.ContentStreams)
        {
            Visit(content, maxChain, seen);
        }

        var resourceSeen = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        while (pending.Count > 0)
        {
            PdfDictionary resources = pending.Pop();
            if (!resourceSeen.Add(resources))
            {
                continue;
            }

            PdfDictionary? xobjects = resources.GetDictionary("XObject");
            if (xobjects is null)
            {
                continue;
            }

            foreach (string key in xobjects.Keys)
            {
                if (xobjects.GetStream(key) is not { } stream)
                {
                    continue;
                }

                if (Visit(stream, maxChain, seen) && stream.Dictionary.GetDictionary("Resources") is { } inner)
                {
                    pending.Push(inner);
                }
            }
        }
    }

    // True when the stream was not seen before.
    private static bool Visit(PdfStream stream, int maxChain, HashSet<PdfStream> seen)
    {
        if (!seen.Add(stream))
        {
            return false;
        }

        if (seen.Count > MaxStreamsVisited)
        {
            throw new ImageLimitException("The page references too many streams to check.");
        }

        int n = stream.FilterNames.Count;
        if (n > maxChain)
        {
            throw new ImageLimitException($"A stream names {n} filters, more than the {maxChain} allowed by PdfRenderLimits.MaxFilterChain.");
        }

        return true;
    }
}

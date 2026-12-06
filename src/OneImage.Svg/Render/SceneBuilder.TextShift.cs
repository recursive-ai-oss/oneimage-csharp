using OneImage.Svg.Dom;
using OneImage.Text;

namespace OneImage.Svg.Render;

// baseline-shift against the line box (CSS Inline 3): top, bottom and center, and the base of percentage shifts.
internal sealed partial class SceneBuilder
{
    // A percentage shift is of the element's line-height (CSS Inline 3). With line-height normal it stays the parent's font size,
    // which is what SVG 1.1 renderers do.
    private static double PercentShiftBase(TSpan span, TSpan parent)
    {
        double lh = span.Ts.LineHeightPx(span.St.FontSize);
        return double.IsNaN(lh) ? parent.St.FontSize : lh;
    }

    // The inline box of a span relative to its baseline (up is negative): the font's ascent and descent, grown by half-leading on
    // each side when line-height is not normal.
    private static bool InlineBox(TSpan s, out double top, out double bottom)
    {
        top = bottom = 0;
        if (s.Primary is not { } font)
        {
            return false;
        }

        FontMetrics fm = font.Metrics;
        double k = (double)font.Size / fm.UnitsPerEm;
        double asc = fm.Ascender * k;
        double desc = Math.Abs(fm.Descender) * k;
        double lh = s.Ts.LineHeightPx(s.St.FontSize);
        double half = double.IsNaN(lh) ? 0 : (lh - (asc + desc)) / 2;
        top = -(asc + half);
        bottom = desc + half;
        return true;
    }

    private static bool IsLineRelative(ShiftKind k) => k is ShiftKind.Top or ShiftKind.Bottom or ShiftKind.Center;

    // Spans with baseline-shift top, bottom or center are placed once every other box is known. The line box is the union of the
    // inline boxes of all spans that hold characters (a keyword span counts at its unshifted position). A text element is one line:
    // SVG 1.1 text does not wrap. Shifts accumulate down the tree: a child follows its parent's final position, and a keyword on a
    // child is line-relative, so it replaces what its ancestors contributed. Vertical text is not handled: its keywords act as baseline.
    private static void ResolveLineShifts(TextModel m)
    {
        bool any = false;
        foreach (TSpan s in m.Spans)
        {
            if (IsLineRelative(s.Ts.Shift))
            {
                any = true;
                break;
            }
        }

        if (!any || m.Spans[0].Ts.Vertical)
        {
            return;
        }

        double lineTop = double.PositiveInfinity, lineBottom = double.NegativeInfinity;
        for (int i = 0; i < m.Spans.Count; i++)
        {
            TSpan s = m.Spans[i];
            if ((i == 0 || s.End > s.Start) && InlineBox(s, out double t, out double b))
            {
                lineTop = Math.Min(lineTop, s.ShiftDown + t);
                lineBottom = Math.Max(lineBottom, s.ShiftDown + b);
            }
        }

        if (double.IsInfinity(lineTop))
        {
            return;
        }

        // How far each span moved from where the collection put it, so children follow.
        var moved = new double[m.Spans.Count];
        for (int i = 0; i < m.Spans.Count; i++)
        {
            TSpan s = m.Spans[i];
            double inherited = s.Parent is { } p ? moved[p.Id] : 0;
            double before = s.ShiftDown;
            s.ShiftDown += inherited;
            moved[i] = inherited;
            if (i == 0 || !IsLineRelative(s.Ts.Shift) || !InlineBox(s, out double t, out double b))
            {
                continue;
            }

            double target = s.Ts.Shift switch
            {
                ShiftKind.Top => lineTop - t,
                ShiftKind.Bottom => lineBottom - b,
                _ => ((lineTop + lineBottom) / 2) - ((t + b) / 2),
            };
            s.ShiftDown = target;
            moved[i] = target - before;
        }
    }
}

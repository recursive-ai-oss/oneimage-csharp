using System.Runtime.CompilerServices;
using System.Globalization;

namespace OneImage.Svg.Dom;

internal enum TextAnchor
{
    Start,
    Middle,
    End,
}

/// <summary>The baselines <c>dominant-baseline</c> and <c>alignment-baseline</c> can name.</summary>
internal enum BaselineKind
{
    Auto,
    Alphabetic,
    Hanging,
    Ideographic,
    Mathematical,
    Central,
    Middle,
    TextBefore,
    TextAfter,
}

internal enum ShiftKind
{
    None,
    Sub,
    Super,
    Length,

    /// <summary>CSS Inline 3 <c>top</c>, <c>bottom</c> and <c>center</c>: aligned to the line box once the whole text is placed.</summary>
    Top,
    Bottom,
    Center,
}

/// <summary>The text-specific computed values of one element (the ones <see cref="SvgStyle"/> does not carry).</summary>
internal sealed class TextStyle
{
    public static readonly TextStyle Initial = new();

    // Inherited.
    public string[] Families = ["serif"];
    public int Weight = 400;
    public bool Italic;

    /// <summary>Set by <c>font-style: oblique</c>; <see cref="SlantAngle"/> is then its angle in degrees.</summary>
    public bool Oblique;
    public double SlantAngle;

    /// <summary><c>font-stretch</c> as a percentage of normal (50 to 200).</summary>
    public double Stretch = 100;

    /// <summary><c>font-optical-sizing</c>: whether an <c>opsz</c> axis follows the font size.</summary>
    public bool OpticalSizing = true;

    /// <summary><c>font-variation-settings</c>: axis tag and value pairs in the order written; null for <c>normal</c>.</summary>
    public (string Tag, float Value)[]? Variations;
    public bool SmallCaps;
    public TextAnchor Anchor;
    public double LetterSpacing;
    public double WordSpacing;
    public bool Rtl;
    public bool Vertical;

    /// <summary><c>line-height</c>: NaN for <c>normal</c>; otherwise a factor of the font size when <see cref="LineHeightIsFactor"/>, else pixels.</summary>
    public double LineHeight = double.NaN;
    public bool LineHeightIsFactor;
    public BaselineKind Dominant;
    public bool Kerning = true;
    public bool PreserveSpace;
    public bool OptimizeSpeed;

    // Not inherited.
    public bool Underline;
    public bool Overline;
    public bool LineThrough;
    public BaselineKind Alignment;
    public ShiftKind Shift;
    public Length ShiftLength;
    public bool BidiEmbed;
    public bool BidiOverride;

    /// <summary>The used <c>line-height</c> in pixels for text of <paramref name="fontSize"/>, NaN for <c>normal</c>.</summary>
    public double LineHeightPx(double fontSize) => LineHeightIsFactor ? LineHeight * fontSize : LineHeight;

    public bool HasDecoration => Underline || Overline || LineThrough;

    /// <summary>
    /// Computes an element's text style from its declared properties and its parent's computed one. An invalid declaration is ignored,
    /// as if it had not been written.
    /// </summary>
    public static TextStyle Compute(SvgElement e, TextStyle parent, in SvgStyle st, double percentBase = 100)
    {
        var t = (TextStyle)parent.MemberwiseClone();
        t.Underline = t.Overline = t.LineThrough = false;
        t.Alignment = BaselineKind.Auto;
        t.Shift = ShiftKind.None;
        t.BidiEmbed = t.BidiOverride = false;

        if (e.Attrs.TryGetValue("xml:space", out string? space))
        {
            if (space == "preserve")
            {
                t.PreserveSpace = true;
            }
            else if (space == "default")
            {
                t.PreserveSpace = false;
            }
        }

        foreach ((string name, string raw) in e.Props)
        {
            string value = raw.Trim();
            bool inherit = value == "inherit";
            bool initial = value == "initial";
            switch (name)
            {
                case "font-family":
                    if (initial)
                    {
                        t.Families = Initial.Families;
                    }
                    else if (!inherit && ParseFamilies(value) is { Length: > 0 } fams)
                    {
                        t.Families = fams;
                    }

                    break;
                case "font-weight":
                    if (initial)
                    {
                        t.Weight = 400;
                    }
                    else if (!inherit && ParseWeight(value, parent.Weight) is { } w)
                    {
                        t.Weight = w;
                    }

                    break;
                case "font-style":
                    if (initial || value == "normal")
                    {
                        t.Italic = false;
                        t.Oblique = false;
                    }
                    else if (value == "italic")
                    {
                        t.Italic = true;
                        t.Oblique = false;
                    }
                    else if (value == "oblique" || value.StartsWith("oblique ", StringComparison.Ordinal))
                    {
                        t.Italic = true;
                        t.Oblique = true;
                        t.SlantAngle = value.Length > 8 && ParseAngle(value[8..].Trim()) is { } angle ? angle : 14;
                    }

                    break;
                case "font-stretch":
                    if (initial)
                    {
                        t.Stretch = 100;
                    }
                    else if (!inherit && ParseStretch(value, parent.Stretch) is { } stretch)
                    {
                        t.Stretch = stretch;
                    }

                    break;
                case "font-optical-sizing":
                    if (value == "none")
                    {
                        t.OpticalSizing = false;
                    }
                    else if (value == "auto" || initial)
                    {
                        t.OpticalSizing = true;
                    }

                    break;
                case "font-variation-settings":
                    if (initial || value == "normal")
                    {
                        t.Variations = null;
                    }
                    else if (!inherit && ParseVariations(value) is { } settings)
                    {
                        t.Variations = settings;
                    }

                    break;
                case "font-variant" or "font-variant-caps":
                    if (value == "small-caps")
                    {
                        t.SmallCaps = true;
                    }
                    else if (value == "normal" || initial)
                    {
                        t.SmallCaps = false;
                    }

                    break;
                case "font-kerning":
                    if (value == "none")
                    {
                        t.Kerning = false;
                    }
                    else if (value is "normal" or "auto" || initial)
                    {
                        t.Kerning = true;
                    }

                    break;
                case "kerning":
                    // The SVG 1.1 property: a zero length turns kerning off, `auto` leaves it on.
                    if (value is "auto" || initial)
                    {
                        t.Kerning = true;
                    }
                    else if (Length.TryParse(value, out Length kl) && kl.Value == 0)
                    {
                        t.Kerning = false;
                    }

                    break;
                case "text-rendering":
                    // Only the text element decides how its glyphs are drawn; a tspan's own value is not used.
                    if (e.Name != "text")
                    {
                        break;
                    }

                    if (value is "optimizeSpeed")
                    {
                        t.OptimizeSpeed = true;
                    }
                    else if (value is "optimizeLegibility" or "geometricPrecision" or "auto" || initial)
                    {
                        t.OptimizeSpeed = false;
                    }

                    break;
                case "text-anchor":
                    if (value is "start" or "middle" or "end")
                    {
                        t.Anchor = value == "start" ? TextAnchor.Start : value == "middle" ? TextAnchor.Middle : TextAnchor.End;
                    }
                    else if (initial)
                    {
                        t.Anchor = TextAnchor.Start;
                    }

                    break;
                case "letter-spacing":
                    if (value == "normal" || initial)
                    {
                        t.LetterSpacing = 0;
                    }
                    else if (!inherit && SpacingPx(value, st, percentBase) is { } ls)
                    {
                        t.LetterSpacing = ls;
                    }

                    break;
                case "word-spacing":
                    if (value == "normal" || initial)
                    {
                        t.WordSpacing = 0;
                    }
                    else if (!inherit && SpacingPx(value, st, percentBase) is { } ws)
                    {
                        t.WordSpacing = ws;
                    }

                    break;
                case "direction":
                    if (value is "ltr" or "rtl")
                    {
                        t.Rtl = value == "rtl";
                    }
                    else if (initial)
                    {
                        t.Rtl = false;
                    }

                    break;
                case "unicode-bidi":
                    t.BidiEmbed = value is "embed" or "isolate";
                    t.BidiOverride = value is "bidi-override" or "isolate-override";
                    break;
                case "writing-mode":
                    if (value is "tb" or "tb-rl" or "vertical-rl" or "vertical-lr" or "sideways-rl" or "sideways-lr")
                    {
                        t.Vertical = true;
                    }
                    else if (value is "lr" or "lr-tb" or "rl" or "rl-tb" or "horizontal-tb" || initial)
                    {
                        // The old right-to-left horizontal modes do not turn the text around (direction does).
                        t.Vertical = false;
                    }

                    break;
                case "dominant-baseline":
                    if (Baseline(value) is { } db)
                    {
                        t.Dominant = db;
                    }
                    else if (initial)
                    {
                        t.Dominant = BaselineKind.Auto;
                    }

                    break;
                case "alignment-baseline":
                    if (inherit)
                    {
                        t.Alignment = parent.Alignment;
                    }
                    else if (value == "baseline")
                    {
                        // The element's own dominant baseline, which is what an unset alignment-baseline uses.
                        t.Alignment = BaselineKind.Auto;
                    }
                    else if (Baseline(value) is { } ab)
                    {
                        t.Alignment = ab;
                    }

                    break;
                case "line-height":
                    ParseLineHeight(value, inherit, st, t);
                    break;
                case "baseline-shift":
                    if (inherit)
                    {
                        t.Shift = parent.Shift;
                        t.ShiftLength = parent.ShiftLength;
                    }
                    else
                    {
                        ParseShift(value, t);
                    }

                    break;
                case "text-decoration" or "text-decoration-line":
                    foreach (string part in value.Split([' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        switch (part)
                        {
                            case "underline":
                                t.Underline = true;
                                break;
                            case "overline":
                                t.Overline = true;
                                break;
                            case "line-through":
                                t.LineThrough = true;
                                break;
                        }
                    }

                    break;
                case "white-space":
                    if (value is "pre" or "pre-wrap" or "break-spaces")
                    {
                        t.PreserveSpace = true;
                    }
                    else if (value is "normal" or "nowrap" or "pre-line")
                    {
                        t.PreserveSpace = false;
                    }

                    break;
            }
        }

        return t;
    }

    private static double? SpacingPx(string value, in SvgStyle st, double percentBase)
    {
        if (!Length.TryParse(value, out Length l))
        {
            return null;
        }

        return l.Unit switch
        {
            LengthUnit.Px => l.Value,
            LengthUnit.Em => l.Value * st.FontSize,
            LengthUnit.Ex => l.Value * st.FontSize / 2,
            LengthUnit.Rem => l.Value * st.MediumFontSize,
            LengthUnit.Percent => l.Value / 100 * percentBase,
            _ => null,
        };
    }

    private static BaselineKind? Baseline(string value)
    {
        switch (value)
        {
            case "auto" or "use-script":
                return BaselineKind.Auto;
            case "alphabetic" or "baseline":
                return BaselineKind.Alphabetic;
            case "hanging":
                return BaselineKind.Hanging;
            case "mathematical":
                return BaselineKind.Mathematical;
            case "central":
                return BaselineKind.Central;
            case "middle":
                return BaselineKind.Middle;
            case "text-before-edge" or "text-top" or "before-edge":
                return BaselineKind.TextBefore;
            case "text-after-edge" or "text-bottom" or "after-edge":
                return BaselineKind.TextAfter;
            case "ideographic":
                return BaselineKind.Ideographic;
            default:
                return null;
        }
    }

    // line-height: normal | <number> | <length> | <percentage>. A number stays a factor (children scale it by their own font size);
    // lengths and percentages are fixed in pixels here (a percentage is of this element's font size). A bad value is ignored.
    private static void ParseLineHeight(string value, bool inherit, in SvgStyle st, TextStyle t)
    {
        if (inherit)
        {
            return;
        }

        if (value is "normal" or "initial")
        {
            t.LineHeight = double.NaN;
            t.LineHeightIsFactor = false;
        }
        else if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && n >= 0 && double.IsFinite(n))
        {
            t.LineHeight = n;
            t.LineHeightIsFactor = true;
        }
        else if (Length.TryParse(value, out Length l) && l.Value >= 0)
        {
            double? px = l.Unit == LengthUnit.Percent ? l.Value / 100 * st.FontSize : SpacingPx(value, st, 0);
            if (px is { } v && double.IsFinite(v))
            {
                t.LineHeight = v;
                t.LineHeightIsFactor = false;
            }
        }
    }

    private static void ParseShift(string value, TextStyle t)
    {
        switch (value)
        {
            case "top":
                t.Shift = ShiftKind.Top;
                return;
            case "bottom":
                t.Shift = ShiftKind.Bottom;
                return;
            case "center":
                t.Shift = ShiftKind.Center;
                return;
            case "baseline":
                t.Shift = ShiftKind.None;
                return;
            case "sub":
                t.Shift = ShiftKind.Sub;
                return;
            case "super":
                t.Shift = ShiftKind.Super;
                return;
        }

        if (Length.TryParse(value, out Length l))
        {
            t.Shift = ShiftKind.Length;
            t.ShiftLength = l;
        }
    }

    internal static string[] ParseFamilies(string value) =>
        value.Length > 64 ? LongFamilyLists.GetValue(value, SplitFamilies) : SplitFamilies(value);

    // A long list is split once however many copies of its element are drawn, and the copies share the result.
    private static readonly ConditionalWeakTable<string, string[]> LongFamilyLists = new();

    private static string[] SplitFamilies(string value)
    {
        var list = new List<string>();
        int i = 0;
        while (i < value.Length)
        {
            while (i < value.Length && (value[i] is ' ' or '\t' or '\n' or '\r' or ','))
            {
                i++;
            }

            if (i >= value.Length)
            {
                break;
            }

            if (value[i] is '\'' or '"')
            {
                char q = value[i++];
                int start = i;
                while (i < value.Length && value[i] != q)
                {
                    i++;
                }

                string quoted = value[start..i].Trim();
                if (quoted.Length > 0)
                {
                    list.Add(quoted);
                }

                i = Math.Min(i + 1, value.Length);
            }
            else
            {
                int start = i;
                while (i < value.Length && value[i] != ',')
                {
                    i++;
                }

                string unquoted = string.Join(' ', value[start..i].Split([' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries));
                if (unquoted.Length > 0)
                {
                    list.Add(unquoted);
                }
            }
        }

        return [.. list];
    }

    private static readonly string[] StretchNames = ["ultra-condensed", "extra-condensed", "condensed", "semi-condensed", "normal", "semi-expanded", "expanded", "extra-expanded", "ultra-expanded"];
    private static readonly double[] StretchPercents = [50, 62.5, 75, 87.5, 100, 112.5, 125, 150, 200];

    // CSS Fonts 4 font-stretch: a keyword, a percentage, or (SVG 1.1) wider/narrower, one step from the parent's value.
    private static double? ParseStretch(string value, double parent)
    {
        int k = Array.IndexOf(StretchNames, value);
        if (k >= 0)
        {
            return StretchPercents[k];
        }

        if (value is "wider" or "narrower")
        {
            int at = 0;
            while (at < StretchPercents.Length - 1 && StretchPercents[at + 1] <= parent)
            {
                at++;
            }

            at = Math.Clamp(value == "wider" ? at + 1 : (StretchPercents[at] < parent ? at : at - 1), 0, StretchPercents.Length - 1);
            return StretchPercents[at];
        }

        if (value.EndsWith('%') && double.TryParse(value.AsSpan(0, value.Length - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out double pct) && pct >= 0 && double.IsFinite(pct))
        {
            return pct;
        }

        return null;
    }

    private static double? ParseAngle(string value)
    {
        double scale = 1;
        string number = value;
        if (value.EndsWith("deg", StringComparison.Ordinal))
        {
            number = value[..^3];
        }
        else if (value.EndsWith("grad", StringComparison.Ordinal))
        {
            number = value[..^4];
            scale = 0.9;
        }
        else if (value.EndsWith("rad", StringComparison.Ordinal))
        {
            number = value[..^3];
            scale = 180 / Math.PI;
        }
        else if (value.EndsWith("turn", StringComparison.Ordinal))
        {
            number = value[..^4];
            scale = 360;
        }

        return double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d) ? Math.Clamp(d * scale, -90, 90) : null;
    }

    // font-variation-settings: a comma-separated list of a quoted four-character tag (printable ASCII) and a number. Any other form drops the declaration.
    private static (string, float)[]? ParseVariations(string value)
    {
        var list = new List<(string, float)>();
        foreach (string item in value.Split(','))
        {
            string it = item.Trim();
            if (it.Length < 6 || it[0] is not ('\'' or '"') || it[5] != it[0])
            {
                return null;
            }

            string tag = it.Substring(1, 4);
            foreach (char c in tag)
            {
                if (c < ' ' || c > '~')
                {
                    return null;
                }
            }

            if (!float.TryParse(it.AsSpan(6).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) || !float.IsFinite(v))
            {
                return null;
            }

            if (list.Count >= 64)
            {
                break;
            }

            list.Add((tag, v));
        }

        return list.Count == 0 ? null : [.. list];
    }

    private static int? ParseWeight(string value, int parent)
    {
        switch (value)
        {
            case "normal":
                return 400;
            case "bold":
                return 700;
            case "bolder":
                return parent < 400 ? 400 : parent < 600 ? 700 : 900;
            case "lighter":
                return parent < 600 ? 100 : parent < 800 ? 400 : 700;
        }

        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && d >= 1 && d <= 1000)
        {
            return (int)Math.Round(d);
        }

        return null;
    }
}

/// <summary>The <c>font</c> shorthand: expands to the longhand properties it sets.</summary>
internal static class TextFont
{
    /// <summary>Replaces the <c>font</c> property of <paramref name="e"/> by its longhands (style, variant, weight, stretch, size, family). A value that does not parse is dropped.</summary>
    public static void ExpandShorthand(SvgElement e)
    {
        string value = e.Props["font"].Trim();
        e.Props.Remove("font");
        if (value is "inherit" or "initial" or "unset" or "")
        {
            return;
        }

        // [style || variant || weight || stretch]? size[/line-height]? family
        var tokens = new List<string>();
        int i = 0;
        string family = string.Empty;
        while (i < value.Length)
        {
            while (i < value.Length && value[i] is ' ' or '\t' or '\n' or '\r')
            {
                i++;
            }

            if (i >= value.Length)
            {
                break;
            }

            if (tokens.Count >= 1 && IsSizeToken(tokens[^1]))
            {
                family = value[i..];
                break;
            }

            int start = i;
            while (i < value.Length && value[i] is not (' ' or '\t' or '\n' or '\r'))
            {
                i++;
            }

            tokens.Add(value[start..i]);
        }

        if (family.Length == 0 && tokens.Count > 0)
        {
            return;
        }

        string? style = null, variant = null, weight = null, size = null, lineHeight = null;
        foreach (string tok in tokens)
        {
            string main = tok;
            int slash = tok.IndexOf('/');
            if (slash > 0)
            {
                main = tok[..slash];
            }

            if (size is null && IsSizeToken(tok))
            {
                size = main;
                if (slash > 0 && slash < tok.Length - 1)
                {
                    lineHeight = tok[(slash + 1)..];
                }
            }
            else if (size is null)
            {
                if (tok is "italic" or "oblique")
                {
                    style = tok;
                }
                else if (tok == "small-caps")
                {
                    variant = tok;
                }
                else if (tok is "bold" or "bolder" or "lighter" || (tok.Length > 0 && char.IsDigit(tok[0]) && int.TryParse(tok, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
                {
                    weight = tok;
                }
            }
        }

        if (size is null || family.Length == 0)
        {
            return;
        }

        e.Props["font-style"] = style ?? "normal";
        e.Props["font-variant"] = variant ?? "normal";
        e.Props["font-kerning"] = "auto";
        e.Props["font-weight"] = weight ?? "normal";
        e.Props["font-size"] = size;
        e.Props["line-height"] = lineHeight ?? "normal";
        e.Props["font-family"] = family;
    }

    private static bool IsSizeToken(string tok)
    {
        int slash = tok.IndexOf('/');
        string main = slash > 0 ? tok[..slash] : tok;
        return main is "xx-small" or "x-small" or "small" or "medium" or "large" or "x-large" or "xx-large" or "larger" or "smaller"
            || (main.Length > 0 && (char.IsDigit(main[0]) || main[0] is '.' or '+' or '-') && Length.TryParse(main, out _));
    }
}

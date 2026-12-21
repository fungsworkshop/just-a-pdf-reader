using System.Text;
using Pig = UglyToad.PdfPig;

namespace JustAPDFReader;

internal readonly record struct NormRectF(float X, float Y, float W, float H);

internal readonly record struct GlyphEntry(float X, float Y, float W, float H, int CharStart, ushort CharLen, ushort LineIndex)
{
    public NormRectF Rect => new(X, Y, W, H);
}

internal readonly record struct TextLineSpan(float MinY, float MaxY, int FirstGlyph, int GlyphCount);

internal sealed class PageTextIndex
{
    public required GlyphEntry[] Glyphs { get; init; }
    public required TextLineSpan[] Lines { get; init; }
    public required string FullText { get; init; }
    public required int[] CharToGlyph { get; init; }

    public ReadOnlySpan<char> GetGlyphSpan(int glyphIndex)
    {
        ref readonly GlyphEntry g = ref Glyphs[glyphIndex];
        return FullText.AsSpan(g.CharStart, g.CharLen);
    }

    public static NormRectF RotateRectForward(NormRectF r, int rotationDeg)
    {
        int rot = ((rotationDeg % 360) + 360) % 360;
        float x1 = r.X;
        float y1 = r.Y;
        float x2 = r.X + r.W;
        float y2 = r.Y + r.H;

        return rot switch
        {
            90 => new NormRectF(1f - y2, x1, y2 - y1, x2 - x1),
            180 => new NormRectF(1f - x2, 1f - y2, x2 - x1, y2 - y1),
            270 => new NormRectF(y1, 1f - x2, y2 - y1, x2 - x1),
            _ => r,
        };
    }

    public static NormRectF RotateRectInverse(NormRectF r, int rotationDeg)
    {
        int inv = (360 - (((rotationDeg % 360) + 360) % 360)) % 360;
        return RotateRectForward(r, inv);
    }
}

/// <summary>
/// Isolated PdfPig text extractor. Kept in a separate class so the .NET runtime never loads
/// UglyToad.PdfPig.dll during normal PDF viewing unless the user hovers/selects text or uses Find.
/// </summary>
internal static class PdfTextExtractor
{
    private readonly struct RawGlyph(string text, float x, float y, float w, float h)
    {
        public readonly string Text = text;
        public readonly float X = x;
        public readonly float Y = y;
        public readonly float W = w;
        public readonly float H = h;
    }

    private sealed class VisualLineBucket
    {
        public float RefMidY;
        public float RefH;
        public float MinY;
        public float MaxY;
        public readonly List<RawGlyph> Items = new(16);
    }

    public static PageTextIndex? ExtractSinglePage(string fullPath, string? password, int pageNumber, CancellationToken token)
    {
        NativeWinApi.SetCurrentThreadBelowNormal(true);
        try
        {
            if (token.IsCancellationRequested) return null;
            using var pigDoc = OpenDocument(fullPath, password);
            if (pageNumber < 1 || pageNumber > pigDoc.NumberOfPages) return null;
            return ExtractPage(pigDoc.GetPage(pageNumber), token);
        }
        catch
        {
            return null;
        }
        finally
        {
            NativeWinApi.SetCurrentThreadBelowNormal(false);
        }
    }

    public static Dictionary<int, PageTextIndex> ExtractMissingPages(
        string fullPath,
        string? password,
        HashSet<int> alreadyIndexed,
        CancellationToken token)
    {
        var result = new Dictionary<int, PageTextIndex>();
        NativeWinApi.SetCurrentThreadBelowNormal(true);
        try
        {
            using var pigDoc = OpenDocument(fullPath, password);
            int total = pigDoc.NumberOfPages;
            for (int pageNum = 1; pageNum <= total; pageNum++)
            {
                if (token.IsCancellationRequested) return result;
                if (alreadyIndexed.Contains(pageNum)) continue;

                PageTextIndex? idx = ExtractPage(pigDoc.GetPage(pageNum), token);
                if (idx != null) result[pageNum] = idx;
            }
        }
        catch
        {
            // Image-only or unsupported PDF text layer
        }
        finally
        {
            NativeWinApi.SetCurrentThreadBelowNormal(false);
        }
        return result;
    }

    private static Pig.PdfDocument OpenDocument(string fullPath, string? password) =>
        string.IsNullOrEmpty(password)
            ? Pig.PdfDocument.Open(fullPath)
            : Pig.PdfDocument.Open(fullPath, new Pig.ParsingOptions { Password = password });

    private static (double Left, double Bottom, double Right, double Top) GetAxisAlignedBounds(Pig.Core.PdfRectangle rect)
    {
        var tl = rect.TopLeft;
        var tr = rect.TopRight;
        var bl = rect.BottomLeft;
        var br = rect.BottomRight;

        double left = Math.Min(Math.Min(tl.X, tr.X), Math.Min(bl.X, br.X));
        double right = Math.Max(Math.Max(tl.X, tr.X), Math.Max(bl.X, br.X));
        double bottom = Math.Min(Math.Min(tl.Y, tr.Y), Math.Min(bl.Y, br.Y));
        double top = Math.Max(Math.Max(tl.Y, tr.Y), Math.Max(bl.Y, br.Y));
        return (left, bottom, right, top);
    }

    private static (double Left, double Bottom, double Right, double Top) ComputeAlignedGlyphBounds(Pig.Content.Letter letter, double pageH)
    {
        var loose = GetAxisAlignedBounds(letter.GlyphRectangleLoose);
        var tight = GetAxisAlignedBounds(letter.BoundingBox);

        double looseW = loose.Right - loose.Left;
        double looseH = loose.Top - loose.Bottom;
        double tightW = tight.Right - tight.Left;
        double tightH = tight.Top - tight.Bottom;

        double refSize = Math.Max(tightH, Math.Abs(letter.PointSize));
        bool useLoose = looseW > 0.05 &&
                        looseH > 0.05 &&
                        looseH <= pageH * 0.5 &&
                        (refSize <= 0.05 || looseH <= refSize * 2.2);

        double left = useLoose ? loose.Left : tight.Left;
        double bottom = useLoose ? loose.Bottom : tight.Bottom;
        double right = useLoose ? loose.Right : tight.Right;
        double top = useLoose ? loose.Top : tight.Top;

        var start = letter.StartBaseLine;
        var end = letter.EndBaseLine;
        double baseDx = end.X - start.X;
        double baseDy = end.Y - start.Y;
        bool isHorizontalLtr = baseDx > 0.05 && Math.Abs(baseDy) <= Math.Max(0.5, baseDx * 0.25);

        if (isHorizontalLtr)
        {
            double baseY = (start.Y + end.Y) * 0.5;
            double h = top - bottom;

            // Fallback height when both glyph boxes collapse to near-zero
            if (h < 0.5)
            {
                double estH = Math.Max(Math.Abs(letter.PointSize), baseDx);
                if (estH > 0.5)
                {
                    bottom = baseY - estH * 0.18;
                    top = baseY + estH * 0.82;
                    h = top - bottom;
                }
            }

            // Guard against inverted Y font/text transforms where the glyph box hangs below StartBaseLine
            if (h > 0.5 && (baseY - bottom) > h * 0.72 && (top - baseY) < h * 0.28)
            {
                bottom = baseY - h * 0.18;
                top = baseY + h * 0.82;
            }

            if (right - left < baseDx * 0.5)
            {
                left = Math.Min(left, start.X);
                right = Math.Max(right, end.X);
            }
        }

        return (left, bottom, right, top);
    }

    private static PageTextIndex? ExtractPage(Pig.Content.Page page, CancellationToken token)
    {
        if (token.IsCancellationRequested) return null;

        // PdfPig's OperationContextHelper.GetInitialMatrix already translates letters by
        // (-CropBox.Left, -CropBox.Bottom) and rotates by page.Rotation into [0..page.Width] x [0..page.Height].
        double pageW = Math.Max(1.0, page.Width);
        double pageH = Math.Max(1.0, page.Height);

        var letters = page.Letters;
        if (letters.Count == 0)
        {
            return new PageTextIndex
            {
                Glyphs = [],
                Lines = [],
                FullText = string.Empty,
                CharToGlyph = [],
            };
        }

        var rawGlyphs = new List<RawGlyph>(letters.Count);
        for (int i = 0; i < letters.Count; i++)
        {
            var letter = letters[i];
            if (string.IsNullOrEmpty(letter.Value)) continue;

            var (left, bottom, right, top) = ComputeAlignedGlyphBounds(letter, pageH);

            float rx = (float)Math.Clamp(left / pageW, 0.0, 1.0);
            float ry = (float)Math.Clamp((pageH - top) / pageH, 0.0, 1.0);
            float rw = (float)Math.Clamp((right - left) / pageW, 0.002, 1.0 - rx);
            float rh = (float)Math.Clamp((top - bottom) / pageH, 0.004, 1.0 - ry);

            rawGlyphs.Add(new RawGlyph(letter.Value, rx, ry, rw, rh));
        }

        if (rawGlyphs.Count == 0)
        {
            return new PageTextIndex
            {
                Glyphs = [],
                Lines = [],
                FullText = string.Empty,
                CharToGlyph = [],
            };
        }

        // In-place sort top-to-bottom, left-to-right (zero LINQ allocations)
        rawGlyphs.Sort(static (a, b) =>
        {
            int cmp = a.Y.CompareTo(b.Y);
            return cmp != 0 ? cmp : a.X.CompareTo(b.X);
        });

        // Group into visual reading lines; backwards search keeps grouping O(N) on sorted input
        var visualLines = new List<VisualLineBucket>(32);
        for (int i = 0; i < rawGlyphs.Count; i++)
        {
            var item = rawGlyphs[i];
            float midY = item.Y + item.H * 0.5f;
            VisualLineBucket? matched = null;

            for (int li = visualLines.Count - 1; li >= 0; li--)
            {
                var line = visualLines[li];
                float tol = MathF.Max(line.RefH, item.H) * 0.55f;
                float dy = midY - line.RefMidY;
                if (MathF.Abs(dy) <= tol)
                {
                    matched = line;
                    break;
                }
                if (dy > tol * 3.0f) break;
            }

            if (matched == null)
            {
                matched = new VisualLineBucket
                {
                    RefMidY = midY,
                    RefH = item.H,
                    MinY = item.Y,
                    MaxY = item.Y + item.H,
                };
                visualLines.Add(matched);
            }
            else
            {
                if (item.Y < matched.MinY) matched.MinY = item.Y;
                float bot = item.Y + item.H;
                if (bot > matched.MaxY) matched.MaxY = bot;
            }

            matched.Items.Add(item);
        }

        visualLines.Sort(static (a, b) => a.MinY.CompareTo(b.MinY));

        var glyphs = new GlyphEntry[rawGlyphs.Count];
        var lines = new TextLineSpan[visualLines.Count];
        var sb = new StringBuilder(rawGlyphs.Count + visualLines.Count * 2);
        var charToGlyphList = new List<int>(rawGlyphs.Count + visualLines.Count * 2);

        int glyphWriteIdx = 0;
        for (int lineIdx = 0; lineIdx < visualLines.Count; lineIdx++)
        {
            var bucket = visualLines[lineIdx];
            var lineItems = bucket.Items;
            lineItems.Sort(static (a, b) => a.X.CompareTo(b.X));

            if (lineIdx > 0)
            {
                sb.Append('\n');
                charToGlyphList.Add(-1);
            }

            int firstGlyph = glyphWriteIdx;
            ushort lineU16 = (ushort)Math.Min(lineIdx, ushort.MaxValue);

            for (int i = 0; i < lineItems.Count; i++)
            {
                var curr = lineItems[i];
                if (i > 0)
                {
                    var prev = lineItems[i - 1];
                    float gap = curr.X - (prev.X + prev.W);
                    if (gap > MathF.Max(prev.H, curr.H) * 0.25f && !char.IsWhiteSpace(curr.Text[0]))
                    {
                        sb.Append(' ');
                        charToGlyphList.Add(-1);
                    }
                }

                int charStart = sb.Length;
                int charLen = curr.Text.Length;
                int gIdx = glyphWriteIdx++;
                glyphs[gIdx] = new GlyphEntry(
                    curr.X,
                    curr.Y,
                    curr.W,
                    curr.H,
                    charStart,
                    (ushort)Math.Min(charLen, ushort.MaxValue),
                    lineU16);

                sb.Append(curr.Text);
                for (int c = 0; c < charLen; c++)
                {
                    charToGlyphList.Add(gIdx);
                }
            }

            lines[lineIdx] = new TextLineSpan(bucket.MinY, bucket.MaxY, firstGlyph, glyphWriteIdx - firstGlyph);
        }

        return new PageTextIndex
        {
            Glyphs = glyphs,
            Lines = lines,
            FullText = sb.ToString(),
            CharToGlyph = charToGlyphList.ToArray(),
        };
    }
}

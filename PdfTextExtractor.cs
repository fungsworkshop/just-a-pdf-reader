using System.Text;
using System.Text.RegularExpressions;
using Pig = UglyToad.PdfPig;

namespace JustAPDFReader;

internal readonly record struct NormRectF(float X, float Y, float W, float H);

internal readonly record struct GlyphEntry(float X, float Y, float W, float H, int CharStart, ushort CharLen, ushort LineIndex)
{
    public NormRectF Rect => new(X, Y, W, H);
}

internal readonly record struct TextLineSpan(float MinY, float MaxY, int FirstGlyph, int GlyphCount);

internal readonly record struct PageLink(string Url, NormRectF[] Rects);

internal sealed class PageTextIndex
{
    public required GlyphEntry[] Glyphs { get; init; }
    public required TextLineSpan[] Lines { get; init; }
    public required string FullText { get; init; }
    public required int[] CharToGlyph { get; init; }
    public PageLink[] Links { get; init; } = [];

    public ReadOnlySpan<char> GetGlyphSpan(int glyphIndex)
    {
        ref readonly GlyphEntry g = ref Glyphs[glyphIndex];
        return FullText.AsSpan(g.CharStart, g.CharLen);
    }

    public static NormRectF[] ComputeRectsForCharRange(GlyphEntry[] glyphs, int[] charToGlyph, int start, int length)
    {
        int end = Math.Min(charToGlyph.Length, start + length);
        var rects = new List<NormRectF>(2);
        int lastGlyphIdx = -1;
        bool hasLine = false;
        float minX = 0, minY = 0, maxX = 0, maxY = 0;
        float prevMidY = 0, prevH = 0;

        for (int i = start; i < end; i++)
        {
            int gIdx = charToGlyph[i];
            if (gIdx < 0 || gIdx == lastGlyphIdx || gIdx >= glyphs.Length) continue;
            lastGlyphIdx = gIdx;

            ref readonly GlyphEntry g = ref glyphs[gIdx];
            float currMidY = g.Y + g.H * 0.5f;

            if (!hasLine)
            {
                hasLine = true;
                minX = g.X;
                minY = g.Y;
                maxX = g.X + g.W;
                maxY = g.Y + g.H;
            }
            else if (MathF.Abs(currMidY - prevMidY) > MathF.Max(prevH, g.H) * 0.7f)
            {
                rects.Add(new NormRectF(minX, minY, MathF.Max(0.008f, maxX - minX), MathF.Max(0.012f, maxY - minY)));
                minX = g.X;
                minY = g.Y;
                maxX = g.X + g.W;
                maxY = g.Y + g.H;
            }
            else
            {
                if (g.X < minX) minX = g.X;
                if (g.Y < minY) minY = g.Y;
                float gx2 = g.X + g.W;
                float gy2 = g.Y + g.H;
                if (gx2 > maxX) maxX = gx2;
                if (gy2 > maxY) maxY = gy2;
            }

            prevMidY = currMidY;
            prevH = g.H;
        }

        if (hasLine)
        {
            rects.Add(new NormRectF(minX, minY, MathF.Max(0.008f, maxX - minX), MathF.Max(0.012f, maxY - minY)));
        }

        return rects.Count == 0 ? [] : rects.ToArray();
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
/// Isolated PdfPig text &amp; link extractor. Kept in a separate class so the .NET runtime never loads
/// UglyToad.PdfPig.dll during normal PDF viewing unless the user hovers/selects text or uses Find.
/// </summary>
internal static partial class PdfTextExtractor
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
                Links = ExtractLinks(page, pageW, pageH, string.Empty, [], []),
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
                Links = ExtractLinks(page, pageW, pageH, string.Empty, [], []),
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

        string fullText = sb.ToString();
        int[] charToGlyph = charToGlyphList.ToArray();

        return new PageTextIndex
        {
            Glyphs = glyphs,
            Lines = lines,
            FullText = fullText,
            CharToGlyph = charToGlyph,
            Links = ExtractLinks(page, pageW, pageH, fullText, charToGlyph, glyphs),
        };
    }

    [GeneratedRegex(@"(?:https?://[^\s<>""{}|\\^`\x00-\x1F]+|\bwww\.[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+(?:/[^\s<>""{}|\\^`\x00-\x1F]*)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlainTextUrlRegex();

    public static bool TryValidateExternalUri(string? raw, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string trimmed = raw.Trim();
        for (int i = 0; i < trimmed.Length; i++)
        {
            if (char.IsControl(trimmed[i])) return false;
        }

        string candidate = trimmed.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
            ? $"https://{trimmed}"
            : trimmed;

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out Uri? parsed))
            return false;

        if (parsed.Scheme != Uri.UriSchemeHttp &&
            parsed.Scheme != Uri.UriSchemeHttps &&
            parsed.Scheme != Uri.UriSchemeMailto)
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    private static string TrimTrailingUrlPunctuation(string raw)
    {
        int end = raw.Length;
        while (end > 0)
        {
            char c = raw[end - 1];
            if (c is '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '"')
            {
                end--;
                continue;
            }
            if (c is ')' or ']' or '}')
            {
                char open = c switch { ')' => '(', ']' => '[', _ => '{' };
                int opens = 0, closes = 0;
                for (int i = 0; i < end; i++)
                {
                    if (raw[i] == open) opens++;
                    else if (raw[i] == c) closes++;
                }
                if (closes > opens)
                {
                    end--;
                    continue;
                }
            }
            break;
        }
        return end == raw.Length ? raw : raw[..end];
    }

    private static bool TryNormalizePdfBounds(double left, double bottom, double right, double top, double pageW, double pageH, out NormRectF rect)
    {
        double minX = Math.Min(left, right);
        double maxX = Math.Max(left, right);
        double minY = Math.Min(bottom, top);
        double maxY = Math.Max(bottom, top);

        float rx = (float)Math.Clamp(minX / pageW, 0.0, 1.0);
        float ry = (float)Math.Clamp((pageH - maxY) / pageH, 0.0, 1.0);
        float rw = (float)Math.Clamp((maxX - minX) / pageW, 0.0, 1.0 - rx);
        float rh = (float)Math.Clamp((maxY - minY) / pageH, 0.0, 1.0 - ry);

        if (rw <= 0.001f || rh <= 0.001f)
        {
            rect = default;
            return false;
        }

        rect = new NormRectF(rx, ry, rw, rh);
        return true;
    }

    private static PageLink[] ExtractLinks(
        Pig.Content.Page page,
        double pageW,
        double pageH,
        string fullText,
        int[] charToGlyph,
        GlyphEntry[] glyphs)
    {
        List<PageLink>? links = null;

        // 1. Embedded PDF link annotations (/Subtype /Link with /A /S /URI)
        try
        {
            foreach (var ann in page.GetAnnotations())
            {
                if (ann.Type != Pig.Annotations.AnnotationType.Link) continue;
                if (ann.Action is not Pig.Actions.UriAction uriAction) continue;
                if (!TryValidateExternalUri(uriAction.Uri, out Uri? validUri) || validUri == null) continue;

                NormRectF[] rects;
                if (ann.QuadPoints is { Count: > 0 } quads)
                {
                    var qRects = new List<NormRectF>(quads.Count);
                    for (int i = 0; i < quads.Count; i++)
                    {
                        var pts = quads[i].Points;
                        if (pts == null || pts.Length == 0) continue;
                        double minX = double.MaxValue, maxX = double.MinValue;
                        double minY = double.MaxValue, maxY = double.MinValue;
                        for (int j = 0; j < pts.Length; j++)
                        {
                            double px = pts[j].X;
                            double py = pts[j].Y;
                            if (px < minX) minX = px;
                            if (px > maxX) maxX = px;
                            if (py < minY) minY = py;
                            if (py > maxY) maxY = py;
                        }
                        if (TryNormalizePdfBounds(minX, minY, maxX, maxY, pageW, pageH, out NormRectF qr))
                        {
                            qRects.Add(qr);
                        }
                    }
                    rects = qRects.Count > 0 ? qRects.ToArray() : [];
                }
                else
                {
                    var b = GetAxisAlignedBounds(ann.Rectangle);
                    rects = TryNormalizePdfBounds(b.Left, b.Bottom, b.Right, b.Top, pageW, pageH, out NormRectF nr)
                        ? [nr]
                        : [];
                }

                if (rects.Length > 0)
                {
                    links ??= new List<PageLink>(8);
                    links.Add(new PageLink(validUri.AbsoluteUri, rects));
                }
            }
        }
        catch
        {
            // Ignore malformed annotations so text extraction still succeeds
        }

        // 2. Plain-text URLs (http://, https://, www.) not already covered by an annotation link
        if (!string.IsNullOrEmpty(fullText) && glyphs.Length > 0)
        {
            int annotCount = links?.Count ?? 0;
            MatchCollection matches = PlainTextUrlRegex().Matches(fullText);
            for (int i = 0; i < matches.Count; i++)
            {
                Match m = matches[i];
                string trimmed = TrimTrailingUrlPunctuation(m.Value);
                if (trimmed.Length < 4) continue;
                if (!TryValidateExternalUri(trimmed, out Uri? validUri) || validUri == null) continue;

                NormRectF[] rects = PageTextIndex.ComputeRectsForCharRange(glyphs, charToGlyph, m.Index, trimmed.Length);
                if (rects.Length == 0) continue;

                bool coveredByAnnotation = false;
                if (annotCount > 0 && links != null)
                {
                    float cx = rects[0].X + rects[0].W * 0.5f;
                    float cy = rects[0].Y + rects[0].H * 0.5f;
                    for (int a = 0; a < annotCount; a++)
                    {
                        NormRectF[] aRects = links[a].Rects;
                        for (int r = 0; r < aRects.Length; r++)
                        {
                            NormRectF ar = aRects[r];
                            if (cx >= ar.X && cx <= ar.X + ar.W && cy >= ar.Y && cy <= ar.Y + ar.H)
                            {
                                coveredByAnnotation = true;
                                break;
                            }
                        }
                        if (coveredByAnnotation) break;
                    }
                }

                if (!coveredByAnnotation)
                {
                    links ??= new List<PageLink>(4);
                    links.Add(new PageLink(validUri.AbsoluteUri, rects));
                }
            }
        }

        return links == null || links.Count == 0 ? [] : links.ToArray();
    }
}

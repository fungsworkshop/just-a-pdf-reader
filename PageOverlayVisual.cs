using System.Windows;
using System.Windows.Media;

namespace JustAPDFReader;

internal sealed class PageHighlight
{
    public required int Id { get; init; }
    public required int PageNumber { get; init; }
    public required NormRectF[] Rects { get; init; }
}

internal sealed class SearchMatch
{
    public required int PageNumber { get; init; }
    public required NormRectF[] Rects { get; init; }
}

/// <summary>
/// Lightweight retained-mode overlay element that draws highlights, search matches,
/// text selection, and Alt+Drag box selection directly via DrawingContext without
/// allocating Canvas child Rectangle FrameworkElements.
/// </summary>
internal sealed class PageOverlayVisual : FrameworkElement
{
    public static readonly SolidColorBrush HighlightFillBrush = CreateFrozenBrush(98, 250, 204, 21);
    private static readonly SolidColorBrush MatchFillBrush = CreateFrozenBrush(115, 250, 204, 21);
    private static readonly Pen MatchPen = CreateFrozenPen(170, 202, 138, 4, 1.0);
    private static readonly SolidColorBrush ActiveMatchFillBrush = CreateFrozenBrush(135, 249, 115, 22);
    private static readonly Pen ActiveMatchPen = CreateFrozenPen(255, 234, 88, 12, 1.8);
    private static readonly SolidColorBrush SelectionFillBrush = CreateFrozenBrush(78, 37, 99, 235);
    private static readonly SolidColorBrush BoxFillBrush = CreateFrozenBrush(56, 37, 99, 235);
    private static readonly Pen BoxPen = CreateFrozenPen(255, 37, 99, 235, 1.2);

    private readonly int _pageNumber;
    private readonly List<PageHighlight> _highlights;
    private readonly List<SearchMatch> _searchMatches;
    private readonly Func<int> _getActiveMatchIndex;
    private readonly Func<int> _getRotation;
    private readonly Func<(int SelectedPage, List<NormRectF> Rects)> _getSelection;
    private readonly Func<(bool IsBoxDragging, int DragPage, Rect BoxRect)> _getDragBox;

    public PageOverlayVisual(
        int pageNumber,
        List<PageHighlight> highlights,
        List<SearchMatch> searchMatches,
        Func<int> getActiveMatchIndex,
        Func<int> getRotation,
        Func<(int SelectedPage, List<NormRectF> Rects)> getSelection,
        Func<(bool IsBoxDragging, int DragPage, Rect BoxRect)> getDragBox)
    {
        _pageNumber = pageNumber;
        _highlights = highlights;
        _searchMatches = searchMatches;
        _getActiveMatchIndex = getActiveMatchIndex;
        _getRotation = getRotation;
        _getSelection = getSelection;
        _getDragBox = getDragBox;
        ClipToBounds = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        if (w <= 0 || h <= 0) return;

        // Transparent hit-test surface
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

        int rotation = _getRotation();

        // 1. User highlights
        for (int i = 0; i < _highlights.Count; i++)
        {
            var hl = _highlights[i];
            if (hl.PageNumber != _pageNumber) continue;
            var rects = hl.Rects;
            for (int j = 0; j < rects.Length; j++)
            {
                DrawNormRect(dc, rects[j], rotation, w, h, HighlightFillBrush, null);
            }
        }

        // 2. Search matches
        int activeIdx = _getActiveMatchIndex();
        for (int i = 0; i < _searchMatches.Count; i++)
        {
            var m = _searchMatches[i];
            if (m.PageNumber != _pageNumber) continue;
            bool isCurrent = i == activeIdx;
            var fill = isCurrent ? ActiveMatchFillBrush : MatchFillBrush;
            var pen = isCurrent ? ActiveMatchPen : MatchPen;
            var rects = m.Rects;
            for (int j = 0; j < rects.Length; j++)
            {
                DrawNormRect(dc, rects[j], rotation, w, h, fill, pen);
            }
        }

        // 3. Active text/table selection
        var (selPage, selRects) = _getSelection();
        if (selPage == _pageNumber && selRects.Count > 0)
        {
            for (int i = 0; i < selRects.Count; i++)
            {
                DrawNormRect(dc, selRects[i], rotation, w, h, SelectionFillBrush, null);
            }
        }

        // 4. Live Alt+Drag table-column box selection
        var (isBoxDragging, dragPage, boxRect) = _getDragBox();
        if (isBoxDragging && dragPage == _pageNumber && boxRect.Width >= 2 && boxRect.Height >= 2)
        {
            dc.DrawRoundedRectangle(BoxFillBrush, BoxPen, boxRect, 2, 2);
        }
    }

    private static void DrawNormRect(
        DrawingContext dc,
        NormRectF norm,
        int rotation,
        double w,
        double h,
        Brush fill,
        Pen? pen)
    {
        NormRectF rot = rotation != 0 ? PageTextIndex.RotateRectForward(norm, rotation) : norm;
        double rw = rot.W * w;
        double rh = rot.H * h;
        if (rw <= 0.5 || rh <= 0.5) return;

        dc.DrawRoundedRectangle(
            fill,
            pen,
            new Rect(rot.X * w, rot.Y * h, Math.Max(2.0, rw), Math.Max(2.0, rh)),
            2,
            2);
    }

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static Pen CreateFrozenPen(byte a, byte r, byte g, byte b, double thickness)
    {
        var brush = CreateFrozenBrush(a, r, g, b);
        var pen = new Pen(brush, thickness);
        pen.Freeze();
        return pen;
    }
}

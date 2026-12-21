using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace JustAPDFReader;

/// <summary>
/// Streaming DocumentPaginator that renders one print page at a time on demand
/// instead of buffering all rendered pages in memory simultaneously.
/// </summary>
internal sealed class PdfPrintPaginator : DocumentPaginator
{
    private readonly int[] _pageNumbers;
    private readonly Func<int, double, double, BitmapSource> _renderPageSync;
    private Size _pageSize;

    public PdfPrintPaginator(int[] pageNumbers, Size pageSize, Func<int, double, double, BitmapSource> renderPageSync)
    {
        _pageNumbers = pageNumbers;
        _pageSize = pageSize;
        _renderPageSync = renderPageSync;
    }

    public override bool IsPageCountValid => true;
    public override int PageCount => _pageNumbers.Length;

    public override Size PageSize
    {
        get => _pageSize;
        set => _pageSize = value;
    }

    public override IDocumentPaginatorSource? Source => null;

    public override DocumentPage GetPage(int pageNumber)
    {
        if (pageNumber < 0 || pageNumber >= _pageNumbers.Length)
            return DocumentPage.Missing;

        double w = _pageSize.Width;
        double h = _pageSize.Height;
        BitmapSource bmp = _renderPageSync(_pageNumbers[pageNumber], w * 2.5, h * 2.5);

        // Compute aspect-preserving uniform destination rect
        double scale = Math.Min(w / Math.Max(1.0, bmp.PixelWidth), h / Math.Max(1.0, bmp.PixelHeight));
        double drawW = bmp.PixelWidth * scale;
        double drawH = bmp.PixelHeight * scale;
        double dx = (w - drawW) * 0.5;
        double dy = (h - drawH) * 0.5;

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, w, h));
            dc.DrawImage(bmp, new Rect(dx, dy, drawW, drawH));
        }

        return new DocumentPage(visual, _pageSize, new Rect(0, 0, w, h), new Rect(0, 0, w, h));
    }
}

using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Channels;
using System.Windows;
using Microsoft.Win32;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Storage;
using Windows.Storage.Streams;
using IoPath = System.IO.Path;
using Pig = UglyToad.PdfPig;
using WinBitmapEncoder = Windows.Graphics.Imaging.BitmapEncoder;
using WinPdf = Windows.Data.Pdf;
using WpfRectShape = System.Windows.Shapes.Rectangle;

namespace JustAPDFReader;

public enum PageLayoutMode
{
    Continuous,
    Single,
    Facing,
    Book,
}

public enum FitMode
{
    FitWidth,
    FitPage,
    Custom,
}

public enum HighlightColorKind
{
    Yellow,
    Green,
    Blue,
    Pink,
}

public partial class MainWindow : Window
{
    private const double MinZoom = 0.25;
    private const double MaxZoom = 4.0;
    private const string PreferencesRegistryPath = @"Software\JustAPDFReader";
    private const double TwoRowToolbarBreakpoint = 960.0;
    private const double CompactBrandBreakpoint = 620.0;
    private const int HrErrorWrongPassword = unchecked((int)0x8007052B);   // ERROR_WRONG_PASSWORD (1323)
    private const int HrErrorInvalidPassword = unchecked((int)0x80070056); // ERROR_INVALID_PASSWORD (86)
    private static readonly double[] ZoomPresets = [0.25, 0.50, 0.75, 1.00, 1.25, 1.50, 2.00, 3.00, 4.00];

    private WinPdf.PdfDocument? _pdfDoc;
    private string _currentFilePath = string.Empty;
    private string _fileName = string.Empty;
    private int _pageCount;
    private int _currentPage = 1;
    private double _zoom = 1.0;
    private FitMode _fitMode = FitMode.FitWidth;
    private int _rotation; // 0, 90, 180, 270
    private PageLayoutMode _layoutMode = PageLayoutMode.Continuous;
    private bool _sidebarOpen = true;
    private bool _darkMode;
    private bool _isTwoRowToolbar;
    private bool _isCompactBrand;
    private double _basePageWidth = 595.28;
    private double _basePageHeight = 841.89;

    // Text index, search, selection & highlights
    private readonly Dictionary<int, PageTextIndex> _textIndex = new();
    private CancellationTokenSource? _textIndexCts;
    private readonly List<SearchMatch> _searchMatches = new();
    private int _activeMatchIndex = -1;

    private readonly HighlightColorKind _highlightColor = HighlightColorKind.Yellow;
    private readonly List<PageHighlight> _highlights = new();

    private int _selectedPage;
    private string _selectedText = string.Empty;
    private readonly List<NormRect> _selectedRects = new();

    private bool _isDragging;
    private bool _isBoxSelecting;
    private int _dragPageNumber;
    private int _selAnchorGlyph = -1;
    private Point _dragStart;
    private Point _dragCurrent;

    private const int MaxCachedPages = 16;
    private const double MaxViewportRenderDimension = 3072.0;
    private static readonly int RenderWorkerCount = Math.Clamp(Environment.ProcessorCount / 2, 2, 3);

    private readonly Dictionary<int, PageSlot> _pageSlots = new();
    private readonly Dictionary<int, ThumbSlot> _thumbSlots = new();
    private readonly Dictionary<int, Size> _pageSizes = new();
    private readonly Dictionary<RenderCacheKey, LinkedListNode<(RenderCacheKey Key, BitmapSource Bitmap)>> _pageCacheMap = new();
    private readonly LinkedList<(RenderCacheKey Key, BitmapSource Bitmap)> _pageCacheLru = new();
    private readonly object _pageCacheLock = new();

    private PdfRenderPool? _renderPool;
    private CancellationTokenSource? _renderCts;
    private CancellationTokenSource? _thumbRenderCts;
    private int _viewportRenderPending;
    private bool _programmaticScroll;
    private long _lastWheelTurnMs;

    private readonly DispatcherTimer _viewportRenderTimer;
    private readonly DispatcherTimer _thumbRenderTimer;
    private readonly DispatcherTimer _resizeTimer;
    private readonly DispatcherTimer _searchTimer;
    private readonly DispatcherTimer _toastTimer;

    private readonly record struct RenderCacheKey(int PageNumber, int PixelWidth, int PixelHeight, int Rotation);

    private sealed class PdfRenderPool
    {
        private readonly Channel<WinPdf.PdfDocument> _workers = Channel.CreateUnbounded<WinPdf.PdfDocument>();
        private readonly CancellationTokenSource _expansionCts = new();

        public int MaxWorkers { get; }

        public PdfRenderPool(WinPdf.PdfDocument primaryDoc, StorageFile file, string? password, int workerCount)
        {
            MaxWorkers = Math.Max(1, workerCount);
            _workers.Writer.TryWrite(primaryDoc);

            if (MaxWorkers > 1)
            {
                CancellationToken ct = _expansionCts.Token;
                _ = Task.Run(async () =>
                {
                    for (int i = 1; i < MaxWorkers; i++)
                    {
                        if (ct.IsCancellationRequested) return;
                        try
                        {
                            WinPdf.PdfDocument extraDoc = string.IsNullOrEmpty(password)
                                ? await WinPdf.PdfDocument.LoadFromFileAsync(file).AsTask(ct).ConfigureAwait(false)
                                : await WinPdf.PdfDocument.LoadFromFileAsync(file, password).AsTask(ct).ConfigureAwait(false);

                            if (ct.IsCancellationRequested) return;
                            _workers.Writer.TryWrite(extraDoc);
                        }
                        catch
                        {
                            // Keep running with already-opened workers
                            return;
                        }
                    }
                }, ct);
            }
        }

        public ValueTask<WinPdf.PdfDocument> RentAsync(CancellationToken token)
            => _workers.Reader.ReadAsync(token);

        public void Return(WinPdf.PdfDocument doc)
            => _workers.Writer.TryWrite(doc);

        public void CancelExpansion()
            => _expansionCts.Cancel();
    }

    private readonly record struct NormRect(double X, double Y, double W, double H);

    private readonly record struct GlyphBox(string Text, NormRect Rect, int LineIndex);

    private sealed class PageTextIndex
    {
        public required List<GlyphBox> Glyphs { get; init; }
        public required string FullText { get; init; }
        public required List<int> CharToGlyph { get; init; }
    }

    private sealed class PageHighlight
    {
        public required string Id { get; init; }
        public required int PageNumber { get; init; }
        public required HighlightColorKind Color { get; init; }
        public required List<NormRect> Rects { get; init; }
    }

    private sealed class SearchMatch
    {
        public required int PageNumber { get; init; }
        public required List<NormRect> Rects { get; init; }
    }

    private sealed class PageSlot
    {
        public required int PageNumber { get; init; }
        public required Border Frame { get; init; }
        public required Image Image { get; init; }
        public required Canvas OverlayCanvas { get; init; }
        public required TextBlock Placeholder { get; init; }
        public required StackPanel RowPanel { get; init; }
        public double LogicalWidth { get; init; }
        public double LogicalHeight { get; init; }
        public string? RenderedKey { get; set; }
        public string? RenderingKey { get; set; }
    }

    private sealed class ThumbSlot
    {
        public required int PageNumber { get; init; }
        public required Border Card { get; init; }
        public required Border ImageBorder { get; init; }
        public required Image Image { get; init; }
        public required TextBlock NumberLabel { get; init; }
        public bool Rendered { get; set; }
        public bool Rendering { get; set; }
    }

    public MainWindow(string? initialFile = null)
    {
        InitializeComponent();
        Icon = CreateAppIcon();

        _viewportRenderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        _viewportRenderTimer.Tick += (_, _) =>
        {
            _viewportRenderTimer.Stop();
            _ = RenderVisiblePagesAsync();
        };

        _thumbRenderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
        _thumbRenderTimer.Tick += (_, _) =>
        {
            _thumbRenderTimer.Stop();
            _ = RenderVisibleThumbnailsAsync();
        };

        _resizeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(75) };
        _resizeTimer.Tick += (_, _) =>
        {
            _resizeTimer.Stop();
            if (_pdfDoc != null && _fitMode != FitMode.Custom)
            {
                double next = ComputeAutoZoom();
                if (Math.Abs(next - _zoom) > 0.01)
                {
                    _zoom = next;
                    RebuildViewportPages(_currentPage);
                }
            }
        };

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            ExecuteSearch(jumpToFirst: true);
        };

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2200) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBanner.Visibility = Visibility.Collapsed;
        };

        LoadPreferences();
        SyncToolbarState();

        Closing += (_, _) => SavePreferences();

        Loaded += async (_, _) =>
        {
            UpdateToolbarLayout(ActualWidth > 0 ? ActualWidth : Width);
            if (!string.IsNullOrWhiteSpace(initialFile) && File.Exists(initialFile))
            {
                await OpenPdfAsync(initialFile);
            }
        };
    }

    private void LoadPreferences()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(PreferencesRegistryPath);
            if (key == null) return;

            if (key.GetValue("FitMode") is string fitStr && Enum.TryParse(fitStr, ignoreCase: true, out FitMode savedFit))
            {
                _fitMode = savedFit;
            }

            if (key.GetValue("Zoom") is string zoomStr &&
                double.TryParse(zoomStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double savedZoom))
            {
                _zoom = Math.Clamp(savedZoom, MinZoom, MaxZoom);
            }

            if (key.GetValue("LayoutMode") is string layoutStr &&
                Enum.TryParse(layoutStr, ignoreCase: true, out PageLayoutMode savedLayout))
            {
                _layoutMode = savedLayout;
            }

            if (key.GetValue("SidebarOpen") is int sidebarInt)
            {
                _sidebarOpen = sidebarInt != 0;
                SidebarPanel.Visibility = _sidebarOpen ? Visibility.Visible : Visibility.Collapsed;
                SidebarColumn.Width = _sidebarOpen ? new GridLength(228) : new GridLength(0);
            }

            if (key.GetValue("DarkMode") is int darkInt && darkInt != 0)
            {
                ApplyTheme(true);
            }
        }
        catch
        {
            // Ignore registry read failures and keep defaults
        }
    }

    private void SavePreferences()
    {
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(PreferencesRegistryPath);
            key.SetValue("FitMode", _fitMode.ToString(), RegistryValueKind.String);
            key.SetValue("Zoom", _zoom.ToString("F3", CultureInfo.InvariantCulture), RegistryValueKind.String);
            key.SetValue("LayoutMode", _layoutMode.ToString(), RegistryValueKind.String);
            key.SetValue("SidebarOpen", _sidebarOpen ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("DarkMode", _darkMode ? 1 : 0, RegistryValueKind.DWord);
        }
        catch
        {
            // Ignore registry write failures
        }
    }

    private void ShowToast(string message)
    {
        ToastText.Text = message;
        ToastBanner.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private static BitmapSource CreateAppIcon()
    {
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            var bgGrad = new LinearGradientBrush(
                Color.FromRgb(59, 130, 246),
                Color.FromRgb(29, 78, 216),
                new Point(0, 0),
                new Point(1, 1));
            dc.DrawRoundedRectangle(bgGrad, null, new Rect(4, 4, 56, 56), 13, 13);

            var sheet = Geometry.Parse("M19,13 H37 L47,23 V49 A3,3 0 0 1 44,52 H19 A3,3 0 0 1 16,49 V16 A3,3 0 0 1 19,13 Z");
            dc.DrawGeometry(Brushes.White, null, sheet);

            var fold = Geometry.Parse("M37,13 L47,23 H39.5 A2.5,2.5 0 0 1 37,20.5 Z");
            dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(191, 219, 254)), null, fold);

            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(239, 68, 68)), null, new Rect(21, 25, 13, 6.2), 2.2, 2.2);
            var lineBrush = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            dc.DrawRoundedRectangle(lineBrush, null, new Rect(21, 35.5, 21, 3.2), 1.6, 1.6);
            dc.DrawRoundedRectangle(lineBrush, null, new Rect(21, 42, 15, 3.2), 1.6, 1.6);
        }
        var rtb = new RenderTargetBitmap(64, 64, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private static NormRect RotateRectForward(NormRect r, int rotationDeg)
    {
        int rot = ((rotationDeg % 360) + 360) % 360;
        double x1 = r.X;
        double y1 = r.Y;
        double x2 = r.X + r.W;
        double y2 = r.Y + r.H;

        return rot switch
        {
            90 => new NormRect(1.0 - y2, x1, y2 - y1, x2 - x1),
            180 => new NormRect(1.0 - x2, 1.0 - y2, x2 - x1, y2 - y1),
            270 => new NormRect(y1, 1.0 - x2, y2 - y1, x2 - x1),
            _ => r,
        };
    }

    private static NormRect RotateRectInverse(NormRect r, int rotationDeg)
    {
        int inv = (360 - (((rotationDeg % 360) + 360) % 360)) % 360;
        return RotateRectForward(r, inv);
    }

    private static Color GetHighlightFillColor(HighlightColorKind kind) => kind switch
    {
        HighlightColorKind.Green => Color.FromArgb(92, 74, 222, 128),
        HighlightColorKind.Blue => Color.FromArgb(88, 96, 165, 250),
        HighlightColorKind.Pink => Color.FromArgb(88, 244, 114, 182),
        _ => Color.FromArgb(98, 250, 204, 21),
    };

    private static Color GetHighlightSwatchColor(HighlightColorKind kind) => kind switch
    {
        HighlightColorKind.Green => Color.FromRgb(74, 222, 128),
        HighlightColorKind.Blue => Color.FromRgb(96, 165, 250),
        HighlightColorKind.Pink => Color.FromRgb(244, 114, 182),
        _ => Color.FromRgb(250, 204, 21),
    };

    private static bool IsPasswordError(Exception ex)
    {
        var queue = new Queue<Exception>();
        queue.Enqueue(ex);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur.HResult == HrErrorWrongPassword || cur.HResult == HrErrorInvalidPassword)
                return true;

            if (!string.IsNullOrEmpty(cur.Message) &&
                cur.Message.Contains("password", StringComparison.OrdinalIgnoreCase))
                return true;

            if (cur is AggregateException agg)
            {
                foreach (var inner in agg.InnerExceptions)
                    queue.Enqueue(inner);
            }
            else if (cur.InnerException != null)
            {
                queue.Enqueue(cur.InnerException);
            }
        }
        return false;
    }

    private static bool IsPdfEncryptedFallback(string fullPath)
    {
        try
        {
            using var pigDoc = Pig.PdfDocument.Open(fullPath);
            return pigDoc.IsEncrypted;
        }
        catch (Pig.Exceptions.PdfDocumentEncryptedException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task OpenPdfAsync(string path)
    {
        try
        {
            string fullPath = IoPath.GetFullPath(path);
            StorageFile storageFile = await StorageFile.GetFileFromPathAsync(fullPath);
            string fileName = IoPath.GetFileName(fullPath);

            WinPdf.PdfDocument? doc;
            string? usedPassword = null;

            try
            {
                doc = await WinPdf.PdfDocument.LoadFromFileAsync(storageFile);
            }
            catch (Exception loadEx) when (IsPasswordError(loadEx) || IsPdfEncryptedFallback(fullPath))
            {
                var dlg = new PasswordDialog(
                    fileName,
                    async pwd =>
                    {
                        try
                        {
                            var unlocked = await WinPdf.PdfDocument.LoadFromFileAsync(storageFile, pwd);
                            return (unlocked, null, null);
                        }
                        catch (Exception pwdEx) when (IsPasswordError(pwdEx))
                        {
                            return (null, "Incorrect password. Please try again.", null);
                        }
                        catch (Exception otherEx)
                        {
                            return (null, null, otherEx);
                        }
                    });

                dlg.Icon = Icon;
                if (IsLoaded)
                {
                    dlg.Owner = this;
                    dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                }
                else
                {
                    dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                }

                if (dlg.ShowDialog() != true)
                {
                    if (dlg.FatalError != null)
                    {
                        MessageBox.Show(this, $"Could not open PDF:\n{dlg.FatalError.Message}", "Just a PDF Reader", MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                    return;
                }

                doc = dlg.UnlockedDocument;
                usedPassword = dlg.EnteredPassword;
                if (doc == null) return;
            }

            _renderCts?.Cancel();
            _thumbRenderCts?.Cancel();
            _textIndexCts?.Cancel();
            _renderPool?.CancelExpansion();

            _pdfDoc = doc;
            _renderPool = new PdfRenderPool(doc, storageFile, usedPassword, RenderWorkerCount);
            _currentFilePath = fullPath;
            _fileName = fileName;
            _pageCount = (int)doc.PageCount;
            _currentPage = 1;
            _rotation = 0;

            _pageSizes.Clear();
            ClearPageCache();
            _textIndex.Clear();
            _highlights.Clear();
            _searchMatches.Clear();
            _activeMatchIndex = -1;
            ClearSelection();
            SearchInput.Text = string.Empty;
            SearchNavPanel.Visibility = Visibility.Collapsed;

            if (_pageCount > 0)
            {
                Size firstSize = GetPageSize(1);
                _basePageWidth = firstSize.Width;
                _basePageHeight = firstSize.Height;
            }

            bool isProtected = doc.IsPasswordProtected || !string.IsNullOrEmpty(usedPassword);
            Title = $"{_fileName} - Just a PDF Reader";
            FileNameText.Text = _fileName;
            FileNameText.ToolTip = fullPath;
            LockedBadge.Visibility = isProtected ? Visibility.Visible : Visibility.Collapsed;
            WelcomeCard.Visibility = Visibility.Collapsed;

            if (_fitMode != FitMode.Custom)
            {
                _zoom = ComputeAutoZoom();
            }
            RebuildThumbnails();
            RebuildViewportPages(1);
            SyncToolbarState();

            if (!string.IsNullOrEmpty(usedPassword))
            {
                ShowToast("Unlocked password-protected PDF");
            }

            StartBackgroundTextIndexing(fullPath, usedPassword);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open PDF:\n{ex.Message}", "Just a PDF Reader", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void StartBackgroundTextIndexing(string fullPath, string? password = null)
    {
        _textIndexCts?.Cancel();
        var cts = new CancellationTokenSource();
        _textIndexCts = cts;
        var token = cts.Token;

        _ = Task.Run(() =>
        {
            var built = new Dictionary<int, PageTextIndex>();
            try
            {
                using var pigDoc = string.IsNullOrEmpty(password)
                    ? Pig.PdfDocument.Open(fullPath)
                    : Pig.PdfDocument.Open(fullPath, new Pig.ParsingOptions { Password = password });
                int total = pigDoc.NumberOfPages;
                for (int pageNum = 1; pageNum <= total; pageNum++)
                {
                    if (token.IsCancellationRequested) return;
                    var page = pigDoc.GetPage(pageNum);
                    var crop = page.CropBox.Bounds;
                    double cropLeft = crop.Width > 0 ? crop.Left : 0;
                    double cropTop = crop.Height > 0 ? crop.Top : page.Height;
                    double cropW = crop.Width > 0 ? crop.Width : Math.Max(1.0, page.Width);
                    double cropH = crop.Height > 0 ? crop.Height : Math.Max(1.0, page.Height);
                    int pageRot = page.Rotation.Value;

                    var rawGlyphs = new List<(string Text, NormRect Rect)>();
                    foreach (var letter in page.Letters)
                    {
                        if (string.IsNullOrEmpty(letter.Value)) continue;
                        var g = letter.GlyphRectangle;

                        double rx = Math.Clamp((g.Left - cropLeft) / cropW, 0.0, 1.0);
                        double ry = Math.Clamp((cropTop - g.Top) / cropH, 0.0, 1.0);
                        double rw = Math.Clamp((g.Right - g.Left) / cropW, 0.002, 1.0 - rx);
                        double rh = Math.Clamp((g.Top - g.Bottom) / cropH, 0.004, 1.0 - ry);

                        var norm = pageRot != 0 ? RotateRectForward(new NormRect(rx, ry, rw, rh), pageRot) : new NormRect(rx, ry, rw, rh);
                        rawGlyphs.Add((letter.Value, norm));
                    }

                    // Sort glyphs into clean visual reading lines (top-to-bottom, left-to-right)
                    var visualLines = new List<List<(string Text, NormRect Rect)>>();
                    foreach (var item in rawGlyphs.OrderBy(x => x.Rect.Y).ThenBy(x => x.Rect.X))
                    {
                        double midY = item.Rect.Y + item.Rect.H * 0.5;
                        List<(string Text, NormRect Rect)>? matchedLine = null;
                        foreach (var line in visualLines)
                        {
                            double lineMid = line[0].Rect.Y + line[0].Rect.H * 0.5;
                            double tol = Math.Max(line[0].Rect.H, item.Rect.H) * 0.55;
                            if (Math.Abs(midY - lineMid) <= tol)
                            {
                                matchedLine = line;
                                break;
                            }
                        }
                        if (matchedLine == null)
                        {
                            matchedLine = new List<(string Text, NormRect Rect)>();
                            visualLines.Add(matchedLine);
                        }
                        matchedLine.Add(item);
                    }

                    visualLines.Sort((a, b) => a.Min(x => x.Rect.Y).CompareTo(b.Min(x => x.Rect.Y)));

                    var glyphs = new List<GlyphBox>(rawGlyphs.Count);
                    var sb = new StringBuilder();
                    var charToGlyph = new List<int>();

                    for (int lineIdx = 0; lineIdx < visualLines.Count; lineIdx++)
                    {
                        var line = visualLines[lineIdx].OrderBy(x => x.Rect.X).ToList();
                        if (lineIdx > 0)
                        {
                            sb.Append('\n');
                            charToGlyph.Add(-1);
                        }

                        for (int i = 0; i < line.Count; i++)
                        {
                            var curr = line[i];
                            if (i > 0)
                            {
                                var pr = line[i - 1].Rect;
                                double gap = curr.Rect.X - (pr.X + pr.W);
                                if (gap > Math.Max(pr.H, curr.Rect.H) * 0.25 && !char.IsWhiteSpace(curr.Text[0]))
                                {
                                    sb.Append(' ');
                                    charToGlyph.Add(-1);
                                }
                            }

                            int gIdx = glyphs.Count;
                            glyphs.Add(new GlyphBox(curr.Text, curr.Rect, lineIdx));
                            foreach (char ch in curr.Text)
                            {
                                sb.Append(ch);
                                charToGlyph.Add(gIdx);
                            }
                        }
                    }

                    built[pageNum] = new PageTextIndex
                    {
                        Glyphs = glyphs,
                        FullText = sb.ToString(),
                        CharToGlyph = charToGlyph,
                    };
                }
            }
            catch
            {
                // Encrypted or image-only PDF: rendering and box-highlighting still work normally
            }

            if (token.IsCancellationRequested) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (token.IsCancellationRequested) return;
                _textIndex.Clear();
                foreach (var kv in built) _textIndex[kv.Key] = kv.Value;

                if (!string.IsNullOrWhiteSpace(SearchInput.Text))
                {
                    ExecuteSearch(jumpToFirst: true);
                }
            });
        }, token);
    }

    private Size GetPageSize(int pageNumber)
    {
        if (_pageSizes.TryGetValue(pageNumber, out Size cached))
            return cached;

        if (_pdfDoc == null || pageNumber < 1 || pageNumber > _pageCount)
            return new Size(_basePageWidth, _basePageHeight);

        using WinPdf.PdfPage p = _pdfDoc.GetPage((uint)(pageNumber - 1));
        var size = new Size(p.Size.Width, p.Size.Height);
        _pageSizes[pageNumber] = size;
        return size;
    }

    private void ClearPageCache()
    {
        lock (_pageCacheLock)
        {
            _pageCacheMap.Clear();
            _pageCacheLru.Clear();
        }
    }

    private BitmapSource? TryGetCachedPage(RenderCacheKey key)
    {
        lock (_pageCacheLock)
        {
            if (!_pageCacheMap.TryGetValue(key, out var node))
                return null;

            _pageCacheLru.Remove(node);
            _pageCacheLru.AddFirst(node);
            return node.Value.Bitmap;
        }
    }

    private void StoreCachedPage(RenderCacheKey key, BitmapSource bitmap)
    {
        lock (_pageCacheLock)
        {
            if (_pageCacheMap.TryGetValue(key, out var existing))
            {
                _pageCacheLru.Remove(existing);
                _pageCacheMap.Remove(key);
            }

            var node = _pageCacheLru.AddFirst((key, bitmap));
            _pageCacheMap[key] = node;

            while (_pageCacheLru.Count > MaxCachedPages)
            {
                var oldest = _pageCacheLru.Last;
                if (oldest == null) break;
                _pageCacheMap.Remove(oldest.Value.Key);
                _pageCacheLru.RemoveLast();
            }
        }
    }

    private double GetEffectiveDpiScale()
    {
        double raw = VisualTreeHelper.GetDpi(this).DpiScaleX;
        return Math.Clamp(raw, 1.0, 2.0);
    }

    private static (int PixelWidth, int PixelHeight) ComputeClampedRenderSize(double targetWidth, double targetHeight, double maxDim)
    {
        double w = Math.Max(1.0, targetWidth);
        double h = Math.Max(1.0, targetHeight);
        double longest = Math.Max(w, h);
        if (maxDim > 0 && longest > maxDim)
        {
            double factor = maxDim / longest;
            w *= factor;
            h *= factor;
        }
        return ((int)Math.Max(1, Math.Round(w)), (int)Math.Max(1, Math.Round(h)));
    }

    private double ComputeAutoZoom()
    {
        if (_pdfDoc == null || _pageCount <= 0 || _fitMode == FitMode.Custom)
            return _zoom;

        bool sideways = _rotation is 90 or 270;
        bool isContinuous = _layoutMode == PageLayoutMode.Continuous;
        bool twoUp = _layoutMode is PageLayoutMode.Facing or PageLayoutMode.Book;

        double totalW = 0;
        double maxH = 0;
        if (!isContinuous)
        {
            var rows = BuildPageRows();
            if (rows.Count > 0)
            {
                foreach (int pageNum in rows[0])
                {
                    Size sz = GetPageSize(pageNum);
                    double pw = sideways ? sz.Height : sz.Width;
                    double ph = sideways ? sz.Width : sz.Height;
                    totalW += pw;
                    if (ph > maxH) maxH = ph;
                }
            }
        }

        if (totalW <= 0 || maxH <= 0)
        {
            double pageW = sideways ? _basePageHeight : _basePageWidth;
            double pageH = sideways ? _basePageWidth : _basePageHeight;
            totalW = twoUp ? pageW * 2 : pageW;
            maxH = pageH;
        }

        // Account for PagesContainer margin (56 H, 60 V), page frame margin+border (22 H per page, 2 V),
        // and rowPanel bottom margin (20 V in Continuous, 0 V in single-row layouts)
        int pagesInRow = !isContinuous ? Math.Max(1, BuildPageRows().FirstOrDefault()?.Count ?? 1) : 1;
        double horizChrome = 56 + pagesInRow * 22 + 4;
        double vertChrome = 60 + 2 + (isContinuous ? 20 : 0) + 4;

        double availW = Math.Max(280, ViewportScroll.ViewportWidth - horizChrome);
        double availH = Math.Max(280, ViewportScroll.ViewportHeight - vertChrome);

        double raw = _fitMode == FitMode.FitWidth
            ? availW / Math.Max(totalW, 1.0)
            : Math.Min(availW / Math.Max(totalW, 1.0), availH / Math.Max(maxH, 1.0));

        double floored = Math.Floor(raw * 1000.0) / 1000.0;
        return Math.Clamp(floored, MinZoom, MaxZoom);
    }

    private List<List<int>> BuildPageRows()
    {
        var rows = new List<List<int>>();
        if (_pageCount <= 0) return rows;
        int safe = Math.Clamp(_currentPage, 1, _pageCount);

        switch (_layoutMode)
        {
            case PageLayoutMode.Continuous:
                for (int p = 1; p <= _pageCount; p++) rows.Add([p]);
                break;
            case PageLayoutMode.Single:
                rows.Add([safe]);
                break;
            case PageLayoutMode.Facing:
                int faceLeft = safe % 2 == 1 ? safe : safe - 1;
                rows.Add(faceLeft + 1 <= _pageCount ? [faceLeft, faceLeft + 1] : [faceLeft]);
                break;
            case PageLayoutMode.Book:
                if (safe == 1)
                {
                    rows.Add([1]);
                }
                else
                {
                    int bookLeft = safe % 2 == 0 ? safe : safe - 1;
                    rows.Add(bookLeft + 1 <= _pageCount ? [bookLeft, bookLeft + 1] : [bookLeft]);
                }
                break;
        }
        return rows;
    }

    private int GetNextPageForLayout()
    {
        if (_pageCount <= 0) return 1;
        int safe = Math.Clamp(_currentPage, 1, _pageCount);
        if (_layoutMode == PageLayoutMode.Facing)
        {
            int left = safe % 2 == 1 ? safe : safe - 1;
            return left + 2 <= _pageCount ? left + 2 : safe;
        }
        if (_layoutMode == PageLayoutMode.Book)
        {
            if (safe == 1) return _pageCount >= 2 ? 2 : 1;
            int left = safe % 2 == 0 ? safe : safe - 1;
            return left + 2 <= _pageCount ? left + 2 : safe;
        }
        return Math.Min(_pageCount, safe + 1);
    }

    private int GetPrevPageForLayout()
    {
        if (_pageCount <= 0) return 1;
        int safe = Math.Clamp(_currentPage, 1, _pageCount);
        if (_layoutMode == PageLayoutMode.Facing)
        {
            int left = safe % 2 == 1 ? safe : safe - 1;
            return Math.Max(1, left - 2);
        }
        if (_layoutMode == PageLayoutMode.Book)
        {
            if (safe <= 1) return 1;
            int left = safe % 2 == 0 ? safe : safe - 1;
            return left <= 2 ? 1 : left - 2;
        }
        return Math.Max(1, safe - 1);
    }

    private void RebuildThumbnails()
    {
        _thumbRenderCts?.Cancel();
        _thumbRenderCts = new CancellationTokenSource();

        ThumbContainer.Children.Clear();
        _thumbSlots.Clear();
        if (_pdfDoc == null || _pageCount <= 0) return;

        for (int p = 1; p <= _pageCount; p++)
        {
            int pageNum = p;
            var img = new Image { Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.Fant);
            var imgBorder = new Border
            {
                Background = Brushes.White,
                BorderBrush = (Brush)Application.Current.Resources["PageBorderColor"],
                BorderThickness = new Thickness(1),
                MinWidth = 104,
                MinHeight = 136,
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = img,
            };

            var numLbl = new TextBlock
            {
                Text = pageNum.ToString(),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 6, 0, 0),
                Foreground = (Brush)Application.Current.Resources["TextMuted"],
            };

            var stack = new StackPanel();
            stack.Children.Add(imgBorder);
            stack.Children.Add(numLbl);

            var card = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 10, 10, 8),
                Margin = new Thickness(0, 0, 0, 6),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = stack,
            };
            card.MouseLeftButtonUp += (_, _) => JumpToPage(pageNum);

            ThumbContainer.Children.Add(card);
            _thumbSlots[pageNum] = new ThumbSlot
            {
                PageNumber = pageNum,
                Card = card,
                ImageBorder = imgBorder,
                Image = img,
                NumberLabel = numLbl,
            };
        }

        UpdateActiveHighlights();
        _thumbRenderTimer.Start();
    }

    private void RebuildViewportPages(int? scrollToPage = null)
    {
        if (_pdfDoc == null || _pageCount <= 0)
        {
            WelcomeCard.Visibility = Visibility.Visible;
            return;
        }

        _renderCts?.Cancel();
        _renderCts = new CancellationTokenSource();

        PagesContainer.Children.Clear();
        _pageSlots.Clear();

        bool sideways = _rotation is 90 or 270;
        double dpiScale = GetEffectiveDpiScale();
        string renderKey = $"{_zoom:F3}:{_rotation}";
        var rows = BuildPageRows();

        foreach (var row in rows)
        {
            var rowPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, _layoutMode == PageLayoutMode.Continuous ? 20 : 0),
            };

            foreach (int pageNum in row)
            {
                Size pageSize = GetPageSize(pageNum);
                double w = Math.Max(40, Math.Round((sideways ? pageSize.Height : pageSize.Width) * _zoom));
                double h = Math.Max(40, Math.Round((sideways ? pageSize.Width : pageSize.Height) * _zoom));

                var img = new Image { Width = w, Height = h, Stretch = Stretch.Fill };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.Fant);

                var placeholder = new TextBlock
                {
                    Text = $"Page {pageNum}",
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 12,
                    Foreground = Brushes.SlateGray,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };

                var (pxW, pxH) = ComputeClampedRenderSize(w * dpiScale, h * dpiScale, MaxViewportRenderDimension);
                var cacheKey = new RenderCacheKey(pageNum, pxW, pxH, _rotation);
                BitmapSource? cachedBmp = TryGetCachedPage(cacheKey);
                if (cachedBmp != null)
                {
                    img.Source = cachedBmp;
                    placeholder.Visibility = Visibility.Collapsed;
                }

                var overlay = new Canvas
                {
                    Width = w,
                    Height = h,
                    Background = Brushes.Transparent,
                    ClipToBounds = true,
                    Cursor = Cursors.Arrow,
                };

                int captured = pageNum;
                overlay.MouseLeftButtonDown += (s, ev) => Overlay_MouseLeftButtonDown(captured, overlay, ev);
                overlay.MouseMove += (s, ev) => Overlay_MouseMove(captured, overlay, ev);
                overlay.MouseLeftButtonUp += (s, ev) => Overlay_MouseLeftButtonUp(captured, overlay, ev);
                overlay.MouseRightButtonUp += (s, ev) => Overlay_MouseRightButtonUp(captured, overlay, ev);

                var inner = new Grid { Width = w, Height = h, Background = Brushes.White };
                inner.Children.Add(placeholder);
                inner.Children.Add(img);
                inner.Children.Add(overlay);

                var frame = new Border
                {
                    Background = Brushes.White,
                    BorderBrush = (Brush)Application.Current.Resources["PageBorderColor"],
                    BorderThickness = new Thickness(1),
                    Margin = new Thickness(10, 0, 10, 0),
                    Child = inner,
                };

                rowPanel.Children.Add(frame);
                _pageSlots[pageNum] = new PageSlot
                {
                    PageNumber = pageNum,
                    Frame = frame,
                    Image = img,
                    OverlayCanvas = overlay,
                    Placeholder = placeholder,
                    RowPanel = rowPanel,
                    LogicalWidth = w,
                    LogicalHeight = h,
                    RenderedKey = cachedBmp != null ? renderKey : null,
                };
            }

            PagesContainer.Children.Add(rowPanel);
        }

        RedrawAllPageOverlays();
        UpdateActiveHighlights();
        SyncToolbarState();

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            ViewportScroll.UpdateLayout();
            ViewportScroll.ScrollToHorizontalOffset(ViewportScroll.ScrollableWidth / 2.0);
            if (scrollToPage.HasValue && _layoutMode == PageLayoutMode.Continuous)
            {
                ScrollToPageWidget(scrollToPage.Value);
            }
            _ = RenderVisiblePagesAsync();
        });
    }

    // ---- Page Overlay Rendering (Highlights, Search Matches, Selection & Live Drag) ----

    private void RedrawAllPageOverlays()
    {
        foreach (var slot in _pageSlots.Values)
        {
            RedrawPageOverlay(slot);
        }
    }

    private void RedrawPageOverlay(PageSlot slot)
    {
        var canvas = slot.OverlayCanvas;
        canvas.Children.Clear();

        double w = slot.LogicalWidth;
        double h = slot.LogicalHeight;

        // 1. User highlights
        foreach (var hl in _highlights)
        {
            if (hl.PageNumber != slot.PageNumber) continue;
            var fill = new SolidColorBrush(GetHighlightFillColor(hl.Color));
            foreach (var r in hl.Rects)
            {
                var rot = RotateRectForward(r, _rotation);
                AddOverlayRect(canvas, rot.X * w, rot.Y * h, rot.W * w, rot.H * h, fill, null, 0);
            }
        }

        // 2. Search matches
        var matchFill = new SolidColorBrush(Color.FromArgb(115, 250, 204, 21));
        var matchStroke = new SolidColorBrush(Color.FromArgb(170, 202, 138, 4));
        var activeFill = new SolidColorBrush(Color.FromArgb(135, 249, 115, 22));
        var activeStroke = new SolidColorBrush(Color.FromRgb(234, 88, 12));

        for (int i = 0; i < _searchMatches.Count; i++)
        {
            var m = _searchMatches[i];
            if (m.PageNumber != slot.PageNumber) continue;
            bool isCurrent = i == _activeMatchIndex;
            foreach (var r in m.Rects)
            {
                var rot = RotateRectForward(r, _rotation);
                AddOverlayRect(
                    canvas,
                    rot.X * w,
                    rot.Y * h,
                    rot.W * w,
                    rot.H * h,
                    isCurrent ? activeFill : matchFill,
                    isCurrent ? activeStroke : matchStroke,
                    isCurrent ? 1.8 : 1.0);
            }
        }

        // 3. Active cursor text/table selection
        if (_selectedPage == slot.PageNumber && _selectedRects.Count > 0)
        {
            var selFill = new SolidColorBrush(Color.FromArgb(78, 37, 99, 235));
            foreach (var r in _selectedRects)
            {
                var rot = RotateRectForward(r, _rotation);
                AddOverlayRect(canvas, rot.X * w, rot.Y * h, rot.W * w, rot.H * h, selFill, null, 0);
            }
        }

        // 4. Live drag preview box (Alt+Drag table-column box selection)
        if (_isDragging && _dragPageNumber == slot.PageNumber && _isBoxSelecting)
        {
            double left = Math.Min(_dragStart.X, _dragCurrent.X);
            double top = Math.Min(_dragStart.Y, _dragCurrent.Y);
            double rw = Math.Abs(_dragCurrent.X - _dragStart.X);
            double rh = Math.Abs(_dragCurrent.Y - _dragStart.Y);
            if (rw >= 2 && rh >= 2)
            {
                var fill = new SolidColorBrush(Color.FromArgb(56, 37, 99, 235));
                var stroke = new SolidColorBrush(Color.FromRgb(37, 99, 235));
                AddOverlayRect(canvas, left, top, rw, rh, fill, stroke, 1.2);
            }
        }
    }

    private static void AddOverlayRect(Canvas canvas, double x, double y, double w, double h, Brush fill, Brush? stroke, double strokeThickness)
    {
        if (w <= 0.5 || h <= 0.5) return;
        var rect = new WpfRectShape
        {
            Width = Math.Max(2, w),
            Height = Math.Max(2, h),
            Fill = fill,
            Stroke = stroke,
            StrokeThickness = strokeThickness,
            RadiusX = 2,
            RadiusY = 2,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(rect, x);
        Canvas.SetTop(rect, y);
        canvas.Children.Add(rect);
    }

    private void ClearSelection()
    {
        _selectedPage = 0;
        _selectedText = string.Empty;
        _selectedRects.Clear();
        _selAnchorGlyph = -1;
    }

    private Point DisplayPointToUnrotatedNorm(Point pt, Canvas overlay)
    {
        double nx = Math.Clamp(pt.X / Math.Max(1.0, overlay.Width), 0.0, 1.0);
        double ny = Math.Clamp(pt.Y / Math.Max(1.0, overlay.Height), 0.0, 1.0);
        var inv = RotateRectInverse(new NormRect(nx, ny, 0, 0), _rotation);
        return new Point(inv.X, inv.Y);
    }

    private int FindNearestGlyphIndex(int pageNum, Point unrotatedPt, bool requireNearText = false)
    {
        if (!_textIndex.TryGetValue(pageNum, out var index) || index.Glyphs.Count == 0)
            return -1;

        int bestIdx = -1;
        double bestScore = double.MaxValue;

        for (int i = 0; i < index.Glyphs.Count; i++)
        {
            var r = index.Glyphs[i].Rect;
            double dx = unrotatedPt.X < r.X ? r.X - unrotatedPt.X : (unrotatedPt.X > r.X + r.W ? unrotatedPt.X - (r.X + r.W) : 0.0);
            double dy = unrotatedPt.Y < r.Y ? r.Y - unrotatedPt.Y : (unrotatedPt.Y > r.Y + r.H ? unrotatedPt.Y - (r.Y + r.H) : 0.0);

            if (requireNearText && (dx > Math.Max(0.015, r.H * 1.1) || dy > Math.Max(0.012, r.H * 0.85)))
                continue;

            // Strongly prefer glyphs on the same visual line as the cursor
            double score = dy * 8.0 + dx;
            if (score < bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }

        return bestIdx;
    }

    private void ApplyGlyphRangeSelection(int pageNum, int idxA, int idxB)
    {
        if (!_textIndex.TryGetValue(pageNum, out var index) || index.Glyphs.Count == 0 || idxA < 0 || idxB < 0)
        {
            ClearSelection();
            return;
        }

        int start = Math.Clamp(Math.Min(idxA, idxB), 0, index.Glyphs.Count - 1);
        int end = Math.Clamp(Math.Max(idxA, idxB), 0, index.Glyphs.Count - 1);

        var sb = new StringBuilder();
        var lineRects = new List<NormRect>();

        int currentLine = -1;
        double minX = 0, minY = 0, maxX = 0, maxY = 0;
        GlyphBox? prevOnLine = null;

        for (int i = start; i <= end; i++)
        {
            var g = index.Glyphs[i];
            if (g.LineIndex != currentLine)
            {
                if (currentLine != -1)
                {
                    lineRects.Add(new NormRect(minX, minY, Math.Max(0.004, maxX - minX), Math.Max(0.008, maxY - minY)));
                    sb.AppendLine();
                }
                currentLine = g.LineIndex;
                minX = g.Rect.X;
                minY = g.Rect.Y;
                maxX = g.Rect.X + g.Rect.W;
                maxY = g.Rect.Y + g.Rect.H;
                prevOnLine = null;
            }
            else
            {
                minX = Math.Min(minX, g.Rect.X);
                minY = Math.Min(minY, g.Rect.Y);
                maxX = Math.Max(maxX, g.Rect.X + g.Rect.W);
                maxY = Math.Max(maxY, g.Rect.Y + g.Rect.H);
            }

            if (prevOnLine.HasValue)
            {
                var pr = prevOnLine.Value.Rect;
                double gap = g.Rect.X - (pr.X + pr.W);
                double refH = Math.Max(pr.H, g.Rect.H);
                if (gap > refH * 1.35)
                    sb.Append('\t'); // Preserve table column separation
                else if (gap > refH * 0.25 && !string.IsNullOrWhiteSpace(g.Text))
                    sb.Append(' ');
            }

            sb.Append(g.Text);
            prevOnLine = g;
        }

        if (currentLine != -1)
        {
            lineRects.Add(new NormRect(minX, minY, Math.Max(0.004, maxX - minX), Math.Max(0.008, maxY - minY)));
        }

        _selectedPage = pageNum;
        _selectedText = sb.ToString().Trim();
        _selectedRects.Clear();
        _selectedRects.AddRange(lineRects);
    }

    private static bool IsWordChar(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        char c = s[0];
        return char.IsLetterOrDigit(c) || c == '_';
    }

    private void SelectWordOrLineAt(int pageNum, int glyphIdx, bool wholeLine)
    {
        if (!_textIndex.TryGetValue(pageNum, out var index) || glyphIdx < 0 || glyphIdx >= index.Glyphs.Count)
            return;

        int lineIdx = index.Glyphs[glyphIdx].LineIndex;
        int start = glyphIdx;
        int end = glyphIdx;

        if (wholeLine)
        {
            while (start > 0 && index.Glyphs[start - 1].LineIndex == lineIdx) start--;
            while (end + 1 < index.Glyphs.Count && index.Glyphs[end + 1].LineIndex == lineIdx) end++;
        }
        else
        {
            bool targetWord = IsWordChar(index.Glyphs[glyphIdx].Text);
            while (start > 0 && index.Glyphs[start - 1].LineIndex == lineIdx)
            {
                var prev = index.Glyphs[start - 1];
                var curr = index.Glyphs[start];
                double gap = curr.Rect.X - (prev.Rect.X + prev.Rect.W);
                if (gap > Math.Max(prev.Rect.H, curr.Rect.H) * 0.3 || IsWordChar(prev.Text) != targetWord) break;
                start--;
            }
            while (end + 1 < index.Glyphs.Count && index.Glyphs[end + 1].LineIndex == lineIdx)
            {
                var curr = index.Glyphs[end];
                var next = index.Glyphs[end + 1];
                double gap = next.Rect.X - (curr.Rect.X + curr.Rect.W);
                if (gap > Math.Max(curr.Rect.H, next.Rect.H) * 0.3 || IsWordChar(next.Text) != targetWord) break;
                end++;
            }
        }

        ApplyGlyphRangeSelection(pageNum, start, end);
        RedrawAllPageOverlays();
    }

    private void Overlay_MouseLeftButtonDown(int pageNum, Canvas overlay, MouseButtonEventArgs e)
    {
        Keyboard.ClearFocus();
        SetActivePageOnly(pageNum);
        Point pt = e.GetPosition(overlay);

        // Double-click selects word; triple-click selects entire line
        Point unrotPt = DisplayPointToUnrotatedNorm(pt, overlay);
        if (e.ClickCount == 2 || e.ClickCount == 3)
        {
            int hit = FindNearestGlyphIndex(pageNum, unrotPt, requireNearText: true);
            if (hit >= 0)
            {
                SelectWordOrLineAt(pageNum, hit, wholeLine: e.ClickCount == 3);
                e.Handled = true;
                return;
            }
        }

        // Alt+Drag enables rectangular table-column selection; regular drag selects text character-by-character
        bool altHeld = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        _isDragging = true;
        _isBoxSelecting = altHeld;
        _dragPageNumber = pageNum;
        _dragStart = pt;
        _dragCurrent = pt;
        ClearSelection();

        if (!altHeld)
        {
            _selAnchorGlyph = FindNearestGlyphIndex(pageNum, unrotPt, requireNearText: false);
        }

        RedrawAllPageOverlays();
        overlay.CaptureMouse();
        e.Handled = true;
    }

    private void Overlay_MouseMove(int pageNum, Canvas overlay, MouseEventArgs e)
    {
        Point pt = e.GetPosition(overlay);

        if (!_isDragging)
        {
            Point hoverNorm = DisplayPointToUnrotatedNorm(pt, overlay);
            bool overText = FindNearestGlyphIndex(pageNum, hoverNorm, requireNearText: true) >= 0;
            overlay.Cursor = overText ? Cursors.IBeam : Cursors.Arrow;
            return;
        }

        if (_dragPageNumber != pageNum) return;

        _dragCurrent = new Point(
            Math.Clamp(pt.X, 0, overlay.Width),
            Math.Clamp(pt.Y, 0, overlay.Height));

        if (!_isBoxSelecting && _selAnchorGlyph >= 0)
        {
            if ((_dragCurrent - _dragStart).Length >= 3.0)
            {
                Point currNorm = DisplayPointToUnrotatedNorm(_dragCurrent, overlay);
                int focusIdx = FindNearestGlyphIndex(pageNum, currNorm, requireNearText: false);
                if (focusIdx >= 0)
                {
                    ApplyGlyphRangeSelection(pageNum, _selAnchorGlyph, focusIdx);
                }
            }
        }

        if (_pageSlots.TryGetValue(pageNum, out var slot))
        {
            RedrawPageOverlay(slot);
        }
    }

    private void Overlay_MouseLeftButtonUp(int pageNum, Canvas overlay, MouseButtonEventArgs e)
    {
        if (!_isDragging || _dragPageNumber != pageNum) return;
        _isDragging = false;
        if (overlay.IsMouseCaptured) overlay.ReleaseMouseCapture();

        double left = Math.Min(_dragStart.X, _dragCurrent.X);
        double top = Math.Min(_dragStart.Y, _dragCurrent.Y);
        double rw = Math.Abs(_dragCurrent.X - _dragStart.X);
        double rh = Math.Abs(_dragCurrent.Y - _dragStart.Y);

        if (_isBoxSelecting)
        {
            _isBoxSelecting = false;
            if (rw >= 6 && rh >= 6)
            {
                var displayNorm = new NormRect(
                    left / Math.Max(1.0, overlay.Width),
                    top / Math.Max(1.0, overlay.Height),
                    rw / Math.Max(1.0, overlay.Width),
                    rh / Math.Max(1.0, overlay.Height));
                var unrotated = RotateRectInverse(displayNorm, _rotation);
                var (text, lineRects) = ExtractSelectionFromRect(pageNum, unrotated);
                _selectedPage = pageNum;
                _selectedText = text;
                _selectedRects.Clear();
                if (lineRects.Count > 0) _selectedRects.AddRange(lineRects);
            }
            RedrawAllPageOverlays();
            return;
        }

        // Regular I-beam text cursor release
        if ((_dragCurrent - _dragStart).Length < 3.0)
        {
            ClearSelection();
        }
        RedrawAllPageOverlays();
    }

    private (string Text, List<NormRect> LineRects) ExtractSelectionFromRect(int pageNum, NormRect box)
    {
        var rects = new List<NormRect>();
        if (!_textIndex.TryGetValue(pageNum, out var index) || index.Glyphs.Count == 0)
            return (string.Empty, rects);

        var picked = new List<GlyphBox>();
        foreach (var g in index.Glyphs)
        {
            double cx = g.Rect.X + g.Rect.W * 0.5;
            double cy = g.Rect.Y + g.Rect.H * 0.5;
            if (cx >= box.X && cx <= box.X + box.W && cy >= box.Y && cy <= box.Y + box.H)
            {
                picked.Add(g);
            }
        }

        if (picked.Count == 0) return (string.Empty, rects);

        var grouped = picked.GroupBy(g => g.LineIndex).OrderBy(grp => grp.Key).ToList();
        var sb = new StringBuilder();
        for (int li = 0; li < grouped.Count; li++)
        {
            var line = grouped[li].OrderBy(g => g.Rect.X).ToList();
            if (li > 0) sb.AppendLine();

            double minX = line[0].Rect.X;
            double minY = line.Min(g => g.Rect.Y);
            double maxX = line.Max(g => g.Rect.X + g.Rect.W);
            double maxY = line.Max(g => g.Rect.Y + g.Rect.H);
            rects.Add(new NormRect(minX, minY, Math.Max(0.004, maxX - minX), Math.Max(0.008, maxY - minY)));

            for (int i = 0; i < line.Count; i++)
            {
                if (i > 0)
                {
                    var prev = line[i - 1].Rect;
                    var curr = line[i].Rect;
                    double gap = curr.X - (prev.X + prev.W);
                    double refH = Math.Max(prev.H, curr.H);
                    if (gap > refH * 1.35)
                        sb.Append('\t');
                    else if (gap > refH * 0.25 && !string.IsNullOrWhiteSpace(line[i].Text))
                        sb.Append(' ');
                }
                sb.Append(line[i].Text);
            }
        }

        return (sb.ToString().Trim(), rects);
    }

    private void Overlay_MouseRightButtonUp(int pageNum, Canvas overlay, MouseButtonEventArgs e)
    {
        SetActivePageOnly(pageNum);
        Point pt = e.GetPosition(overlay);
        double nx = pt.X / Math.Max(1.0, overlay.Width);
        double ny = pt.Y / Math.Max(1.0, overlay.Height);

        string? clickedHighlightId = null;
        for (int i = _highlights.Count - 1; i >= 0; i--)
        {
            var hl = _highlights[i];
            if (hl.PageNumber != pageNum) continue;
            foreach (var r in hl.Rects)
            {
                var rot = RotateRectForward(r, _rotation);
                if (nx >= rot.X && nx <= rot.X + rot.W && ny >= rot.Y && ny <= rot.Y + rot.H)
                {
                    clickedHighlightId = hl.Id;
                    break;
                }
            }
            if (clickedHighlightId != null) break;
        }

        int pageHighlightCount = _highlights.Count(h => h.PageNumber == pageNum);
        bool hasSelectedText = !string.IsNullOrEmpty(_selectedText);
        bool hasSelectionOnPage = _selectedPage == pageNum && _selectedRects.Count > 0;

        var menu = new ContextMenu();

        var copyItem = new MenuItem { Header = "Copy (Ctrl+C)", IsEnabled = hasSelectedText };
        copyItem.Click += (_, _) => CopySelectedText();
        menu.Items.Add(copyItem);

        var hlSelItem = new MenuItem { Header = "Highlight Selection", IsEnabled = hasSelectionOnPage };
        hlSelItem.Click += (_, _) =>
        {
            if (_selectedPage == pageNum && _selectedRects.Count > 0)
            {
                _highlights.Add(new PageHighlight
                {
                    Id = Guid.NewGuid().ToString("N"),
                    PageNumber = pageNum,
                    Color = _highlightColor,
                    Rects = [.. _selectedRects],
                });
                ClearSelection();
                RedrawAllPageOverlays();
            }
        };
        menu.Items.Add(hlSelItem);

        if (clickedHighlightId != null)
        {
            string targetId = clickedHighlightId;
            var remItem = new MenuItem { Header = "Remove Highlight" };
            remItem.Click += (_, _) =>
            {
                _highlights.RemoveAll(h => h.Id == targetId);
                RedrawAllPageOverlays();
            };
            menu.Items.Add(remItem);
        }

        if (pageHighlightCount > 0)
        {
            var clearPageItem = new MenuItem { Header = $"Clear Page Highlights ({pageHighlightCount})" };
            clearPageItem.Click += (_, _) =>
            {
                _highlights.RemoveAll(h => h.PageNumber == pageNum);
                RedrawAllPageOverlays();
            };
            menu.Items.Add(clearPageItem);
        }

        menu.Items.Add(new Separator());

        var copyShotItem = new MenuItem { Header = "Copy Whole Page Screenshot" };
        copyShotItem.Click += async (_, _) => await CopyWholePageScreenshotAsync(pageNum);
        menu.Items.Add(copyShotItem);

        var saveShotItem = new MenuItem { Header = "Save Whole Page Screenshot (.png)..." };
        saveShotItem.Click += async (_, _) => await SaveWholePageScreenshotAsync(pageNum);
        menu.Items.Add(saveShotItem);

        var saveFileShotItem = new MenuItem { Header = "Save Whole File Screenshot (Folder)..." };
        saveFileShotItem.Click += async (_, _) => await SaveWholeFileScreenshotAsync();
        menu.Items.Add(saveFileShotItem);

        menu.PlacementTarget = overlay;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void CopySelectedText()
    {
        if (string.IsNullOrEmpty(_selectedText)) return;
        try
        {
            Clipboard.SetText(_selectedText);
            ShowToast("Copied text to clipboard");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not copy text:\n{ex.Message}", "Just a PDF Reader", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task<BitmapSource> RenderWholePageWithHighlightsAsync(int pageNumber)
    {
        if (_pdfDoc == null) throw new InvalidOperationException("No document loaded.");
        using WinPdf.PdfPage page = _pdfDoc.GetPage((uint)(pageNumber - 1));
        bool sideways = _rotation is 90 or 270;
        double baseW = sideways ? page.Size.Height : page.Size.Width;
        double baseH = sideways ? page.Size.Width : page.Size.Height;
        double targetW = Math.Round(baseW * 2.2);
        double targetH = Math.Round(baseH * 2.2);

        BitmapSource rawBmp = await RenderPdfPageBitmapAsync(pageNumber, targetW, targetH, _rotation);
        var pageHighlights = _highlights.Where(h => h.PageNumber == pageNumber).ToList();
        if (pageHighlights.Count == 0) return rawBmp;

        int pxW = rawBmp.PixelWidth;
        int pxH = rawBmp.PixelHeight;
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawImage(rawBmp, new Rect(0, 0, pxW, pxH));
            foreach (var hl in pageHighlights)
            {
                var brush = new SolidColorBrush(GetHighlightFillColor(hl.Color));
                foreach (var r in hl.Rects)
                {
                    var rot = RotateRectForward(r, _rotation);
                    dc.DrawRectangle(brush, null, new Rect(rot.X * pxW, rot.Y * pxH, rot.W * pxW, rot.H * pxH));
                }
            }
        }

        var composed = new RenderTargetBitmap(pxW, pxH, 96, 96, PixelFormats.Pbgra32);
        composed.Render(visual);
        composed.Freeze();
        return composed;
    }

    private async Task CopyWholePageScreenshotAsync(int pageNumber)
    {
        try
        {
            BitmapSource bmp = await RenderWholePageWithHighlightsAsync(pageNumber);
            Clipboard.SetImage(bmp);
            ShowToast($"Page {pageNumber} screenshot copied to clipboard");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Screenshot failed:\n{ex.Message}", "Just a PDF Reader", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task SaveWholePageScreenshotAsync(int pageNumber)
    {
        try
        {
            string baseName = IoPath.GetFileNameWithoutExtension(_fileName);
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Save Whole Page Screenshot",
                Filter = "PNG Image (*.png)|*.png",
                FileName = $"{(string.IsNullOrEmpty(baseName) ? "document" : baseName)}-page-{pageNumber}.png",
            };
            if (dlg.ShowDialog(this) != true) return;

            BitmapSource bmp = await RenderWholePageWithHighlightsAsync(pageNumber);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            await using var fs = File.Create(dlg.FileName);
            encoder.Save(fs);
            ShowToast($"Saved Page {pageNumber} screenshot");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not save screenshot:\n{ex.Message}", "Just a PDF Reader", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task SaveWholeFileScreenshotAsync()
    {
        if (_pdfDoc == null || _pageCount <= 0) return;

        try
        {
            string initialDir = !string.IsNullOrEmpty(_currentFilePath)
                ? IoPath.GetDirectoryName(_currentFilePath) ?? string.Empty
                : string.Empty;
            if (string.IsNullOrEmpty(initialDir) || !Directory.Exists(initialDir))
            {
                initialDir = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            }

            var dlg = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Select Destination Folder for Page Screenshots",
                InitialDirectory = initialDir,
                Multiselect = false,
            };
            if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FolderName)) return;

            string destFolder = dlg.FolderName;
            Directory.CreateDirectory(destFolder);

            string rawBase = IoPath.GetFileNameWithoutExtension(_fileName);
            string baseName = string.IsNullOrWhiteSpace(rawBase) ? "document" : rawBase;
            foreach (char invalid in IoPath.GetInvalidFileNameChars())
            {
                baseName = baseName.Replace(invalid, '_');
            }

            int digits = Math.Max(2, _pageCount.ToString().Length);
            string padFormat = new string('0', digits);

            for (int p = 1; p <= _pageCount; p++)
            {
                ShowToast($"Saving page {p}/{_pageCount}...");
                BitmapSource bmp = await RenderWholePageWithHighlightsAsync(p);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bmp));
                string outPath = IoPath.Combine(destFolder, $"{baseName}-page-{p.ToString(padFormat)}.png");
                await using var fs = File.Create(outPath);
                encoder.Save(fs);
            }

            string folderLabel = IoPath.GetFileName(destFolder.TrimEnd(IoPath.DirectorySeparatorChar, IoPath.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(folderLabel)) folderLabel = destFolder;
            ShowToast($"Saved {_pageCount} page screenshots to {folderLabel}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not save whole file screenshots:\n{ex.Message}", "Just a PDF Reader", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ---- Top Menu Find Text Logic ----

    private void ExecuteSearch(bool jumpToFirst)
    {
        _searchMatches.Clear();
        _activeMatchIndex = -1;

        string query = SearchInput.Text.Trim();
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchInput.Text) ? Visibility.Visible : Visibility.Collapsed;
        SearchNavPanel.Visibility = string.IsNullOrEmpty(query) ? Visibility.Collapsed : Visibility.Visible;

        if (string.IsNullOrEmpty(query) || _pdfDoc == null)
        {
            SearchCountText.Text = "0/0";
            RedrawAllPageOverlays();
            return;
        }

        for (int p = 1; p <= _pageCount; p++)
        {
            if (!_textIndex.TryGetValue(p, out var idx) || string.IsNullOrEmpty(idx.FullText))
                continue;

            int pos = 0;
            while (pos < idx.FullText.Length)
            {
                int found = idx.FullText.IndexOf(query, pos, StringComparison.OrdinalIgnoreCase);
                if (found < 0) break;

                var matchRects = ComputeRectsForCharRange(idx, found, query.Length);
                if (matchRects.Count > 0)
                {
                    _searchMatches.Add(new SearchMatch { PageNumber = p, Rects = matchRects });
                }
                pos = found + Math.Max(1, query.Length);
            }
        }

        if (_searchMatches.Count > 0)
        {
            _activeMatchIndex = 0;
            SearchCountText.Text = $"1/{_searchMatches.Count}";
            BtnFindPrev.IsEnabled = true;
            BtnFindNext.IsEnabled = true;
            if (jumpToFirst) NavigateToSearchMatch(0);
            else RedrawAllPageOverlays();
        }
        else
        {
            SearchCountText.Text = "0/0";
            BtnFindPrev.IsEnabled = false;
            BtnFindNext.IsEnabled = false;
            RedrawAllPageOverlays();
        }
    }

    private static List<NormRect> ComputeRectsForCharRange(PageTextIndex idx, int start, int length)
    {
        var glyphs = new List<GlyphBox>();
        int end = Math.Min(idx.CharToGlyph.Count, start + length);
        int lastGlyphIdx = -1;
        for (int i = start; i < end; i++)
        {
            int gIdx = idx.CharToGlyph[i];
            if (gIdx >= 0 && gIdx != lastGlyphIdx && gIdx < idx.Glyphs.Count)
            {
                glyphs.Add(idx.Glyphs[gIdx]);
                lastGlyphIdx = gIdx;
            }
        }
        if (glyphs.Count == 0) return [];

        // Group into line boxes so multi-line matches stay crisp
        var rects = new List<NormRect>();
        var currentLine = new List<GlyphBox> { glyphs[0] };
        for (int i = 1; i < glyphs.Count; i++)
        {
            var prev = currentLine[^1].Rect;
            var curr = glyphs[i].Rect;
            double dy = Math.Abs((curr.Y + curr.H * 0.5) - (prev.Y + prev.H * 0.5));
            if (dy > Math.Max(prev.H, curr.H) * 0.7)
            {
                rects.Add(UnionGlyphRects(currentLine));
                currentLine.Clear();
            }
            currentLine.Add(glyphs[i]);
        }
        rects.Add(UnionGlyphRects(currentLine));
        return rects;
    }

    private static NormRect UnionGlyphRects(List<GlyphBox> group)
    {
        double minX = group.Min(g => g.Rect.X);
        double minY = group.Min(g => g.Rect.Y);
        double maxX = group.Max(g => g.Rect.X + g.Rect.W);
        double maxY = group.Max(g => g.Rect.Y + g.Rect.H);
        return new NormRect(minX, minY, Math.Max(0.008, maxX - minX), Math.Max(0.012, maxY - minY));
    }

    private void NavigateToSearchMatch(int index)
    {
        if (_searchMatches.Count == 0) return;
        _activeMatchIndex = ((index % _searchMatches.Count) + _searchMatches.Count) % _searchMatches.Count;
        SearchCountText.Text = $"{_activeMatchIndex + 1}/{_searchMatches.Count}";
        var match = _searchMatches[_activeMatchIndex];
        JumpToPage(match.PageNumber);
        RedrawAllPageOverlays();

        if (_layoutMode == PageLayoutMode.Continuous && _pageSlots.TryGetValue(match.PageNumber, out var slot) && match.Rects.Count > 0)
        {
            var rot = RotateRectForward(match.Rects[0], _rotation);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (!PagesContainer.IsAncestorOf(slot.RowPanel)) return;
                Point pos = slot.RowPanel.TransformToAncestor(PagesContainer).Transform(new Point(0, 0));
                double matchY = pos.Y + rot.Y * slot.LogicalHeight;
                double targetScroll = Math.Max(0, matchY - ViewportScroll.ViewportHeight * 0.35);
                _programmaticScroll = true;
                ViewportScroll.ScrollToVerticalOffset(targetScroll);
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () => _programmaticScroll = false);
            });
        }
    }

    private async Task<BitmapSource> RenderPdfPageBitmapAsync(
        int pageNumber,
        double targetWidth,
        double targetHeight,
        int rotationDeg,
        CancellationToken token = default,
        bool useCache = false,
        double maxDimension = 0)
    {
        var (pxW, pxH) = ComputeClampedRenderSize(targetWidth, targetHeight, maxDimension);
        var cacheKey = new RenderCacheKey(pageNumber, pxW, pxH, rotationDeg);
        if (useCache)
        {
            BitmapSource? cached = TryGetCachedPage(cacheKey);
            if (cached != null) return cached;
        }

        PdfRenderPool? pool = _renderPool;
        if (pool == null) throw new InvalidOperationException("No document loaded.");

        BitmapSource result = await Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            WinPdf.PdfDocument workerDoc = await pool.RentAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                if (useCache)
                {
                    BitmapSource? cachedInside = TryGetCachedPage(cacheKey);
                    if (cachedInside != null) return cachedInside;
                }

                using WinPdf.PdfPage page = workerDoc.GetPage((uint)(pageNumber - 1));
                bool sideways = rotationDeg is 90 or 270;
                uint destW = (uint)Math.Max(1, sideways ? pxH : pxW);
                uint destH = (uint)Math.Max(1, sideways ? pxW : pxH);

                var options = new WinPdf.PdfPageRenderOptions
                {
                    DestinationWidth = destW,
                    DestinationHeight = destH,
                    BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255),
                    BitmapEncoderId = WinBitmapEncoder.BmpEncoderId,
                };

                using var winStream = new InMemoryRandomAccessStream();
                await page.RenderToStreamAsync(winStream, options).AsTask(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                winStream.Seek(0);

                using Stream netStream = winStream.AsStreamForRead();
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = netStream;
                bmp.EndInit();
                bmp.Freeze();

                BitmapSource finalBmp = bmp;
                if (rotationDeg != 0)
                {
                    var rotated = new TransformedBitmap(bmp, new RotateTransform(rotationDeg));
                    rotated.Freeze();
                    finalBmp = rotated;
                }

                if (useCache)
                {
                    StoreCachedPage(cacheKey, finalBmp);
                }

                return finalBmp;
            }
            finally
            {
                pool.Return(workerDoc);
            }
        }, token).ConfigureAwait(false);

        return result;
    }

    private async Task RenderVisiblePagesAsync()
    {
        if (_pdfDoc == null || _renderPool == null) return;
        var token = _renderCts?.Token ?? CancellationToken.None;
        double dpiScale = GetEffectiveDpiScale();
        int rotation = _rotation;
        string key = $"{_zoom:F3}:{rotation}";
        double viewTop = ViewportScroll.VerticalOffset - 700;
        double viewBottom = ViewportScroll.VerticalOffset + ViewportScroll.ViewportHeight + 700;
        double viewMid = ViewportScroll.VerticalOffset + ViewportScroll.ViewportHeight * 0.5;

        var candidates = new List<(PageSlot Slot, double Dist)>();
        foreach (var slot in _pageSlots.Values)
        {
            if (token.IsCancellationRequested || slot.RenderedKey == key || slot.RenderingKey == key) continue;
            if (!PagesContainer.IsAncestorOf(slot.RowPanel)) continue;

            Point pos = slot.RowPanel.TransformToAncestor(PagesContainer).Transform(new Point(0, 0));
            double top = pos.Y;
            double bot = top + slot.LogicalHeight;
            if (bot < viewTop || top > viewBottom) continue;

            double slotMid = (top + bot) * 0.5;
            candidates.Add((slot, Math.Abs(slotMid - viewMid)));
        }

        // Queue pages closest to viewport center first; the 2-3 worker pool renders them in parallel
        candidates.Sort((a, b) => a.Dist.CompareTo(b.Dist));

        if (candidates.Count > 0)
        {
            Interlocked.Increment(ref _viewportRenderPending);
            try
            {
                var tasks = new List<Task>(candidates.Count);
                foreach (var (slot, _) in candidates)
                {
                    if (token.IsCancellationRequested || slot.RenderedKey == key || slot.RenderingKey == key) continue;
                    slot.RenderingKey = key;

                    PageSlot capturedSlot = slot;
                    tasks.Add(RenderSingleSlotAsync(capturedSlot));
                }

                if (tasks.Count > 0)
                {
                    await Task.WhenAll(tasks);
                }

                async Task RenderSingleSlotAsync(PageSlot targetSlot)
                {
                    try
                    {
                        BitmapSource bmp = await RenderPdfPageBitmapAsync(
                            targetSlot.PageNumber,
                            targetSlot.LogicalWidth * dpiScale,
                            targetSlot.LogicalHeight * dpiScale,
                            rotation,
                            token,
                            useCache: true,
                            maxDimension: MaxViewportRenderDimension);

                        if (token.IsCancellationRequested) return;
                        targetSlot.Image.Source = bmp;
                        targetSlot.Placeholder.Visibility = Visibility.Collapsed;
                        targetSlot.RenderedKey = key;
                    }
                    catch (OperationCanceledException)
                    {
                        // Cancelled by newer zoom/page change
                    }
                    catch
                    {
                        // Ignore transient resize races
                    }
                    finally
                    {
                        if (targetSlot.RenderingKey == key) targetSlot.RenderingKey = null;
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref _viewportRenderPending);
            }
        }

        if (!token.IsCancellationRequested)
        {
            _ = PrefetchAdjacentPagesAsync(token, dpiScale);
            if (_sidebarOpen) _thumbRenderTimer.Start();
        }
    }

    private async Task PrefetchAdjacentPagesAsync(CancellationToken token, double dpiScale)
    {
        if (_pdfDoc == null || _renderPool == null || _pageCount <= 1) return;

        var toPrefetch = new List<int>();
        if (_layoutMode == PageLayoutMode.Continuous)
        {
            if (_currentPage + 1 <= _pageCount) toPrefetch.Add(_currentPage + 1);
            if (_currentPage - 1 >= 1) toPrefetch.Add(_currentPage - 1);
        }
        else
        {
            int next = GetNextPageForLayout();
            if (next != _currentPage)
            {
                toPrefetch.Add(next);
                if (_layoutMode is PageLayoutMode.Facing or PageLayoutMode.Book && next + 1 <= _pageCount)
                    toPrefetch.Add(next + 1);
            }

            int prev = GetPrevPageForLayout();
            if (prev != _currentPage)
            {
                toPrefetch.Add(prev);
                if (_layoutMode is PageLayoutMode.Facing or PageLayoutMode.Book && prev + 1 <= _pageCount && prev + 1 != _currentPage)
                    toPrefetch.Add(prev + 1);
            }
        }

        bool sideways = _rotation is 90 or 270;
        double zoom = _zoom;
        int rotation = _rotation;

        var tasks = new List<Task>();
        foreach (int pageNum in toPrefetch.Distinct())
        {
            if (token.IsCancellationRequested || Volatile.Read(ref _viewportRenderPending) > 0) return;

            Size pageSize = GetPageSize(pageNum);
            double w = Math.Max(40, Math.Round((sideways ? pageSize.Height : pageSize.Width) * zoom));
            double h = Math.Max(40, Math.Round((sideways ? pageSize.Width : pageSize.Height) * zoom));

            int capturedPage = pageNum;
            tasks.Add(Task.Run(async () =>
            {
                if (token.IsCancellationRequested || Volatile.Read(ref _viewportRenderPending) > 0) return;
                try
                {
                    await RenderPdfPageBitmapAsync(
                        capturedPage,
                        w * dpiScale,
                        h * dpiScale,
                        rotation,
                        token,
                        useCache: true,
                        maxDimension: MaxViewportRenderDimension).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore prefetch cancellation or transient errors
                }
            }, token));
        }

        if (tasks.Count > 0)
        {
            await Task.WhenAll(tasks);
        }
    }

    private async Task RenderVisibleThumbnailsAsync()
    {
        if (_pdfDoc == null || _renderPool == null || !_sidebarOpen) return;
        if (Volatile.Read(ref _viewportRenderPending) > 0)
        {
            _thumbRenderTimer.Start();
            return;
        }

        var token = _thumbRenderCts?.Token ?? CancellationToken.None;
        double viewTop = ThumbScroll.VerticalOffset - 260;
        double viewBottom = ThumbScroll.VerticalOffset + ThumbScroll.ViewportHeight + 260;
        bool sideways = _rotation is 90 or 270;
        int rotation = _rotation;

        var visibleThumbs = new List<(ThumbSlot Slot, double Tw, double Th)>();
        foreach (var slot in _thumbSlots.Values)
        {
            if (token.IsCancellationRequested) return;
            if (slot.Rendered || slot.Rendering) continue;
            if (!ThumbContainer.IsAncestorOf(slot.Card)) continue;

            Point pos = slot.Card.TransformToAncestor(ThumbContainer).Transform(new Point(0, 0));
            if (pos.Y + 180 < viewTop || pos.Y > viewBottom) continue;

            Size pageSize = GetPageSize(slot.PageNumber);
            double pw = sideways ? pageSize.Height : pageSize.Width;
            double ph = sideways ? pageSize.Width : pageSize.Height;
            double scale = 148.0 / Math.Max(pw, ph);
            slot.Rendering = true;
            visibleThumbs.Add((slot, pw * scale, ph * scale));
        }

        if (visibleThumbs.Count == 0) return;

        using var thumbGate = new SemaphoreSlim(Math.Min(2, RenderWorkerCount));
        var tasks = visibleThumbs.Select(async item =>
        {
            try
            {
                await thumbGate.WaitAsync(token);
                try
                {
                    if (token.IsCancellationRequested) return;
                    if (Volatile.Read(ref _viewportRenderPending) > 0)
                    {
                        _thumbRenderTimer.Start();
                        return;
                    }

                    BitmapSource bmp = await RenderPdfPageBitmapAsync(
                        item.Slot.PageNumber,
                        item.Tw,
                        item.Th,
                        rotation,
                        token,
                        useCache: false);
                    if (token.IsCancellationRequested) return;

                    item.Slot.Image.Width = item.Tw;
                    item.Slot.Image.Height = item.Th;
                    item.Slot.Image.Source = bmp;
                    item.Slot.ImageBorder.MinWidth = 0;
                    item.Slot.ImageBorder.MinHeight = 0;
                    item.Slot.Rendered = true;
                }
                finally
                {
                    thumbGate.Release();
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled
            }
            catch
            {
                // Ignore transient errors
            }
            finally
            {
                item.Slot.Rendering = false;
            }
        }).ToList();

        await Task.WhenAll(tasks);
    }

    private void UpdateActiveHighlights()
    {
        var activeBg = (Brush)Application.Current.Resources["ActiveBg"];
        var activeFg = (Brush)Application.Current.Resources["ActiveFg"];
        var accent = (Brush)Application.Current.Resources["AccentBrush"];
        var pageBorder = (Brush)Application.Current.Resources["PageBorderColor"];
        var textMuted = (Brush)Application.Current.Resources["TextMuted"];

        foreach (var slot in _pageSlots.Values)
        {
            bool active = slot.PageNumber == _currentPage;
            slot.Frame.BorderBrush = active ? accent : pageBorder;
        }

        foreach (var slot in _thumbSlots.Values)
        {
            bool active = slot.PageNumber == _currentPage;
            slot.Card.Background = active ? activeBg : Brushes.Transparent;
            slot.ImageBorder.BorderBrush = active ? accent : pageBorder;
            slot.ImageBorder.BorderThickness = active ? new Thickness(2) : new Thickness(1);
            slot.NumberLabel.Foreground = active ? activeFg : textMuted;
            slot.NumberLabel.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
        }
    }

    private void SyncToolbarState()
    {
        bool hasDoc = _pdfDoc != null && _pageCount > 0;
        var activeBg = (Brush)Application.Current.Resources["ActiveBg"];
        var activeFg = (Brush)Application.Current.Resources["ActiveFg"];
        var textMuted = (Brush)Application.Current.Resources["TextMuted"];

        PageInput.IsEnabled = hasDoc;
        BtnPrev.IsEnabled = hasDoc && _currentPage > 1;
        BtnNext.IsEnabled = hasDoc && _currentPage < _pageCount;
        BtnZoomOut.IsEnabled = hasDoc;
        BtnZoomMenu.IsEnabled = hasDoc;
        BtnZoomIn.IsEnabled = hasDoc;
        BtnFitWidth.IsEnabled = hasDoc;
        BtnFitPage.IsEnabled = hasDoc;
        BtnRotateCCW.IsEnabled = hasDoc;
        BtnRotateCW.IsEnabled = hasDoc;
        BtnLayoutMenu.IsEnabled = hasDoc;
        SearchInput.IsEnabled = hasDoc;
        BtnPrint.IsEnabled = hasDoc;

        BtnSidebar.Background = _sidebarOpen ? activeBg : Brushes.Transparent;
        BtnSidebar.Foreground = _sidebarOpen ? activeFg : textMuted;

        BtnFitWidth.Background = hasDoc && _fitMode == FitMode.FitWidth ? activeBg : Brushes.Transparent;
        BtnFitWidth.Foreground = hasDoc && _fitMode == FitMode.FitWidth ? activeFg : textMuted;

        BtnFitPage.Background = hasDoc && _fitMode == FitMode.FitPage ? activeBg : Brushes.Transparent;
        BtnFitPage.Foreground = hasDoc && _fitMode == FitMode.FitPage ? activeFg : textMuted;

        ZoomPercentText.Text = $"{(int)Math.Round(_zoom * 100)}%";
        PageInput.Text = hasDoc ? _currentPage.ToString() : "0";
        TotalPagesText.Text = $"/ {_pageCount}";
        ThumbHeaderText.Text = hasDoc ? $"Thumbnails  ·  {_pageCount}" : "Thumbnails";
    }

    private void SetActivePageOnly(int pageNum)
    {
        if (pageNum == _currentPage) return;
        _currentPage = pageNum;
        UpdateActiveHighlights();
        SyncToolbarState();
        if (_thumbSlots.TryGetValue(pageNum, out var thumb))
        {
            thumb.Card.BringIntoView();
        }
    }

    private void ScrollToPageWidget(int pageNum)
    {
        if (!_pageSlots.TryGetValue(pageNum, out var slot)) return;
        if (!PagesContainer.IsAncestorOf(slot.RowPanel)) return;

        _programmaticScroll = true;
        Point pos = slot.RowPanel.TransformToAncestor(PagesContainer).Transform(new Point(0, 0));
        ViewportScroll.ScrollToVerticalOffset(Math.Max(0, pos.Y));
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () => _programmaticScroll = false);
        _viewportRenderTimer.Start();
    }

    private void JumpToPage(int targetPage)
    {
        if (_pdfDoc == null || _pageCount <= 0) return;
        int clamped = Math.Clamp(targetPage, 1, _pageCount);
        _currentPage = clamped;

        if (_layoutMode != PageLayoutMode.Continuous)
        {
            if (_fitMode != FitMode.Custom)
            {
                _zoom = ComputeAutoZoom();
            }
            RebuildViewportPages();
            ViewportScroll.ScrollToVerticalOffset(0);
        }
        else
        {
            UpdateActiveHighlights();
            SyncToolbarState();
            ScrollToPageWidget(clamped);
        }

        if (_thumbSlots.TryGetValue(clamped, out var thumb))
        {
            thumb.Card.BringIntoView();
        }
    }

    private void CommitPageInput()
    {
        if (_pdfDoc == null) return;
        if (int.TryParse(PageInput.Text.Trim(), out int num))
            JumpToPage(num);
        else
            PageInput.Text = _currentPage.ToString();
    }

    private void ApplyTheme(bool dark)
    {
        _darkMode = dark;
        var res = Application.Current.Resources;
        if (dark)
        {
            res["CanvasBg"] = new SolidColorBrush(Color.FromRgb(20, 23, 28));
            res["SurfaceBg"] = new SolidColorBrush(Color.FromRgb(27, 31, 38));
            res["CardBg"] = new SolidColorBrush(Color.FromRgb(27, 31, 38));
            res["InputBg"] = new SolidColorBrush(Color.FromRgb(20, 23, 28));
            res["BorderBrushColor"] = new SolidColorBrush(Color.FromRgb(42, 49, 61));
            res["PageBorderColor"] = new SolidColorBrush(Color.FromRgb(51, 65, 85));
            res["TextPrimary"] = new SolidColorBrush(Color.FromRgb(241, 245, 249));
            res["TextMuted"] = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            res["HoverBg"] = new SolidColorBrush(Color.FromRgb(38, 45, 56));
            res["ActiveBg"] = new SolidColorBrush(Color.FromRgb(30, 58, 95));
            res["ActiveFg"] = new SolidColorBrush(Color.FromRgb(147, 197, 253));
            ThemeIconPath.Data = Geometry.Parse("M12,3 V5 M12,19 V21 M3,12 H5 M19,12 H21 M5.6,5.6 L7,7 M17,17 L18.4,18.4 M5.6,18.4 L7,17 M17,7 L18.4,5.6 M16,12 A4,4 0 1 1 8,12 A4,4 0 1 1 16,12");
        }
        else
        {
            res["CanvasBg"] = new SolidColorBrush(Color.FromRgb(234, 238, 242));
            res["SurfaceBg"] = new SolidColorBrush(Color.FromRgb(248, 250, 252));
            res["CardBg"] = new SolidColorBrush(Color.FromRgb(255, 255, 255));
            res["InputBg"] = new SolidColorBrush(Color.FromRgb(255, 255, 255));
            res["BorderBrushColor"] = new SolidColorBrush(Color.FromRgb(226, 232, 240));
            res["PageBorderColor"] = new SolidColorBrush(Color.FromRgb(203, 213, 225));
            res["TextPrimary"] = new SolidColorBrush(Color.FromRgb(15, 23, 42));
            res["TextMuted"] = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            res["HoverBg"] = new SolidColorBrush(Color.FromRgb(226, 232, 240));
            res["ActiveBg"] = new SolidColorBrush(Color.FromRgb(219, 234, 254));
            res["ActiveFg"] = new SolidColorBrush(Color.FromRgb(29, 78, 216));
            ThemeIconPath.Data = Geometry.Parse("M21,12.8 A9,9 0 1 1 11.2,3 A7,7 0 0 0 21,12.8 Z");
        }
        UpdateActiveHighlights();
        SyncToolbarState();
    }

    // ---- UI Event Handlers ----

    private async void BtnOpen_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Open PDF Document",
            Filter = "PDF Documents (*.pdf)|*.pdf|All Files (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) == true)
        {
            await OpenPdfAsync(dlg.FileName);
        }
    }

    private void BtnSidebar_Click(object sender, RoutedEventArgs e)
    {
        _sidebarOpen = !_sidebarOpen;
        SidebarPanel.Visibility = _sidebarOpen ? Visibility.Visible : Visibility.Collapsed;
        SidebarColumn.Width = _sidebarOpen ? new GridLength(228) : new GridLength(0);
        SavePreferences();
        SyncToolbarState();
        if (_sidebarOpen && _pdfDoc != null)
            _thumbRenderTimer.Start();
        if (_pdfDoc != null && _fitMode != FitMode.Custom)
            _resizeTimer.Start();
    }

    private void BtnPrev_Click(object sender, RoutedEventArgs e)
    {
        int prev = GetPrevPageForLayout();
        if (prev != _currentPage) JumpToPage(prev);
    }

    private void BtnNext_Click(object sender, RoutedEventArgs e)
    {
        int next = GetNextPageForLayout();
        if (next != _currentPage) JumpToPage(next);
    }

    private void PageInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitPageInput();
            ViewportScroll.Focus();
            e.Handled = true;
        }
    }

    private void PageInput_LostFocus(object sender, RoutedEventArgs e) => CommitPageInput();

    private void BtnZoomIn_Click(object sender, RoutedEventArgs e)
    {
        _fitMode = FitMode.Custom;
        _zoom = ZoomPresets.FirstOrDefault(z => z > _zoom + 0.02, MaxZoom);
        SavePreferences();
        RebuildViewportPages(_currentPage);
    }

    private void BtnZoomOut_Click(object sender, RoutedEventArgs e)
    {
        _fitMode = FitMode.Custom;
        _zoom = ZoomPresets.Reverse().FirstOrDefault(z => z < _zoom - 0.02, MinZoom);
        SavePreferences();
        RebuildViewportPages(_currentPage);
    }

    private void BtnFitWidth_Click(object sender, RoutedEventArgs e)
    {
        _fitMode = FitMode.FitWidth;
        _zoom = ComputeAutoZoom();
        SavePreferences();
        RebuildViewportPages(_currentPage);
    }

    private void BtnFitPage_Click(object sender, RoutedEventArgs e)
    {
        _fitMode = FitMode.FitPage;
        _zoom = ComputeAutoZoom();
        SavePreferences();
        RebuildViewportPages(_currentPage);
    }

    private void BtnZoomMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();

        var fitW = new MenuItem { Header = "Auto Fit Width (Ctrl+0)", IsChecked = _fitMode == FitMode.FitWidth };
        fitW.Click += BtnFitWidth_Click;
        menu.Items.Add(fitW);

        var fitP = new MenuItem { Header = "Auto Fit Page (Ctrl+9)", IsChecked = _fitMode == FitMode.FitPage };
        fitP.Click += BtnFitPage_Click;
        menu.Items.Add(fitP);
        menu.Items.Add(new Separator());

        foreach (double preset in ZoomPresets)
        {
            int pct = (int)Math.Round(preset * 100);
            var item = new MenuItem
            {
                Header = pct == 100 ? "100% (Actual Size)" : $"{pct}%",
                IsChecked = _fitMode == FitMode.Custom && Math.Abs(_zoom - preset) < 0.01,
            };
            double captured = preset;
            item.Click += (_, _) =>
            {
                _fitMode = FitMode.Custom;
                _zoom = captured;
                SavePreferences();
                RebuildViewportPages(_currentPage);
            };
            menu.Items.Add(item);
        }

        menu.PlacementTarget = BtnZoomMenu;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void BtnRotateCCW_Click(object sender, RoutedEventArgs e)
    {
        _rotation = (_rotation + 270) % 360;
        if (_fitMode != FitMode.Custom) _zoom = ComputeAutoZoom();
        RebuildThumbnails();
        RebuildViewportPages(_currentPage);
    }

    private void BtnRotateCW_Click(object sender, RoutedEventArgs e)
    {
        _rotation = (_rotation + 90) % 360;
        if (_fitMode != FitMode.Custom) _zoom = ComputeAutoZoom();
        RebuildThumbnails();
        RebuildViewportPages(_currentPage);
    }

    private void BtnLayoutMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        var options = new (PageLayoutMode Mode, string Label)[]
        {
            (PageLayoutMode.Continuous, "Continuous Scroll"),
            (PageLayoutMode.Single, "Single Page"),
            (PageLayoutMode.Facing, "Two-Page Facing"),
            (PageLayoutMode.Book, "Book Cover Spread"),
        };

        foreach (var opt in options)
        {
            var item = new MenuItem { Header = opt.Label, IsChecked = _layoutMode == opt.Mode };
            var captured = opt.Mode;
            item.Click += (_, _) =>
            {
                _layoutMode = captured;
                if (_fitMode != FitMode.Custom) _zoom = ComputeAutoZoom();
                SavePreferences();
                RebuildViewportPages(_currentPage);
            };
            menu.Items.Add(item);
        }

        menu.PlacementTarget = BtnLayoutMenu;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void SearchInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchInput.Text) ? Visibility.Visible : Visibility.Collapsed;
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void SearchInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (_searchMatches.Count == 0)
            {
                ExecuteSearch(jumpToFirst: true);
            }
            else if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            {
                NavigateToSearchMatch(_activeMatchIndex - 1);
            }
            else
            {
                NavigateToSearchMatch(_activeMatchIndex + 1);
            }
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            BtnFindClear_Click(this, new RoutedEventArgs());
            ViewportScroll.Focus();
        }
    }

    private void BtnFindPrev_Click(object sender, RoutedEventArgs e)
    {
        if (_searchMatches.Count > 0) NavigateToSearchMatch(_activeMatchIndex - 1);
    }

    private void BtnFindNext_Click(object sender, RoutedEventArgs e)
    {
        if (_searchMatches.Count > 0) NavigateToSearchMatch(_activeMatchIndex + 1);
    }

    private void BtnFindClear_Click(object sender, RoutedEventArgs e)
    {
        SearchInput.Text = string.Empty;
        _searchMatches.Clear();
        _activeMatchIndex = -1;
        SearchNavPanel.Visibility = Visibility.Collapsed;
        RedrawAllPageOverlays();
    }

    private async void BtnPrint_Click(object sender, RoutedEventArgs e)
    {
        if (_pdfDoc == null || _pageCount <= 0) return;

        var dlg = new PrintDialog
        {
            UserPageRangeEnabled = true,
            CurrentPageEnabled = true,
            MinPage = 1,
            MaxPage = (uint)_pageCount,
        };
        if (dlg.ShowDialog() != true) return;

        List<int> pages;
        if (dlg.PageRangeSelection == PageRangeSelection.CurrentPage)
        {
            pages = [_currentPage];
        }
        else if (dlg.PageRangeSelection == PageRangeSelection.UserPages)
        {
            int from = Math.Clamp(dlg.PageRange.PageFrom, 1, _pageCount);
            int to = Math.Clamp(dlg.PageRange.PageTo, 1, _pageCount);
            pages = Enumerable.Range(Math.Min(from, to), Math.Abs(to - from) + 1).ToList();
        }
        else
        {
            pages = Enumerable.Range(1, _pageCount).ToList();
        }

        try
        {
            double printW = dlg.PrintableAreaWidth;
            double printH = dlg.PrintableAreaHeight;
            var fixedDoc = new FixedDocument();
            fixedDoc.DocumentPaginator.PageSize = new Size(printW, printH);

            foreach (int pNum in pages)
            {
                BitmapSource bmp = await RenderPdfPageBitmapAsync(pNum, printW * 2.5, printH * 2.5, _rotation);
                var fixedPage = new FixedPage { Width = printW, Height = printH, Background = Brushes.White };
                var img = new Image
                {
                    Source = bmp,
                    Width = printW,
                    Height = printH,
                    Stretch = Stretch.Uniform,
                };
                fixedPage.Children.Add(img);
                fixedPage.Measure(new Size(printW, printH));
                fixedPage.Arrange(new Rect(new Point(0, 0), new Size(printW, printH)));
                fixedPage.UpdateLayout();

                var content = new PageContent();
                ((IAddChild)content).AddChild(fixedPage);
                fixedDoc.Pages.Add(content);
            }

            dlg.PrintDocument(fixedDoc.DocumentPaginator, string.IsNullOrEmpty(_fileName) ? "Just a PDF Reader" : _fileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Print failed:\n{ex.Message}", "Just a PDF Reader", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnTheme_Click(object sender, RoutedEventArgs e)
    {
        ApplyTheme(!_darkMode);
        SavePreferences();
    }

    private void ViewportScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_pdfDoc == null) return;

        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            e.Handled = true;
            _fitMode = FitMode.Custom;
            _zoom = Math.Clamp(Math.Round(_zoom + (e.Delta > 0 ? 0.12 : -0.12), 3), MinZoom, MaxZoom);
            SavePreferences();
            RebuildViewportPages(_currentPage);
            return;
        }

        if (_layoutMode != PageLayoutMode.Continuous && e.Delta != 0)
        {
            bool singleStepFitPage = _fitMode == FitMode.FitPage;
            bool atTop = singleStepFitPage || ViewportScroll.VerticalOffset <= 2.0;
            bool atBottom = singleStepFitPage || ViewportScroll.VerticalOffset >= ViewportScroll.ScrollableHeight - 2.0;
            bool scrollingDown = e.Delta < 0;
            bool scrollingUp = e.Delta > 0;

            if ((scrollingDown && atBottom) || (scrollingUp && atTop))
            {
                e.Handled = true;
                long now = Environment.TickCount64;
                if (now - _lastWheelTurnMs < 180) return;
                _lastWheelTurnMs = now;

                if (scrollingDown)
                {
                    int next = GetNextPageForLayout();
                    if (next != _currentPage) JumpToPage(next);
                }
                else
                {
                    int prev = GetPrevPageForLayout();
                    if (prev != _currentPage) JumpToPage(prev);
                }
            }
        }
    }

    private void ViewportScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        _viewportRenderTimer.Start();
        if (_pdfDoc == null || _layoutMode != PageLayoutMode.Continuous || _programmaticScroll) return;

        double anchor = ViewportScroll.VerticalOffset + Math.Min(180, ViewportScroll.ViewportHeight * 0.28);
        int closest = _currentPage;
        double bestDist = double.MaxValue;

        foreach (var slot in _pageSlots.Values)
        {
            if (!PagesContainer.IsAncestorOf(slot.RowPanel)) continue;
            Point pos = slot.RowPanel.TransformToAncestor(PagesContainer).Transform(new Point(0, 0));
            double top = pos.Y;
            double bot = top + slot.LogicalHeight;
            if (top <= anchor && bot >= anchor)
            {
                closest = slot.PageNumber;
                break;
            }
            double dist = Math.Min(Math.Abs(top - anchor), Math.Abs(bot - anchor));
            if (dist < bestDist)
            {
                bestDist = dist;
                closest = slot.PageNumber;
            }
        }

        if (closest != _currentPage) SetActivePageOnly(closest);
    }

    private void ThumbScroll_ScrollChanged(object sender, ScrollChangedEventArgs e) => _thumbRenderTimer.Start();

    private void ViewportScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_pdfDoc != null && _fitMode != FitMode.Custom)
            _resizeTimer.Start();
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
        {
            UpdateToolbarLayout(e.NewSize.Width);
        }
    }

    private void UpdateToolbarLayout(double windowWidth)
    {
        if (windowWidth <= 0) return;

        bool twoRow = windowWidth < TwoRowToolbarBreakpoint;
        if (twoRow != _isTwoRowToolbar)
        {
            _isTwoRowToolbar = twoRow;
            if (twoRow)
            {
                ToolbarRow1.Height = new GridLength(44);
                ToolbarRow2.Height = new GridLength(42);
                ToolbarRowDivider.Visibility = Visibility.Visible;

                ToolbarColLeft.Width = new GridLength(1, GridUnitType.Star);
                ToolbarColCenter.Width = new GridLength(0);
                ToolbarColRight.Width = GridLength.Auto;

                Grid.SetRow(ToolbarZoneLeft, 0);
                Grid.SetColumn(ToolbarZoneLeft, 0);
                Grid.SetColumnSpan(ToolbarZoneLeft, 1);

                Grid.SetRow(ToolbarZoneRight, 0);
                Grid.SetColumn(ToolbarZoneRight, 2);
                Grid.SetColumnSpan(ToolbarZoneRight, 1);

                Grid.SetRow(ToolbarZoneCenter, 1);
                Grid.SetColumn(ToolbarZoneCenter, 0);
                Grid.SetColumnSpan(ToolbarZoneCenter, 3);

                SearchBoxHost.Width = 104;
            }
            else
            {
                ToolbarRow1.Height = new GridLength(48);
                ToolbarRow2.Height = new GridLength(0);
                ToolbarRowDivider.Visibility = Visibility.Collapsed;

                ToolbarColLeft.Width = new GridLength(1, GridUnitType.Star);
                ToolbarColCenter.Width = GridLength.Auto;
                ToolbarColRight.Width = new GridLength(1, GridUnitType.Star);

                Grid.SetRow(ToolbarZoneLeft, 0);
                Grid.SetColumn(ToolbarZoneLeft, 0);
                Grid.SetColumnSpan(ToolbarZoneLeft, 1);

                Grid.SetRow(ToolbarZoneCenter, 0);
                Grid.SetColumn(ToolbarZoneCenter, 1);
                Grid.SetColumnSpan(ToolbarZoneCenter, 1);

                Grid.SetRow(ToolbarZoneRight, 0);
                Grid.SetColumn(ToolbarZoneRight, 2);
                Grid.SetColumnSpan(ToolbarZoneRight, 1);

                SearchBoxHost.Width = 118;
            }
        }

        bool compactBrand = windowWidth < CompactBrandBreakpoint;
        if (compactBrand != _isCompactBrand)
        {
            _isCompactBrand = compactBrand;
            BrandTitleText.Visibility = compactBrand ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var files = (string[]?)e.Data.GetData(DataFormats.FileDrop);
            if (files?.Any(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) == true)
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
                return;
            }
        }
        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var files = (string[]?)e.Data.GetData(DataFormats.FileDrop);
            string? pdf = files?.FirstOrDefault(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
            if (pdf != null) await OpenPdfAsync(pdf);
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (ctrl && e.Key == Key.F) { e.Handled = true; SearchInput.Focus(); SearchInput.SelectAll(); return; }
        if (ctrl && e.Key == Key.O) { e.Handled = true; BtnOpen_Click(this, new RoutedEventArgs()); return; }
        if (ctrl && e.Key == Key.P) { e.Handled = true; BtnPrint_Click(this, new RoutedEventArgs()); return; }
        if (ctrl && e.Key == Key.B) { e.Handled = true; BtnSidebar_Click(this, new RoutedEventArgs()); return; }
        if (ctrl && e.Key == Key.G) { e.Handled = true; PageInput.Focus(); PageInput.SelectAll(); return; }
        if (ctrl && (e.Key == Key.OemPlus || e.Key == Key.Add)) { e.Handled = true; BtnZoomIn_Click(this, new RoutedEventArgs()); return; }
        if (ctrl && (e.Key == Key.OemMinus || e.Key == Key.Subtract)) { e.Handled = true; BtnZoomOut_Click(this, new RoutedEventArgs()); return; }
        if (ctrl && e.Key == Key.D0) { e.Handled = true; BtnFitWidth_Click(this, new RoutedEventArgs()); return; }
        if (ctrl && e.Key == Key.D9) { e.Handled = true; BtnFitPage_Click(this, new RoutedEventArgs()); return; }

        if (Keyboard.FocusedElement is TextBox) return;

        if (ctrl && e.Key == Key.C && !string.IsNullOrEmpty(_selectedText))
        {
            e.Handled = true;
            CopySelectedText();
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (_selectedRects.Count > 0)
            {
                ClearSelection();
                RedrawAllPageOverlays();
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.R)
        {
            e.Handled = true;
            if (shift) BtnRotateCCW_Click(this, new RoutedEventArgs());
            else BtnRotateCW_Click(this, new RoutedEventArgs());
        }
        else if (e.Key == Key.PageDown || (_layoutMode != PageLayoutMode.Continuous && e.Key == Key.Right)) { e.Handled = true; BtnNext_Click(this, new RoutedEventArgs()); }
        else if (e.Key == Key.PageUp || (_layoutMode != PageLayoutMode.Continuous && e.Key == Key.Left)) { e.Handled = true; BtnPrev_Click(this, new RoutedEventArgs()); }
        else if (e.Key == Key.Home) { e.Handled = true; JumpToPage(1); }
        else if (e.Key == Key.End) { e.Handled = true; JumpToPage(_pageCount); }
    }
}

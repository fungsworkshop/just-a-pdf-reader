using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Storage;
using Windows.Storage.Streams;
using IoPath = System.IO.Path;
using WinBitmapEncoder = Windows.Graphics.Imaging.BitmapEncoder;
using WinPdf = Windows.Data.Pdf;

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

public partial class MainWindow : Window
{
    private const string AppTitle = "Just a PDF Reader";
    private const double MinZoom = 0.25;
    private const double MaxZoom = 4.0;
    private const string PreferencesRegistryPath = @"Software\JustAPDFReader";
    private const double TwoRowToolbarBreakpoint = 960.0;
    private const double CompactBrandBreakpoint = 620.0;
    private const int HrErrorWrongPassword = unchecked((int)0x8007052B);   // ERROR_WRONG_PASSWORD (1323)
    private const int HrErrorInvalidPassword = unchecked((int)0x80070056); // ERROR_INVALID_PASSWORD (86)

    // Tightly bounded page render cache (both entry count and byte budget)
    private const int MaxCachedPages = 6;
    private const long MaxCachedPageBytes = 24L * 1024 * 1024;
    private const double MaxViewportRenderDimension = 2560.0;
    private const double ViewportPreloadMargin = 450.0;
    private const double OffscreenPageEvictMargin = 900.0;
    private const double OffscreenThumbEvictMargin = 600.0;
    private const int MaxRenderWorkers = 1; // Single PdfDocument per active tab; zero for inactive tabs

    private static readonly double[] ZoomPresets = [0.25, 0.50, 0.75, 1.00, 1.25, 1.50, 2.00, 3.00, 4.00];
    private static readonly (PageLayoutMode Mode, string Label)[] LayoutMenuOptions =
    [
        (PageLayoutMode.Continuous, "Continuous Scroll"),
        (PageLayoutMode.Single, "Single Page"),
        (PageLayoutMode.Facing, "Two-Page Facing"),
        (PageLayoutMode.Book, "Book Cover Spread"),
    ];

    // Pre-frozen immutable resources (zero per-frame / per-page allocations)
    private static readonly FontFamily ConsolasFont = new("Consolas");
    private static readonly Thickness BorderThickness1 = new(1);
    private static readonly Thickness BorderThickness2 = new(2);
    private static readonly Thickness TabActiveBorderThickness = new(1, 2, 1, 0);
    private static readonly Thickness TabInactiveBorderThickness = new(1, 1, 1, 0);
    private static readonly Thickness TabItemPadding = new(10, 0, 5, 0);
    private static readonly Thickness TabItemMargin = new(0, 0, 4, 0);
    private static readonly Thickness TabLockMargin = new(0, 0, 5, 0);
    private static readonly Thickness TabCloseMargin = new(6, 0, 0, 0);
    private static readonly CornerRadius TabCornerRadius = new(6, 6, 0, 0);
    private static readonly Thickness PageFrameMargin = new(10, 0, 10, 0);
    private static readonly Thickness ContinuousRowMargin = new(0, 0, 0, 20);
    private static readonly Thickness ZeroThickness = new(0);
    private static readonly Thickness ThumbCardPadding = new(10, 10, 10, 8);
    private static readonly Thickness ThumbCardMargin = new(0, 0, 0, 6);
    private static readonly Thickness ThumbLabelMargin = new(0, 6, 0, 0);
    private static readonly CornerRadius ThumbCardCornerRadius = new(8);
    private static readonly GridLength SidebarOpenWidth = new(228);
    private static readonly GridLength ZeroGridLength = new(0);
    private static readonly GridLength StarGridLength = new(1, GridUnitType.Star);

    private static readonly RotateTransform Rotate90 = CreateFrozenRotate(90);
    private static readonly RotateTransform Rotate180 = CreateFrozenRotate(180);
    private static readonly RotateTransform Rotate270 = CreateFrozenRotate(270);

    private static readonly Geometry SunIconGeometry = CreateFrozenGeometry(
        "M12,3 V5 M12,19 V21 M3,12 H5 M19,12 H21 M5.6,5.6 L7,7 M17,17 L18.4,18.4 M5.6,18.4 L7,17 M17,7 L18.4,5.6 M16,12 A4,4 0 1 1 8,12 A4,4 0 1 1 16,12");
    private static readonly Geometry MoonIconGeometry = CreateFrozenGeometry(
        "M21,12.8 A9,9 0 1 1 11.2,3 A7,7 0 0 0 21,12.8 Z");
    private static readonly Geometry TabLockIconGeometry = CreateFrozenGeometry(
        "M7,11 V7 A5,5 0 0 1 17,7 V11 M5,11 H19 A2,2 0 0 1 21,13 V19 A2,2 0 0 1 19,21 H5 A2,2 0 0 1 3,19 V13 A2,2 0 0 1 5,11 Z");
    private static readonly Geometry TabCloseIconGeometry = CreateFrozenGeometry(
        "M6,6 L18,18 M18,6 L6,18");

    private sealed class ThemePalette
    {
        public required SolidColorBrush CanvasBg { get; init; }
        public required SolidColorBrush SurfaceBg { get; init; }
        public required SolidColorBrush CardBg { get; init; }
        public required SolidColorBrush InputBg { get; init; }
        public required SolidColorBrush BorderBrushColor { get; init; }
        public required SolidColorBrush PageBorderColor { get; init; }
        public required SolidColorBrush TextPrimary { get; init; }
        public required SolidColorBrush TextMuted { get; init; }
        public required SolidColorBrush HoverBg { get; init; }
        public required SolidColorBrush ActiveBg { get; init; }
        public required SolidColorBrush ActiveFg { get; init; }
    }

    private static readonly ThemePalette LightPalette = new()
    {
        CanvasBg = CreateFrozenBrush(234, 238, 242),
        SurfaceBg = CreateFrozenBrush(248, 250, 252),
        CardBg = CreateFrozenBrush(255, 255, 255),
        InputBg = CreateFrozenBrush(255, 255, 255),
        BorderBrushColor = CreateFrozenBrush(226, 232, 240),
        PageBorderColor = CreateFrozenBrush(203, 213, 225),
        TextPrimary = CreateFrozenBrush(15, 23, 42),
        TextMuted = CreateFrozenBrush(100, 116, 139),
        HoverBg = CreateFrozenBrush(226, 232, 240),
        ActiveBg = CreateFrozenBrush(219, 234, 254),
        ActiveFg = CreateFrozenBrush(29, 78, 216),
    };

    private static readonly ThemePalette DarkPalette = new()
    {
        CanvasBg = CreateFrozenBrush(20, 23, 28),
        SurfaceBg = CreateFrozenBrush(27, 31, 38),
        CardBg = CreateFrozenBrush(27, 31, 38),
        InputBg = CreateFrozenBrush(20, 23, 28),
        BorderBrushColor = CreateFrozenBrush(42, 49, 61),
        PageBorderColor = CreateFrozenBrush(51, 65, 85),
        TextPrimary = CreateFrozenBrush(241, 245, 249),
        TextMuted = CreateFrozenBrush(148, 163, 184),
        HoverBg = CreateFrozenBrush(38, 45, 56),
        ActiveBg = CreateFrozenBrush(30, 58, 95),
        ActiveFg = CreateFrozenBrush(147, 197, 253),
    };

    private sealed class PdfTabDocument
    {
        public required int Id { get; init; }
        public required string FilePath { get; init; }
        public required string FileName { get; init; }
        public string? Password { get; set; }
        public bool IsPasswordProtected { get; set; }
        public StorageFile? StorageFile { get; set; }
        public int PageCount { get; set; }
        public Dictionary<int, Size> PageSizes { get; } = new();
        public double BasePageWidth { get; set; } = 595.28;
        public double BasePageHeight { get; set; } = 841.89;
        public int CurrentPage { get; set; } = 1;
        public double ScrollOffsetY { get; set; }
        public double ScrollOffsetX { get; set; }
        public double Zoom { get; set; } = 1.0;
        public FitMode FitMode { get; set; } = FitMode.FitWidth;
        public int Rotation { get; set; }
        public PageLayoutMode LayoutMode { get; set; } = PageLayoutMode.Continuous;
        public string SearchQuery { get; set; } = string.Empty;
        public int NextHighlightId { get; set; }
        public List<PageHighlight> Highlights { get; } = new();
    }

    private nint _hwnd;
    private double _cachedDpiScale = 1.0;

    private readonly List<PdfTabDocument> _tabs = new();
    private PdfTabDocument? _activeTab;
    private int _nextTabId;
    private int _tabSwitchGeneration;
    private bool _suppressSearchTimer;
    private bool _isPasswordProtected;

    private FitMode _defaultFitMode = FitMode.FitWidth;
    private double _defaultZoom = 1.0;
    private PageLayoutMode _defaultLayoutMode = PageLayoutMode.Continuous;

    private WinPdf.PdfDocument? _pdfDoc;
    private string _currentFilePath = string.Empty;
    private string? _currentPassword;
    private string _fileName = string.Empty;
    private int _pageCount;
    private int _currentPage = 1;
    private int _lastHighlightedPage = -1;
    private double _zoom = 1.0;
    private FitMode _fitMode = FitMode.FitWidth;
    private int _rotation; // 0, 90, 180, 270
    private PageLayoutMode _layoutMode = PageLayoutMode.Continuous;
    private bool _sidebarOpen = true;
    private bool _thumbnailsBuilt;
    private bool _darkMode;
    private bool _isTwoRowToolbar;
    private bool _isCompactBrand;
    private double _basePageWidth = 595.28;
    private double _basePageHeight = 841.89;

    // Lazy on-demand text index, search, selection & highlights (active tab only)
    private readonly Dictionary<int, PageTextIndex> _textIndex = new();
    private readonly HashSet<int> _indexingPages = new();
    private bool _fullTextIndexed;
    private bool _fullTextIndexingInProgress;
    private CancellationTokenSource? _textIndexCts;
    private readonly List<SearchMatch> _searchMatches = new();
    private int _activeMatchIndex = -1;

    private int _nextHighlightId;
    private List<PageHighlight> _highlights = new();

    private int _selectedPage;
    private string _selectedText = string.Empty;
    private readonly List<NormRectF> _selectedRects = new();

    private bool _isDragging;
    private bool _isBoxSelecting;
    private int _dragPageNumber;
    private int _selAnchorGlyph = -1;
    private int _lastDragFocusGlyph = -1;
    private Point _dragStart;
    private Point _dragCurrent;
    private string? _pendingLinkUrl;

    private readonly Dictionary<int, PageSlot> _pageSlots = new();
    private readonly List<PageSlot> _orderedSlots = new();
    private readonly Dictionary<int, ThumbSlot> _thumbSlots = new();
    private Dictionary<int, Size> _pageSizes = new();
    private readonly Dictionary<RenderCacheKey, LinkedListNode<CacheEntry>> _pageCacheMap = new();
    private readonly LinkedList<CacheEntry> _pageCacheLru = new();
    private readonly object _pageCacheLock = new();
    private long _cachedPageBytes;

    private PdfRenderPool? _renderPool;
    private CancellationTokenSource? _renderCts;
    private CancellationTokenSource? _thumbRenderCts;
    private int _viewportRenderPending;
    private bool _programmaticScroll;
    private ulong _lastWheelTurnMs;

    private readonly DispatcherTimer _viewportRenderTimer;
    private readonly DispatcherTimer _thumbRenderTimer;
    private readonly DispatcherTimer _resizeTimer;
    private readonly DispatcherTimer _searchTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _idleTrimTimer;

    private readonly record struct RenderCacheKey(int PageNumber, int PixelWidth, int PixelHeight, int Rotation);
    private readonly record struct CacheEntry(RenderCacheKey Key, BitmapSource Bitmap, long ByteSize);

    /// <summary>
    /// Single-document async serializer so Windows.Data.Pdf never allocates duplicate engine instances per tab.
    /// </summary>
    private sealed class PdfRenderPool : IDisposable
    {
        private readonly object _sync = new();
        private readonly SemaphoreSlim _sem = new(1, 1);
        private WinPdf.PdfDocument? _doc;
        private bool _disposed;

        public PdfRenderPool(WinPdf.PdfDocument doc)
        {
            _doc = doc;
        }

        public async ValueTask<WinPdf.PdfDocument> RentAsync(CancellationToken token)
        {
            await _sem.WaitAsync(token).ConfigureAwait(false);
            lock (_sync)
            {
                if (_disposed || _doc == null)
                {
                    _sem.Release();
                    throw new ObjectDisposedException(nameof(PdfRenderPool));
                }
                return _doc;
            }
        }

        public void Return()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _sem.Release();
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                _doc = null;
            }
            _sem.Dispose();
        }
    }

    private sealed class PageSlot
    {
        public required int PageNumber { get; init; }
        public required Border Frame { get; init; }
        public required Image Image { get; init; }
        public required PageOverlayVisual Overlay { get; init; }
        public required TextBlock Placeholder { get; init; }
        public double LogicalWidth { get; init; }
        public double LogicalHeight { get; init; }
        public double TopY { get; init; }
        public string? RenderedKey { get; set; }
        public string? RenderingKey { get; set; }
        public bool LastHoverOverText { get; set; }
        public string? LastHoveredLink { get; set; }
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

    public MainWindow(IReadOnlyList<string>? initialFiles = null)
    {
        InitializeComponent();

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

        _idleTrimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _idleTrimTimer.Tick += (_, _) =>
        {
            _idleTrimTimer.Stop();
            if (Volatile.Read(ref _viewportRenderPending) == 0 && !_fullTextIndexingInProgress)
            {
                CompactAndTrimMemory(compactHeap: false);
            }
        };

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            _cachedDpiScale = NativeWinApi.GetWindowDpiScale(_hwnd);
            NativeWinApi.SetWindowDarkTitleBar(_hwnd, _darkMode);
        };

        DpiChanged += (_, e) =>
        {
            _cachedDpiScale = Math.Clamp(e.NewDpi.DpiScaleX, 1.0, 2.0);
        };

        Activated += (_, _) => _idleTrimTimer.Stop();
        Deactivated += (_, _) =>
        {
            _idleTrimTimer.Stop();
            _idleTrimTimer.Start();
        };

        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                _idleTrimTimer.Stop();
                NativeWinApi.SetEcoQos(true);
                ClearPageCache();
                ReleaseThumbnailBitmaps();
                CompactAndTrimMemory(compactHeap: true);
            }
            else
            {
                NativeWinApi.SetEcoQos(false);
                if (_pdfDoc != null)
                {
                    _viewportRenderTimer.Start();
                    if (_sidebarOpen) _thumbRenderTimer.Start();
                }
            }
        };

        LoadPreferences();
        SyncToolbarState();

        Closing += (_, _) =>
        {
            SavePreferences();
            _viewportRenderTimer.Stop();
            _thumbRenderTimer.Stop();
            _resizeTimer.Stop();
            _searchTimer.Stop();
            _toastTimer.Stop();
            _idleTrimTimer.Stop();
            UnloadActiveDocumentResources();
        };

        Loaded += async (_, _) =>
        {
            UpdateToolbarLayout(ActualWidth > 0 ? ActualWidth : Width);
            if (initialFiles is { Count: > 0 })
            {
                await OpenFilesAsync(initialFiles);
            }
        };
    }

    private static void CompactAndTrimMemory(bool compactHeap)
    {
        if (compactHeap)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
        }
        NativeWinApi.TrimWorkingSet();
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static RotateTransform CreateFrozenRotate(double angle)
    {
        var rt = new RotateTransform(angle);
        rt.Freeze();
        return rt;
    }

    private static Geometry CreateFrozenGeometry(string pathData)
    {
        Geometry g = Geometry.Parse(pathData);
        g.Freeze();
        return g;
    }

    private static void CancelAndDispose(ref CancellationTokenSource? cts)
    {
        if (cts == null) return;
        try { cts.Cancel(); } catch { }
        cts.Dispose();
        cts = null;
    }

    private static CancellationTokenSource ReplaceCts(ref CancellationTokenSource? cts)
    {
        CancelAndDispose(ref cts);
        cts = new CancellationTokenSource();
        return cts;
    }

    private void LoadPreferences()
    {
        if (!NativeWinApi.TryOpenHkcuRead(PreferencesRegistryPath, out nint hKey))
            return;

        try
        {
            if (NativeWinApi.TryReadRegString(hKey, "FitMode", out string fitStr) &&
                Enum.TryParse(fitStr, ignoreCase: true, out FitMode savedFit))
            {
                _defaultFitMode = savedFit;
                _fitMode = savedFit;
            }

            if (NativeWinApi.TryReadRegString(hKey, "Zoom", out string zoomStr) &&
                double.TryParse(zoomStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double savedZoom))
            {
                _defaultZoom = Math.Clamp(savedZoom, MinZoom, MaxZoom);
                _zoom = _defaultZoom;
            }

            if (NativeWinApi.TryReadRegString(hKey, "LayoutMode", out string layoutStr) &&
                Enum.TryParse(layoutStr, ignoreCase: true, out PageLayoutMode savedLayout))
            {
                _defaultLayoutMode = savedLayout;
                _layoutMode = savedLayout;
            }

            if (NativeWinApi.TryReadRegDword(hKey, "SidebarOpen", out int sidebarInt))
            {
                _sidebarOpen = sidebarInt != 0;
                SidebarPanel.Visibility = _sidebarOpen ? Visibility.Visible : Visibility.Collapsed;
                SidebarColumn.Width = _sidebarOpen ? SidebarOpenWidth : ZeroGridLength;
            }

            if (NativeWinApi.TryReadRegDword(hKey, "DarkMode", out int darkInt) && darkInt != 0)
            {
                ApplyTheme(true);
            }
        }
        finally
        {
            NativeWinApi.CloseRegKey(hKey);
        }
    }

    private void SavePreferences()
    {
        if (!NativeWinApi.TryCreateHkcuWrite(PreferencesRegistryPath, out nint hKey))
            return;

        try
        {
            NativeWinApi.WriteRegString(hKey, "FitMode", _defaultFitMode.ToString());
            NativeWinApi.WriteRegString(hKey, "Zoom", _defaultZoom.ToString("F3", CultureInfo.InvariantCulture));
            NativeWinApi.WriteRegString(hKey, "LayoutMode", _defaultLayoutMode.ToString());
            NativeWinApi.WriteRegDword(hKey, "SidebarOpen", _sidebarOpen ? 1 : 0);
            NativeWinApi.WriteRegDword(hKey, "DarkMode", _darkMode ? 1 : 0);
        }
        finally
        {
            NativeWinApi.CloseRegKey(hKey);
        }
    }

    private void ShowToast(string message)
    {
        ToastText.Text = message;
        ToastBanner.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void ShowError(string message)
        => NativeWinApi.ShowMessageBox(_hwnd, message, AppTitle, NativeWinApi.MbOk | NativeWinApi.MbIconError);

    private void ShowWarning(string message)
        => NativeWinApi.ShowMessageBox(_hwnd, message, AppTitle, NativeWinApi.MbOk | NativeWinApi.MbIconWarning);

    private static bool IsPasswordError(Exception ex)
    {
        var stack = new Stack<Exception>(4);
        stack.Push(ex);
        while (stack.Count > 0)
        {
            Exception cur = stack.Pop();
            if (cur.HResult == HrErrorWrongPassword || cur.HResult == HrErrorInvalidPassword)
                return true;

            if (!string.IsNullOrEmpty(cur.Message) &&
                cur.Message.Contains("password", StringComparison.OrdinalIgnoreCase))
                return true;

            if (cur is AggregateException agg)
            {
                var inners = agg.InnerExceptions;
                for (int i = 0; i < inners.Count; i++)
                    stack.Push(inners[i]);
            }
            else if (cur.InnerException != null)
            {
                stack.Push(cur.InnerException);
            }
        }
        return false;
    }

    private PdfTabDocument CreateTabDocument(string fullPath)
    {
        return new PdfTabDocument
        {
            Id = ++_nextTabId,
            FilePath = fullPath,
            FileName = IoPath.GetFileName(fullPath),
            Zoom = _defaultZoom,
            FitMode = _defaultFitMode,
            LayoutMode = _defaultLayoutMode,
        };
    }

    private PdfTabDocument? FindTabByPath(string fullPath)
    {
        for (int i = 0; i < _tabs.Count; i++)
        {
            if (string.Equals(_tabs[i].FilePath, fullPath, StringComparison.OrdinalIgnoreCase))
                return _tabs[i];
        }
        return null;
    }

    private void SaveActiveTabState()
    {
        PdfTabDocument? tab = _activeTab;
        if (tab == null || _pdfDoc == null) return;

        tab.Password = _currentPassword;
        tab.IsPasswordProtected = _isPasswordProtected;
        tab.PageCount = _pageCount;
        tab.BasePageWidth = _basePageWidth;
        tab.BasePageHeight = _basePageHeight;
        tab.CurrentPage = _currentPage;
        tab.ScrollOffsetY = ViewportScroll.VerticalOffset;
        tab.ScrollOffsetX = ViewportScroll.HorizontalOffset;
        tab.Zoom = _zoom;
        tab.FitMode = _fitMode;
        tab.Rotation = _rotation;
        tab.LayoutMode = _layoutMode;
        tab.SearchQuery = SearchInput.Text;
        tab.NextHighlightId = _nextHighlightId;
    }

    private void UnloadActiveDocumentResources()
    {
        _viewportRenderTimer.Stop();
        _thumbRenderTimer.Stop();
        _resizeTimer.Stop();
        _searchTimer.Stop();
        CancelAndDispose(ref _renderCts);
        CancelAndDispose(ref _thumbRenderCts);
        CancelAndDispose(ref _textIndexCts);
        _renderPool?.Dispose();
        _renderPool = null;
        _pdfDoc = null;

        // Release all visual & bitmap references immediately so GC can reclaim them
        for (int i = 0; i < _orderedSlots.Count; i++)
        {
            _orderedSlots[i].Image.Source = null;
        }
        PagesContainer.Children.Clear();
        _pageSlots.Clear();
        _orderedSlots.Clear();

        foreach (var slot in _thumbSlots.Values)
        {
            slot.Image.Source = null;
        }
        ThumbContainer.Children.Clear();
        _thumbSlots.Clear();
        _thumbnailsBuilt = false;
        _lastHighlightedPage = -1;

        ClearPageCache();

        // Drop lazy text index & search matches for inactive tab to minimize RAM
        _textIndex.Clear();
        _indexingPages.Clear();
        _fullTextIndexed = false;
        _fullTextIndexingInProgress = false;
        _searchMatches.Clear();
        _activeMatchIndex = -1;
        ClearSelection();
    }

    private void SetSearchInputSilent(string text)
    {
        _suppressSearchTimer = true;
        try
        {
            SearchInput.Text = text;
            SearchPlaceholder.Visibility = string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;
            SearchNavPanel.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
            if (string.IsNullOrWhiteSpace(text))
            {
                SearchCountText.Text = "0/0";
            }
        }
        finally
        {
            _suppressSearchTimer = false;
        }
    }

    private void ShowEmptyWorkspace()
    {
        _activeTab = null;
        _currentFilePath = string.Empty;
        _currentPassword = null;
        _isPasswordProtected = false;
        _fileName = string.Empty;
        _pageCount = 0;
        _currentPage = 1;
        _rotation = 0;
        _pageSizes = new();
        _highlights = new();
        _nextHighlightId = 0;

        SetSearchInputSilent(string.Empty);
        Title = AppTitle;
        FileNameText.Text = string.Empty;
        FileNameText.ToolTip = null;
        LockedBadge.Visibility = Visibility.Collapsed;
        WelcomeCard.Visibility = Visibility.Visible;
        RebuildTabStrip();
        SyncToolbarState();
    }

    private async Task<(WinPdf.PdfDocument? Doc, string? UsedPassword, bool Cancelled)> LoadPdfDocumentWithPasswordPromptAsync(
        StorageFile storageFile,
        string fileName,
        string fullPath,
        string? knownPassword)
    {
        try
        {
            WinPdf.PdfDocument doc = string.IsNullOrEmpty(knownPassword)
                ? await WinPdf.PdfDocument.LoadFromFileAsync(storageFile)
                : await WinPdf.PdfDocument.LoadFromFileAsync(storageFile, knownPassword);
            return (doc, knownPassword, false);
        }
        catch (Exception loadEx) when (IsPasswordError(loadEx) || PdfEncryptionProbe.IsEncrypted(fullPath))
        {
            var dlg = new PasswordDialog(
                fileName,
                _darkMode,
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
                    ShowError($"Could not open PDF:\n{dlg.FatalError.Message}");
                }
                return (null, null, true);
            }

            return (dlg.UnlockedDocument, dlg.EnteredPassword, dlg.UnlockedDocument == null);
        }
    }

    private async Task OpenFilesAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uniqueValid = new List<string>(paths.Count);
        for (int i = 0; i < paths.Count; i++)
        {
            string raw = paths[i];
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string full;
            try { full = IoPath.GetFullPath(raw); } catch { continue; }
            if (!File.Exists(full) || !seen.Add(full)) continue;
            uniqueValid.Add(full);
        }

        if (uniqueValid.Count == 0) return;

        // Add all preceding files as lightweight unloaded tabs (zero RAM until activated)
        PdfTabDocument? targetTab = null;
        for (int i = 0; i < uniqueValid.Count - 1; i++)
        {
            string p = uniqueValid[i];
            if (FindTabByPath(p) == null)
            {
                _tabs.Add(CreateTabDocument(p));
            }
        }

        string lastPath = uniqueValid[^1];
        targetTab = FindTabByPath(lastPath);
        if (targetTab != null)
        {
            RebuildTabStrip();
            if (targetTab != _activeTab)
            {
                await ActivateTabAsync(targetTab, isNewOpen: false);
            }
            return;
        }

        await OpenPdfAsync(lastPath);
    }

    private enum TabActivateResult
    {
        Success,
        FailedOrCancelled,
        Superseded,
    }

    private async Task OpenPdfAsync(string path)
    {
        try
        {
            string fullPath = IoPath.GetFullPath(path);
            PdfTabDocument? existing = FindTabByPath(fullPath);
            if (existing != null)
            {
                if (existing != _activeTab)
                {
                    await ActivateTabAsync(existing, isNewOpen: false);
                }
                return;
            }

            PdfTabDocument newTab = CreateTabDocument(fullPath);
            _tabs.Add(newTab);
            RebuildTabStrip();

            TabActivateResult result = await ActivateTabAsync(newTab, isNewOpen: true);
            if (result == TabActivateResult.FailedOrCancelled)
            {
                _tabs.Remove(newTab);
                RebuildTabStrip();
                if (_activeTab == null && _tabs.Count > 0)
                {
                    await ActivateTabAsync(_tabs[^1], isNewOpen: false);
                }
                else if (_activeTab == null)
                {
                    ShowEmptyWorkspace();
                }
            }
        }
        catch (Exception ex)
        {
            ShowError($"Could not open PDF:\n{ex.Message}");
        }
    }

    private async Task<TabActivateResult> ActivateTabAsync(PdfTabDocument tab, bool isNewOpen)
    {
        int gen = ++_tabSwitchGeneration;
        try
        {
            if (!File.Exists(tab.FilePath))
            {
                ShowError($"File not found:\n{tab.FilePath}");
                return TabActivateResult.FailedOrCancelled;
            }

            StorageFile storageFile = tab.StorageFile ?? await StorageFile.GetFileFromPathAsync(tab.FilePath);
            if (gen != _tabSwitchGeneration) return TabActivateResult.Superseded;

            var (doc, usedPassword, cancelled) = await LoadPdfDocumentWithPasswordPromptAsync(
                storageFile,
                tab.FileName,
                tab.FilePath,
                tab.Password);

            if (gen != _tabSwitchGeneration) return TabActivateResult.Superseded;
            if (cancelled || doc == null) return TabActivateResult.FailedOrCancelled;

            bool hadPreviousDoc = _pdfDoc != null;
            if (_activeTab != null && _activeTab != tab)
            {
                SaveActiveTabState();
            }

            UnloadActiveDocumentResources();

            _activeTab = tab;
            tab.StorageFile = storageFile;
            tab.Password = usedPassword;
            tab.IsPasswordProtected = doc.IsPasswordProtected || !string.IsNullOrEmpty(usedPassword);
            tab.PageCount = (int)doc.PageCount;

            _pdfDoc = doc;
            _renderPool = new PdfRenderPool(doc);
            _currentFilePath = tab.FilePath;
            _currentPassword = tab.Password;
            _isPasswordProtected = tab.IsPasswordProtected;
            _fileName = tab.FileName;
            _pageCount = tab.PageCount;
            _pageSizes = tab.PageSizes;
            _highlights = tab.Highlights;
            _nextHighlightId = tab.NextHighlightId;
            _currentPage = Math.Clamp(tab.CurrentPage, 1, Math.Max(1, _pageCount));
            _zoom = tab.Zoom;
            _fitMode = tab.FitMode;
            _rotation = tab.Rotation;
            _layoutMode = tab.LayoutMode;
            _basePageWidth = tab.BasePageWidth;
            _basePageHeight = tab.BasePageHeight;

            if (_pageCount > 0 && _pageSizes.Count == 0)
            {
                Size firstSize = GetPageSize(1);
                _basePageWidth = firstSize.Width;
                _basePageHeight = firstSize.Height;
                tab.BasePageWidth = _basePageWidth;
                tab.BasePageHeight = _basePageHeight;
            }

            SetSearchInputSilent(tab.SearchQuery);

            Title = $"{_fileName} - {AppTitle}";
            FileNameText.Text = _fileName;
            FileNameText.ToolTip = tab.FilePath;
            LockedBadge.Visibility = _isPasswordProtected ? Visibility.Visible : Visibility.Collapsed;
            WelcomeCard.Visibility = Visibility.Collapsed;

            if (_fitMode != FitMode.Custom)
            {
                _zoom = ComputeAutoZoom();
                tab.Zoom = _zoom;
            }

            RebuildTabStrip();
            RebuildThumbnails();
            RebuildViewportPages(
                scrollToPage: isNewOpen ? 1 : _currentPage,
                restoreScrollY: isNewOpen ? null : tab.ScrollOffsetY,
                restoreScrollX: isNewOpen ? null : tab.ScrollOffsetX);
            SyncToolbarState();

            if (!string.IsNullOrWhiteSpace(tab.SearchQuery))
            {
                ExecuteSearch(jumpToFirst: false);
            }

            if (isNewOpen && !string.IsNullOrEmpty(usedPassword))
            {
                ShowToast("Unlocked password-protected PDF");
            }

            if (hadPreviousDoc)
            {
                CompactAndTrimMemory(compactHeap: true);
            }

            return TabActivateResult.Success;
        }
        catch (Exception ex)
        {
            ShowError($"Could not open PDF:\n{ex.Message}");
            return TabActivateResult.FailedOrCancelled;
        }
    }

    private void CloseTab(PdfTabDocument tab)
    {
        int idx = _tabs.IndexOf(tab);
        if (idx < 0) return;

        bool wasActive = tab == _activeTab;
        _tabs.RemoveAt(idx);

        // Clear sensitive/cached data immediately
        tab.Password = null;
        tab.StorageFile = null;
        tab.Highlights.Clear();
        tab.PageSizes.Clear();

        if (!wasActive)
        {
            RebuildTabStrip();
            return;
        }

        _tabSwitchGeneration++;
        UnloadActiveDocumentResources();

        if (_tabs.Count == 0)
        {
            ShowEmptyWorkspace();
            CompactAndTrimMemory(compactHeap: true);
            return;
        }

        PdfTabDocument next = _tabs[Math.Min(idx, _tabs.Count - 1)];
        _activeTab = null;
        CompactAndTrimMemory(compactHeap: true);
        _ = ActivateTabAsync(next, isNewOpen: false);
    }

    private void CloseOtherTabs(PdfTabDocument keepTab)
    {
        for (int i = _tabs.Count - 1; i >= 0; i--)
        {
            PdfTabDocument t = _tabs[i];
            if (t == keepTab) continue;
            t.Password = null;
            t.StorageFile = null;
            t.Highlights.Clear();
            t.PageSizes.Clear();
            _tabs.RemoveAt(i);
        }

        RebuildTabStrip();
        if (_activeTab != keepTab)
        {
            _ = ActivateTabAsync(keepTab, isNewOpen: false);
        }
    }

    private void CloseAllTabs()
    {
        if (_tabs.Count == 0) return;
        _tabSwitchGeneration++;
        for (int i = 0; i < _tabs.Count; i++)
        {
            _tabs[i].Password = null;
            _tabs[i].StorageFile = null;
            _tabs[i].Highlights.Clear();
            _tabs[i].PageSizes.Clear();
        }
        _tabs.Clear();
        UnloadActiveDocumentResources();
        ShowEmptyWorkspace();
        CompactAndTrimMemory(compactHeap: true);
    }

    private void CycleTab(int delta)
    {
        if (_tabs.Count <= 1 || _activeTab == null) return;
        int idx = _tabs.IndexOf(_activeTab);
        if (idx < 0) return;
        int nextIdx = (idx + delta + _tabs.Count) % _tabs.Count;
        _ = ActivateTabAsync(_tabs[nextIdx], isNewOpen: false);
    }

    private void RebuildTabStrip()
    {
        TabsContainer.Children.Clear();
        if (_tabs.Count == 0)
        {
            TabBar.Visibility = Visibility.Collapsed;
            return;
        }

        TabBar.Visibility = Visibility.Visible;
        var cardBg = (Brush)Application.Current.Resources["CardBg"];
        var surfaceBg = (Brush)Application.Current.Resources["SurfaceBg"];
        var borderBrush = (Brush)Application.Current.Resources["BorderBrushColor"];
        var accent = (Brush)Application.Current.Resources["AccentBrush"];
        var textPrimary = (Brush)Application.Current.Resources["TextPrimary"];
        var textMuted = (Brush)Application.Current.Resources["TextMuted"];

        Border? activeBorder = null;

        for (int i = 0; i < _tabs.Count; i++)
        {
            PdfTabDocument tab = _tabs[i];
            bool isActive = tab == _activeTab;

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = StarGridLength });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            if (tab.IsPasswordProtected)
            {
                var lockIcon = new System.Windows.Shapes.Path
                {
                    Data = TabLockIconGeometry,
                    Stroke = isActive ? accent : textMuted,
                    StrokeThickness = 2.0,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    Stretch = Stretch.Uniform,
                    Width = 11,
                    Height = 11,
                    Margin = TabLockMargin,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(lockIcon, 0);
                row.Children.Add(lockIcon);
            }

            var title = new TextBlock
            {
                Text = tab.FileName,
                FontSize = 11.5,
                FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = isActive ? textPrimary : textMuted,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(title, 1);
            row.Children.Add(title);

            var closeBtn = new Button
            {
                Style = (Style)Application.Current.Resources["MiniIconBtn"],
                Width = 18,
                Height = 18,
                Margin = TabCloseMargin,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Close Tab (Ctrl+W)",
                Content = new System.Windows.Shapes.Path
                {
                    Data = TabCloseIconGeometry,
                    Stroke = textMuted,
                    StrokeThickness = 2.2,
                    StrokeStartLineCap = PenLineCap.Round,
                    Stretch = Stretch.Uniform,
                    Width = 8,
                    Height = 8,
                },
            };
            PdfTabDocument capturedTab = tab;
            closeBtn.Click += (_, ev) =>
            {
                ev.Handled = true;
                CloseTab(capturedTab);
            };
            Grid.SetColumn(closeBtn, 2);
            row.Children.Add(closeBtn);

            var tabBorder = new Border
            {
                Height = 29,
                MinWidth = 96,
                MaxWidth = 220,
                Padding = TabItemPadding,
                Margin = TabItemMargin,
                CornerRadius = TabCornerRadius,
                Background = isActive ? cardBg : surfaceBg,
                BorderBrush = isActive ? accent : borderBrush,
                BorderThickness = isActive ? TabActiveBorderThickness : TabInactiveBorderThickness,
                Cursor = Cursors.Hand,
                ToolTip = tab.FilePath,
                Child = row,
            };

            tabBorder.MouseLeftButtonDown += (_, ev) =>
            {
                if (ev.ClickCount == 1 && capturedTab != _activeTab)
                {
                    _ = ActivateTabAsync(capturedTab, isNewOpen: false);
                }
            };
            tabBorder.MouseDown += (_, ev) =>
            {
                if (ev.ChangedButton == MouseButton.Middle)
                {
                    ev.Handled = true;
                    CloseTab(capturedTab);
                }
            };
            tabBorder.MouseRightButtonUp += (_, ev) =>
            {
                ev.Handled = true;
                var menu = new ContextMenu();
                var closeItem = new MenuItem { Header = "Close Tab (Ctrl+W)" };
                closeItem.Click += (_, _) => CloseTab(capturedTab);
                menu.Items.Add(closeItem);

                var closeOthers = new MenuItem { Header = "Close Other Tabs", IsEnabled = _tabs.Count > 1 };
                closeOthers.Click += (_, _) => CloseOtherTabs(capturedTab);
                menu.Items.Add(closeOthers);

                var closeAll = new MenuItem { Header = "Close All Tabs" };
                closeAll.Click += (_, _) => CloseAllTabs();
                menu.Items.Add(closeAll);

                menu.PlacementTarget = tabBorder;
                menu.IsOpen = true;
            };

            TabsContainer.Children.Add(tabBorder);
            if (isActive) activeBorder = tabBorder;
        }

        if (activeBorder != null)
        {
            Border target = activeBorder;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => target.BringIntoView());
        }
    }

    private void TabsScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (TabsScroll.ScrollableWidth > 0)
        {
            TabsScroll.ScrollToHorizontalOffset(TabsScroll.HorizontalOffset - e.Delta * 0.6);
            e.Handled = true;
        }
    }

    // ---- Lazy On-Demand Text Indexing (PdfPig loaded only when needed) ----

    private void RequestPageTextIndex(int pageNumber)
    {
        if (string.IsNullOrEmpty(_currentFilePath) || pageNumber < 1 || pageNumber > _pageCount)
            return;
        if (_textIndex.ContainsKey(pageNumber) || _indexingPages.Contains(pageNumber))
            return;

        _indexingPages.Add(pageNumber);
        _textIndexCts ??= new CancellationTokenSource();
        CancellationToken token = _textIndexCts.Token;
        string path = _currentFilePath;
        string? password = _currentPassword;

        _ = Task.Run(() => PdfTextExtractor.ExtractSinglePage(path, password, pageNumber, token), token)
            .ContinueWith(t =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    _indexingPages.Remove(pageNumber);
                    if (token.IsCancellationRequested || t.IsFaulted || t.IsCanceled) return;
                    if (t.Result != null)
                    {
                        _textIndex[pageNumber] = t.Result;
                    }
                });
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void RequestFullTextIndexForSearch()
    {
        if (_fullTextIndexed || _fullTextIndexingInProgress || string.IsNullOrEmpty(_currentFilePath))
            return;

        _fullTextIndexingInProgress = true;
        _textIndexCts ??= new CancellationTokenSource();
        CancellationToken token = _textIndexCts.Token;
        string path = _currentFilePath;
        string? password = _currentPassword;
        var alreadyIndexed = new HashSet<int>(_textIndex.Keys);

        _ = Task.Run(() => PdfTextExtractor.ExtractMissingPages(path, password, alreadyIndexed, token), token)
            .ContinueWith(t =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    _fullTextIndexingInProgress = false;
                    if (token.IsCancellationRequested || t.IsFaulted || t.IsCanceled) return;

                    foreach (var kv in t.Result)
                    {
                        _textIndex[kv.Key] = kv.Value;
                    }
                    _fullTextIndexed = true;

                    if (!string.IsNullOrWhiteSpace(SearchInput.Text))
                    {
                        ExecuteSearch(jumpToFirst: true);
                    }
                    NativeWinApi.TrimWorkingSet();
                });
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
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
            _cachedPageBytes = 0;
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
        long byteSize = (long)bitmap.PixelWidth * bitmap.PixelHeight * 4L;
        lock (_pageCacheLock)
        {
            if (_pageCacheMap.TryGetValue(key, out var existing))
            {
                _cachedPageBytes -= existing.Value.ByteSize;
                _pageCacheLru.Remove(existing);
                _pageCacheMap.Remove(key);
            }

            var node = _pageCacheLru.AddFirst(new CacheEntry(key, bitmap, byteSize));
            _pageCacheMap[key] = node;
            _cachedPageBytes += byteSize;

            while (_pageCacheLru.Count > 1 &&
                   (_pageCacheLru.Count > MaxCachedPages || _cachedPageBytes > MaxCachedPageBytes))
            {
                var oldest = _pageCacheLru.Last;
                if (oldest == null) break;
                _cachedPageBytes -= oldest.Value.ByteSize;
                _pageCacheMap.Remove(oldest.Value.Key);
                _pageCacheLru.RemoveLast();
            }
        }
    }

    private double GetEffectiveDpiScale() => _cachedDpiScale;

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
        int pagesInRow = 1;

        if (!isContinuous)
        {
            GetNonContinuousSpreadPages(out int p1, out int p2);
            pagesInRow = p2 > 0 ? 2 : 1;

            Size s1 = GetPageSize(p1);
            totalW = sideways ? s1.Height : s1.Width;
            maxH = sideways ? s1.Width : s1.Height;

            if (p2 > 0)
            {
                Size s2 = GetPageSize(p2);
                totalW += sideways ? s2.Height : s2.Width;
                double h2 = sideways ? s2.Width : s2.Height;
                if (h2 > maxH) maxH = h2;
            }
        }

        if (totalW <= 0 || maxH <= 0)
        {
            double pageW = sideways ? _basePageHeight : _basePageWidth;
            double pageH = sideways ? _basePageWidth : _basePageHeight;
            totalW = twoUp ? pageW * 2 : pageW;
            maxH = pageH;
        }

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

    private void GetNonContinuousSpreadPages(out int firstPage, out int secondPage)
    {
        secondPage = 0;
        if (_pageCount <= 0)
        {
            firstPage = 0;
            return;
        }

        int safe = Math.Clamp(_currentPage, 1, _pageCount);
        switch (_layoutMode)
        {
            case PageLayoutMode.Facing:
                firstPage = safe % 2 == 1 ? safe : safe - 1;
                if (firstPage + 1 <= _pageCount) secondPage = firstPage + 1;
                break;
            case PageLayoutMode.Book:
                if (safe == 1)
                {
                    firstPage = 1;
                }
                else
                {
                    firstPage = safe % 2 == 0 ? safe : safe - 1;
                    if (firstPage + 1 <= _pageCount) secondPage = firstPage + 1;
                }
                break;
            default:
                firstPage = safe;
                break;
        }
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
        ReplaceCts(ref _thumbRenderCts);
        ThumbContainer.Children.Clear();
        _thumbSlots.Clear();
        _thumbnailsBuilt = false;

        if (_pdfDoc == null || _pageCount <= 0 || !_sidebarOpen)
            return;

        var pageBorderBrush = (Brush)Application.Current.Resources["PageBorderColor"];
        var textMutedBrush = (Brush)Application.Current.Resources["TextMuted"];

        for (int p = 1; p <= _pageCount; p++)
        {
            int pageNum = p;
            var img = new Image { Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.Linear);
            var imgBorder = new Border
            {
                Background = Brushes.White,
                BorderBrush = pageBorderBrush,
                BorderThickness = BorderThickness1,
                MinWidth = 104,
                MinHeight = 136,
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = img,
            };

            var numLbl = new TextBlock
            {
                Text = pageNum.ToString(CultureInfo.InvariantCulture),
                FontFamily = ConsolasFont,
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = ThumbLabelMargin,
                Foreground = textMutedBrush,
            };

            var stack = new StackPanel();
            stack.Children.Add(imgBorder);
            stack.Children.Add(numLbl);

            var card = new Border
            {
                CornerRadius = ThumbCardCornerRadius,
                Padding = ThumbCardPadding,
                Margin = ThumbCardMargin,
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

        _thumbnailsBuilt = true;
        UpdateActiveHighlights(forceFullRefresh: true);
        _thumbRenderTimer.Start();
    }

    private void ReleaseThumbnailBitmaps()
    {
        CancelAndDispose(ref _thumbRenderCts);
        foreach (var slot in _thumbSlots.Values)
        {
            if (slot.Image.Source != null)
            {
                slot.Image.Source = null;
                slot.Rendered = false;
                slot.Rendering = false;
            }
        }
    }

    private void RebuildViewportPages(int? scrollToPage = null, double? restoreScrollY = null, double? restoreScrollX = null)
    {
        if (_pdfDoc == null || _pageCount <= 0)
        {
            WelcomeCard.Visibility = Visibility.Visible;
            return;
        }

        ReplaceCts(ref _renderCts);
        PagesContainer.Children.Clear();
        _pageSlots.Clear();
        _orderedSlots.Clear();
        _lastHighlightedPage = -1;

        bool sideways = _rotation is 90 or 270;
        double dpiScale = GetEffectiveDpiScale();
        string renderKey = $"{_zoom:F3}:{_rotation}";
        var pageBorderBrush = (Brush)Application.Current.Resources["PageBorderColor"];
        bool isContinuous = _layoutMode == PageLayoutMode.Continuous;

        // Account for PagesContainer.Margin.Top (24px)
        double cumulativeY = PagesContainer.Margin.Top;

        if (isContinuous)
        {
            for (int pageNum = 1; pageNum <= _pageCount; pageNum++)
            {
                double rowHeight = AddRowToViewport(pageNum, 0, cumulativeY, sideways, dpiScale, renderKey, pageBorderBrush, ContinuousRowMargin);
                cumulativeY += rowHeight + 20.0;
            }
        }
        else
        {
            GetNonContinuousSpreadPages(out int p1, out int p2);
            if (p1 > 0)
            {
                AddRowToViewport(p1, p2, cumulativeY, sideways, dpiScale, renderKey, pageBorderBrush, ZeroThickness);
            }
        }

        UpdateActiveHighlights(forceFullRefresh: true);
        SyncToolbarState();

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            ViewportScroll.UpdateLayout();
            if (restoreScrollX.HasValue)
            {
                ViewportScroll.ScrollToHorizontalOffset(Math.Clamp(restoreScrollX.Value, 0, ViewportScroll.ScrollableWidth));
            }
            else
            {
                ViewportScroll.ScrollToHorizontalOffset(ViewportScroll.ScrollableWidth / 2.0);
            }

            if (restoreScrollY.HasValue)
            {
                _programmaticScroll = true;
                ViewportScroll.ScrollToVerticalOffset(Math.Clamp(restoreScrollY.Value, 0, ViewportScroll.ScrollableHeight));
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () => _programmaticScroll = false);
            }
            else if (scrollToPage.HasValue && _layoutMode == PageLayoutMode.Continuous)
            {
                ScrollToPageWidget(scrollToPage.Value);
            }
            _ = RenderVisiblePagesAsync();
        });
    }

    private double AddRowToViewport(
        int page1,
        int page2,
        double topY,
        bool sideways,
        double dpiScale,
        string renderKey,
        Brush pageBorderBrush,
        Thickness rowMargin)
    {
        var rowPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = rowMargin,
        };

        double maxRowHeight = AddPageToRow(rowPanel, page1, topY, sideways, dpiScale, renderKey, pageBorderBrush);
        if (page2 > 0)
        {
            double h2 = AddPageToRow(rowPanel, page2, topY, sideways, dpiScale, renderKey, pageBorderBrush);
            if (h2 > maxRowHeight) maxRowHeight = h2;
        }

        PagesContainer.Children.Add(rowPanel);
        return maxRowHeight + 2.0; // Frame top+bottom border
    }

    private double AddPageToRow(
        StackPanel rowPanel,
        int pageNum,
        double topY,
        bool sideways,
        double dpiScale,
        string renderKey,
        Brush pageBorderBrush)
    {
        Size pageSize = GetPageSize(pageNum);
        double w = Math.Max(40, Math.Round((sideways ? pageSize.Height : pageSize.Width) * _zoom));
        double h = Math.Max(40, Math.Round((sideways ? pageSize.Width : pageSize.Height) * _zoom));

        var img = new Image { Width = w, Height = h, Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.Fant);

        var placeholder = new TextBlock
        {
            Text = $"Page {pageNum}",
            FontFamily = ConsolasFont,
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

        var overlay = new PageOverlayVisual(
            pageNum,
            _highlights,
            _searchMatches,
            () => _activeMatchIndex,
            () => _rotation,
            () => (_selectedPage, _selectedRects),
            GetLiveDragBox)
        {
            Width = w,
            Height = h,
            Cursor = Cursors.Arrow,
        };

        int captured = pageNum;
        overlay.MouseLeftButtonDown += (_, ev) => Overlay_MouseLeftButtonDown(captured, overlay, ev);
        overlay.MouseMove += (_, ev) => Overlay_MouseMove(captured, overlay, ev);
        overlay.MouseLeftButtonUp += (_, ev) => Overlay_MouseLeftButtonUp(captured, overlay, ev);
        overlay.MouseRightButtonUp += (_, ev) => Overlay_MouseRightButtonUp(captured, overlay, ev);

        var inner = new Grid { Width = w, Height = h, Background = Brushes.White };
        inner.Children.Add(placeholder);
        inner.Children.Add(img);
        inner.Children.Add(overlay);

        var frame = new Border
        {
            Background = Brushes.White,
            BorderBrush = pageBorderBrush,
            BorderThickness = BorderThickness1,
            Margin = PageFrameMargin,
            Child = inner,
        };

        rowPanel.Children.Add(frame);
        var slot = new PageSlot
        {
            PageNumber = pageNum,
            Frame = frame,
            Image = img,
            Overlay = overlay,
            Placeholder = placeholder,
            LogicalWidth = w,
            LogicalHeight = h,
            TopY = topY,
            RenderedKey = cachedBmp != null ? renderKey : null,
        };
        _pageSlots[pageNum] = slot;
        _orderedSlots.Add(slot);
        return h;
    }

    private (bool IsBoxDragging, int DragPage, Rect BoxRect) GetLiveDragBox()
    {
        if (!_isDragging || !_isBoxSelecting)
            return (false, 0, Rect.Empty);

        double left = Math.Min(_dragStart.X, _dragCurrent.X);
        double top = Math.Min(_dragStart.Y, _dragCurrent.Y);
        double rw = Math.Abs(_dragCurrent.X - _dragStart.X);
        double rh = Math.Abs(_dragCurrent.Y - _dragStart.Y);
        return (true, _dragPageNumber, new Rect(left, top, rw, rh));
    }

    // ---- Page Overlay Redraw (Zero-Allocation Retained Visual Invalidation) ----

    private void RedrawAllPageOverlays()
    {
        for (int i = 0; i < _orderedSlots.Count; i++)
        {
            _orderedSlots[i].Overlay.InvalidateVisual();
        }
    }

    private void ClearSelection()
    {
        _selectedPage = 0;
        _selectedText = string.Empty;
        _selectedRects.Clear();
        _selAnchorGlyph = -1;
        _lastDragFocusGlyph = -1;
    }

    private (float X, float Y) DisplayPointToUnrotatedNorm(Point pt, PageOverlayVisual overlay)
    {
        float nx = (float)Math.Clamp(pt.X / Math.Max(1.0, overlay.Width), 0.0, 1.0);
        float ny = (float)Math.Clamp(pt.Y / Math.Max(1.0, overlay.Height), 0.0, 1.0);
        if (_rotation == 0) return (nx, ny);
        NormRectF inv = PageTextIndex.RotateRectInverse(new NormRectF(nx, ny, 0f, 0f), _rotation);
        return (inv.X, inv.Y);
    }

    /// <summary>
    /// Fast line-indexed glyph hit test (checks ~40 visual lines instead of scanning all 3,000+ glyphs).
    /// </summary>
    private int FindNearestGlyphIndex(int pageNum, float ux, float uy, bool requireNearText = false)
    {
        if (!_textIndex.TryGetValue(pageNum, out var index) || index.Glyphs.Length == 0)
            return -1;

        var lines = index.Lines;
        var glyphs = index.Glyphs;
        int bestIdx = -1;
        float bestScore = float.MaxValue;

        for (int li = 0; li < lines.Length; li++)
        {
            ref readonly TextLineSpan line = ref lines[li];
            float lineDy = uy < line.MinY ? line.MinY - uy : (uy > line.MaxY ? uy - line.MaxY : 0f);
            float lineH = line.MaxY - line.MinY;

            if (requireNearText && lineDy > MathF.Max(0.012f, lineH * 0.85f))
                continue;
            if (!requireNearText && lineDy * 8f > bestScore)
                continue;

            int endGlyph = line.FirstGlyph + line.GlyphCount;
            for (int i = line.FirstGlyph; i < endGlyph; i++)
            {
                ref readonly GlyphEntry g = ref glyphs[i];
                float dx = ux < g.X ? g.X - ux : (ux > g.X + g.W ? ux - (g.X + g.W) : 0f);
                float dy = uy < g.Y ? g.Y - uy : (uy > g.Y + g.H ? uy - (g.Y + g.H) : 0f);

                if (requireNearText && (dx > MathF.Max(0.015f, g.H * 1.1f) || dy > MathF.Max(0.012f, g.H * 0.85f)))
                    continue;

                float score = dy * 8f + dx;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestIdx = i;
                }
            }
        }

        return bestIdx;
    }

    private void ApplyGlyphRangeSelection(int pageNum, int idxA, int idxB)
    {
        if (!_textIndex.TryGetValue(pageNum, out var index) || index.Glyphs.Length == 0 || idxA < 0 || idxB < 0)
        {
            ClearSelection();
            return;
        }

        var glyphs = index.Glyphs;
        int start = Math.Clamp(Math.Min(idxA, idxB), 0, glyphs.Length - 1);
        int end = Math.Clamp(Math.Max(idxA, idxB), 0, glyphs.Length - 1);

        var sb = new StringBuilder(end - start + 16);
        _selectedRects.Clear();

        int currentLine = -1;
        float minX = 0, minY = 0, maxX = 0, maxY = 0;
        int prevGlyphIdx = -1;

        for (int i = start; i <= end; i++)
        {
            ref readonly GlyphEntry g = ref glyphs[i];
            if (g.LineIndex != currentLine)
            {
                if (currentLine != -1)
                {
                    _selectedRects.Add(new NormRectF(minX, minY, MathF.Max(0.004f, maxX - minX), MathF.Max(0.008f, maxY - minY)));
                    sb.AppendLine();
                }
                currentLine = g.LineIndex;
                minX = g.X;
                minY = g.Y;
                maxX = g.X + g.W;
                maxY = g.Y + g.H;
                prevGlyphIdx = -1;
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

            ReadOnlySpan<char> gText = index.GetGlyphSpan(i);
            if (prevGlyphIdx >= 0)
            {
                ref readonly GlyphEntry pr = ref glyphs[prevGlyphIdx];
                float gap = g.X - (pr.X + pr.W);
                float refH = MathF.Max(pr.H, g.H);
                if (gap > refH * 1.35f)
                    sb.Append('\t');
                else if (gap > refH * 0.25f && gText.Length > 0 && !char.IsWhiteSpace(gText[0]))
                    sb.Append(' ');
            }

            sb.Append(gText);
            prevGlyphIdx = i;
        }

        if (currentLine != -1)
        {
            _selectedRects.Add(new NormRectF(minX, minY, MathF.Max(0.004f, maxX - minX), MathF.Max(0.008f, maxY - minY)));
        }

        _selectedPage = pageNum;
        _selectedText = sb.ToString().Trim();
    }

    private static bool IsWordChar(ReadOnlySpan<char> s)
    {
        if (s.IsEmpty) return false;
        char c = s[0];
        return char.IsLetterOrDigit(c) || c == '_';
    }

    private void SelectWordOrLineAt(int pageNum, int glyphIdx, bool wholeLine)
    {
        if (!_textIndex.TryGetValue(pageNum, out var index) || glyphIdx < 0 || glyphIdx >= index.Glyphs.Length)
            return;

        var glyphs = index.Glyphs;
        ushort lineIdx = glyphs[glyphIdx].LineIndex;
        int start = glyphIdx;
        int end = glyphIdx;

        if (wholeLine)
        {
            while (start > 0 && glyphs[start - 1].LineIndex == lineIdx) start--;
            while (end + 1 < glyphs.Length && glyphs[end + 1].LineIndex == lineIdx) end++;
        }
        else
        {
            bool targetWord = IsWordChar(index.GetGlyphSpan(glyphIdx));
            while (start > 0 && glyphs[start - 1].LineIndex == lineIdx)
            {
                ref readonly GlyphEntry prev = ref glyphs[start - 1];
                ref readonly GlyphEntry curr = ref glyphs[start];
                float gap = curr.X - (prev.X + prev.W);
                if (gap > MathF.Max(prev.H, curr.H) * 0.3f || IsWordChar(index.GetGlyphSpan(start - 1)) != targetWord) break;
                start--;
            }
            while (end + 1 < glyphs.Length && glyphs[end + 1].LineIndex == lineIdx)
            {
                ref readonly GlyphEntry curr = ref glyphs[end];
                ref readonly GlyphEntry next = ref glyphs[end + 1];
                float gap = next.X - (curr.X + curr.W);
                if (gap > MathF.Max(curr.H, next.H) * 0.3f || IsWordChar(index.GetGlyphSpan(end + 1)) != targetWord) break;
                end++;
            }
        }

        ApplyGlyphRangeSelection(pageNum, start, end);
        RedrawAllPageOverlays();
    }

    private string? FindLinkAt(int pageNum, float ux, float uy)
    {
        if (!_textIndex.TryGetValue(pageNum, out var index) || index.Links.Length == 0)
            return null;

        PageLink[] links = index.Links;
        for (int i = 0; i < links.Length; i++)
        {
            NormRectF[] rects = links[i].Rects;
            for (int j = 0; j < rects.Length; j++)
            {
                NormRectF r = rects[j];
                if (ux >= r.X && ux <= r.X + r.W && uy >= r.Y && uy <= r.Y + r.H)
                    return links[i].Url;
            }
        }
        return null;
    }

    private void OpenExternalUrl(string rawUrl)
    {
        if (!PdfTextExtractor.TryValidateExternalUri(rawUrl, out Uri? uri) || uri == null)
            return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true,
            });
            ShowToast($"Opened link: {uri.Host}");
        }
        catch (Exception ex)
        {
            ShowWarning($"Could not open link:\n{ex.Message}");
        }
    }

    private void Overlay_MouseLeftButtonDown(int pageNum, PageOverlayVisual overlay, MouseButtonEventArgs e)
    {
        Keyboard.ClearFocus();
        SetActivePageOnly(pageNum);
        RequestPageTextIndex(pageNum);

        Point pt = e.GetPosition(overlay);
        var (ux, uy) = DisplayPointToUnrotatedNorm(pt, overlay);

        if (e.ClickCount == 2 || e.ClickCount == 3)
        {
            _pendingLinkUrl = null;
            int hit = FindNearestGlyphIndex(pageNum, ux, uy, requireNearText: true);
            if (hit >= 0)
            {
                SelectWordOrLineAt(pageNum, hit, wholeLine: e.ClickCount == 3);
                e.Handled = true;
                return;
            }
        }

        bool altHeld = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        _pendingLinkUrl = !altHeld && e.ClickCount == 1 ? FindLinkAt(pageNum, ux, uy) : null;
        _isDragging = true;
        _isBoxSelecting = altHeld;
        _dragPageNumber = pageNum;
        _dragStart = pt;
        _dragCurrent = pt;
        ClearSelection();

        if (!altHeld)
        {
            _selAnchorGlyph = FindNearestGlyphIndex(pageNum, ux, uy, requireNearText: false);
            _lastDragFocusGlyph = _selAnchorGlyph;
        }

        RedrawAllPageOverlays();
        overlay.CaptureMouse();
        e.Handled = true;
    }

    private void Overlay_MouseMove(int pageNum, PageOverlayVisual overlay, MouseEventArgs e)
    {
        Point pt = e.GetPosition(overlay);

        if (!_isDragging)
        {
            if (!_textIndex.ContainsKey(pageNum))
            {
                RequestPageTextIndex(pageNum);
                return;
            }

            var (ux, uy) = DisplayPointToUnrotatedNorm(pt, overlay);
            string? hoveredLink = (Keyboard.Modifiers & ModifierKeys.Alt) == 0 ? FindLinkAt(pageNum, ux, uy) : null;
            bool overText = hoveredLink == null && FindNearestGlyphIndex(pageNum, ux, uy, requireNearText: true) >= 0;

            if (_pageSlots.TryGetValue(pageNum, out var hoverSlot) &&
                (hoverSlot.LastHoveredLink != hoveredLink || hoverSlot.LastHoverOverText != overText))
            {
                hoverSlot.LastHoveredLink = hoveredLink;
                hoverSlot.LastHoverOverText = overText;
                if (hoveredLink != null)
                {
                    overlay.Cursor = Cursors.Hand;
                    overlay.ToolTip = hoveredLink;
                }
                else
                {
                    overlay.ToolTip = null;
                    overlay.Cursor = overText ? Cursors.IBeam : Cursors.Arrow;
                }
            }
            return;
        }

        if (_dragPageNumber != pageNum) return;

        _dragCurrent = new Point(
            Math.Clamp(pt.X, 0, overlay.Width),
            Math.Clamp(pt.Y, 0, overlay.Height));

        if (_isBoxSelecting)
        {
            overlay.InvalidateVisual();
            return;
        }

        if (_selAnchorGlyph >= 0 && (_dragCurrent - _dragStart).Length >= 3.0)
        {
            _pendingLinkUrl = null;
            var (ux, uy) = DisplayPointToUnrotatedNorm(_dragCurrent, overlay);
            int focusIdx = FindNearestGlyphIndex(pageNum, ux, uy, requireNearText: false);
            if (focusIdx >= 0 && focusIdx != _lastDragFocusGlyph)
            {
                _lastDragFocusGlyph = focusIdx;
                ApplyGlyphRangeSelection(pageNum, _selAnchorGlyph, focusIdx);
                overlay.InvalidateVisual();
            }
        }
    }

    private void Overlay_MouseLeftButtonUp(int pageNum, PageOverlayVisual overlay, MouseButtonEventArgs e)
    {
        if (!_isDragging || _dragPageNumber != pageNum) return;
        _isDragging = false;
        string? clickedLink = _pendingLinkUrl;
        _pendingLinkUrl = null;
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
                var displayNorm = new NormRectF(
                    (float)(left / Math.Max(1.0, overlay.Width)),
                    (float)(top / Math.Max(1.0, overlay.Height)),
                    (float)(rw / Math.Max(1.0, overlay.Width)),
                    (float)(rh / Math.Max(1.0, overlay.Height)));
                NormRectF unrotated = _rotation != 0
                    ? PageTextIndex.RotateRectInverse(displayNorm, _rotation)
                    : displayNorm;
                ExtractSelectionFromRect(pageNum, unrotated);
            }
            RedrawAllPageOverlays();
            return;
        }

        if ((_dragCurrent - _dragStart).Length < 3.0)
        {
            ClearSelection();
            RedrawAllPageOverlays();
            if (!string.IsNullOrEmpty(clickedLink))
            {
                OpenExternalUrl(clickedLink);
            }
            return;
        }
        RedrawAllPageOverlays();
    }

    /// <summary>
    /// Single-pass zero-LINQ rectangular selection extractor (glyphs are already sorted by LineIndex then X).
    /// </summary>
    private void ExtractSelectionFromRect(int pageNum, NormRectF box)
    {
        _selectedPage = pageNum;
        _selectedText = string.Empty;
        _selectedRects.Clear();

        if (!_textIndex.TryGetValue(pageNum, out var index) || index.Glyphs.Length == 0)
            return;

        float boxRight = box.X + box.W;
        float boxBottom = box.Y + box.H;
        var glyphs = index.Glyphs;
        var sb = new StringBuilder(64);

        int currentLine = -1;
        float minX = 0, minY = 0, maxX = 0, maxY = 0;
        int prevOnLineIdx = -1;

        for (int i = 0; i < glyphs.Length; i++)
        {
            ref readonly GlyphEntry g = ref glyphs[i];
            float cx = g.X + g.W * 0.5f;
            float cy = g.Y + g.H * 0.5f;
            if (cx < box.X || cx > boxRight || cy < box.Y || cy > boxBottom)
                continue;

            if (g.LineIndex != currentLine)
            {
                if (currentLine != -1)
                {
                    _selectedRects.Add(new NormRectF(minX, minY, MathF.Max(0.004f, maxX - minX), MathF.Max(0.008f, maxY - minY)));
                    sb.AppendLine();
                }
                currentLine = g.LineIndex;
                minX = g.X;
                minY = g.Y;
                maxX = g.X + g.W;
                maxY = g.Y + g.H;
                prevOnLineIdx = -1;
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

            ReadOnlySpan<char> gText = index.GetGlyphSpan(i);
            if (prevOnLineIdx >= 0)
            {
                ref readonly GlyphEntry prev = ref glyphs[prevOnLineIdx];
                float gap = g.X - (prev.X + prev.W);
                float refH = MathF.Max(prev.H, g.H);
                if (gap > refH * 1.35f)
                    sb.Append('\t');
                else if (gap > refH * 0.25f && gText.Length > 0 && !char.IsWhiteSpace(gText[0]))
                    sb.Append(' ');
            }

            sb.Append(gText);
            prevOnLineIdx = i;
        }

        if (currentLine != -1)
        {
            _selectedRects.Add(new NormRectF(minX, minY, MathF.Max(0.004f, maxX - minX), MathF.Max(0.008f, maxY - minY)));
            _selectedText = sb.ToString().Trim();
        }
    }

    private void Overlay_MouseRightButtonUp(int pageNum, PageOverlayVisual overlay, MouseButtonEventArgs e)
    {
        SetActivePageOnly(pageNum);
        Point pt = e.GetPosition(overlay);
        float nx = (float)(pt.X / Math.Max(1.0, overlay.Width));
        float ny = (float)(pt.Y / Math.Max(1.0, overlay.Height));

        int clickedHighlightId = 0;
        int pageHighlightCount = 0;
        for (int i = _highlights.Count - 1; i >= 0; i--)
        {
            var hl = _highlights[i];
            if (hl.PageNumber != pageNum) continue;
            pageHighlightCount++;
            if (clickedHighlightId == 0)
            {
                var rects = hl.Rects;
                for (int j = 0; j < rects.Length; j++)
                {
                    NormRectF rot = _rotation != 0 ? PageTextIndex.RotateRectForward(rects[j], _rotation) : rects[j];
                    if (nx >= rot.X && nx <= rot.X + rot.W && ny >= rot.Y && ny <= rot.Y + rot.H)
                    {
                        clickedHighlightId = hl.Id;
                        break;
                    }
                }
            }
        }

        bool hasSelectedText = !string.IsNullOrEmpty(_selectedText);
        bool hasSelectionOnPage = _selectedPage == pageNum && _selectedRects.Count > 0;

        var menu = new ContextMenu();

        var (ux, uy) = DisplayPointToUnrotatedNorm(pt, overlay);
        string? linkUrl = FindLinkAt(pageNum, ux, uy);
        if (linkUrl != null)
        {
            string capturedUrl = linkUrl;
            var openLinkItem = new MenuItem { Header = "Open Link in Browser" };
            openLinkItem.Click += (_, _) => OpenExternalUrl(capturedUrl);
            menu.Items.Add(openLinkItem);

            var copyLinkItem = new MenuItem { Header = "Copy Link Address" };
            copyLinkItem.Click += (_, _) =>
            {
                try
                {
                    if (!NativeWinApi.TrySetClipboardText(_hwnd, capturedUrl))
                    {
                        Clipboard.SetText(capturedUrl);
                    }
                    ShowToast("Copied link address to clipboard");
                }
                catch (Exception ex)
                {
                    ShowWarning($"Could not copy link:\n{ex.Message}");
                }
            };
            menu.Items.Add(copyLinkItem);
            menu.Items.Add(new Separator());
        }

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
                    Id = ++_nextHighlightId,
                    PageNumber = pageNum,
                    Rects = _selectedRects.ToArray(),
                });
                ClearSelection();
                RedrawAllPageOverlays();
            }
        };
        menu.Items.Add(hlSelItem);

        if (clickedHighlightId != 0)
        {
            int targetId = clickedHighlightId;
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
            if (!NativeWinApi.TrySetClipboardText(_hwnd, _selectedText))
            {
                Clipboard.SetText(_selectedText);
            }
            ShowToast("Copied text to clipboard");
        }
        catch (Exception ex)
        {
            ShowWarning($"Could not copy text:\n{ex.Message}");
        }
    }

    private async Task<BitmapSource> RenderWholePageWithHighlightsAsync(int pageNumber)
    {
        if (_pdfDoc == null) throw new InvalidOperationException("No document loaded.");
        Size pageSize = GetPageSize(pageNumber);
        bool sideways = _rotation is 90 or 270;
        double baseW = sideways ? pageSize.Height : pageSize.Width;
        double baseH = sideways ? pageSize.Width : pageSize.Height;
        double targetW = Math.Round(baseW * 2.2);
        double targetH = Math.Round(baseH * 2.2);

        BitmapSource rawBmp = await RenderPdfPageBitmapAsync(pageNumber, targetW, targetH, _rotation);

        bool hasPageHighlight = false;
        for (int i = 0; i < _highlights.Count; i++)
        {
            if (_highlights[i].PageNumber == pageNumber)
            {
                hasPageHighlight = true;
                break;
            }
        }
        if (!hasPageHighlight) return rawBmp;

        int pxW = rawBmp.PixelWidth;
        int pxH = rawBmp.PixelHeight;
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawImage(rawBmp, new Rect(0, 0, pxW, pxH));
            for (int i = 0; i < _highlights.Count; i++)
            {
                var hl = _highlights[i];
                if (hl.PageNumber != pageNumber) continue;
                var rects = hl.Rects;
                for (int j = 0; j < rects.Length; j++)
                {
                    NormRectF rot = _rotation != 0 ? PageTextIndex.RotateRectForward(rects[j], _rotation) : rects[j];
                    dc.DrawRectangle(PageOverlayVisual.HighlightFillBrush, null, new Rect(rot.X * pxW, rot.Y * pxH, rot.W * pxW, rot.H * pxH));
                }
            }
        }

        var composed = new RenderTargetBitmap(pxW, pxH, 96, 96, PixelFormats.Pbgra32);
        composed.Render(visual);
        composed.Freeze();
        return composed;
    }

    private static Task SaveBitmapAsPngAsync(BitmapSource bmp, string outputPath)
    {
        return Task.Run(() =>
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(outputPath);
            encoder.Save(fs);
        });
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
            ShowError($"Screenshot failed:\n{ex.Message}");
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
            await SaveBitmapAsPngAsync(bmp, dlg.FileName);
            ShowToast($"Saved Page {pageNumber} screenshot");
        }
        catch (Exception ex)
        {
            ShowError($"Could not save screenshot:\n{ex.Message}");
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

            int digits = Math.Max(2, _pageCount.ToString(CultureInfo.InvariantCulture).Length);
            string padFormat = new string('0', digits);

            for (int p = 1; p <= _pageCount; p++)
            {
                ShowToast($"Saving page {p}/{_pageCount}...");
                BitmapSource bmp = await RenderWholePageWithHighlightsAsync(p);
                string outPath = IoPath.Combine(destFolder, $"{baseName}-page-{p.ToString(padFormat, CultureInfo.InvariantCulture)}.png");
                await SaveBitmapAsPngAsync(bmp, outPath);
            }

            NativeWinApi.TrimWorkingSet();

            string folderLabel = IoPath.GetFileName(destFolder.TrimEnd(IoPath.DirectorySeparatorChar, IoPath.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(folderLabel)) folderLabel = destFolder;
            ShowToast($"Saved {_pageCount} page screenshots to {folderLabel}");
        }
        catch (Exception ex)
        {
            ShowError($"Could not save whole file screenshots:\n{ex.Message}");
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

        if (!_fullTextIndexed)
        {
            RequestFullTextIndexForSearch();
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

                NormRectF[] matchRects = PageTextIndex.ComputeRectsForCharRange(idx.Glyphs, idx.CharToGlyph, found, query.Length);
                if (matchRects.Length > 0)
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
            SearchCountText.Text = _fullTextIndexingInProgress ? "..." : "0/0";
            BtnFindPrev.IsEnabled = false;
            BtnFindNext.IsEnabled = false;
            RedrawAllPageOverlays();
        }
    }

    private void NavigateToSearchMatch(int index)
    {
        if (_searchMatches.Count == 0) return;
        _activeMatchIndex = ((index % _searchMatches.Count) + _searchMatches.Count) % _searchMatches.Count;
        SearchCountText.Text = $"{_activeMatchIndex + 1}/{_searchMatches.Count}";
        var match = _searchMatches[_activeMatchIndex];
        JumpToPage(match.PageNumber);
        RedrawAllPageOverlays();

        if (_layoutMode == PageLayoutMode.Continuous && _pageSlots.TryGetValue(match.PageNumber, out var slot) && match.Rects.Length > 0)
        {
            NormRectF rot = _rotation != 0 ? PageTextIndex.RotateRectForward(match.Rects[0], _rotation) : match.Rects[0];
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                double matchY = slot.TopY + rot.Y * slot.LogicalHeight;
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

        return await Task.Run(async () =>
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

                BitmapImage bmp;
                using (var winStream = new InMemoryRandomAccessStream())
                {
                    await page.RenderToStreamAsync(winStream, options).AsTask(token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    winStream.Seek(0);

                    using Stream netStream = winStream.AsStreamForRead();
                    bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = netStream;
                    bmp.EndInit();
                    bmp.Freeze();
                }

                BitmapSource finalBmp = bmp;
                if (rotationDeg != 0)
                {
                    RotateTransform rotTransform = rotationDeg switch
                    {
                        90 => Rotate90,
                        180 => Rotate180,
                        270 => Rotate270,
                        _ => CreateFrozenRotate(rotationDeg),
                    };
                    var rotated = new TransformedBitmap(bmp, rotTransform);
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
                pool.Return();
            }
        }, token).ConfigureAwait(false);
    }

    private async Task RenderVisiblePagesAsync()
    {
        if (_pdfDoc == null || _renderPool == null || _orderedSlots.Count == 0) return;
        CancellationToken token = _renderCts?.Token ?? CancellationToken.None;
        double dpiScale = GetEffectiveDpiScale();
        int rotation = _rotation;
        string key = $"{_zoom:F3}:{rotation}";

        double vOffset = ViewportScroll.VerticalOffset;
        double vHeight = ViewportScroll.ViewportHeight;
        double viewTop = vOffset - ViewportPreloadMargin;
        double viewBottom = vOffset + vHeight + ViewportPreloadMargin;
        double evictTop = vOffset - OffscreenPageEvictMargin;
        double evictBottom = vOffset + vHeight + OffscreenPageEvictMargin;
        double viewMid = vOffset + vHeight * 0.5;

        var candidates = new List<(PageSlot Slot, double Dist)>(8);
        for (int i = 0; i < _orderedSlots.Count; i++)
        {
            if (token.IsCancellationRequested) return;
            PageSlot slot = _orderedSlots[i];
            double top = slot.TopY;
            double bot = top + slot.LogicalHeight;

            if (bot < viewTop || top > viewBottom)
            {
                // Release strong bitmap references on far off-screen pages so LRU eviction actually frees RAM
                if ((bot < evictTop || top > evictBottom) && slot.Image.Source != null && slot.RenderingKey == null)
                {
                    slot.Image.Source = null;
                    slot.RenderedKey = null;
                    slot.Placeholder.Visibility = Visibility.Visible;
                }
                continue;
            }

            if (slot.RenderedKey == key || slot.RenderingKey == key) continue;
            double slotMid = (top + bot) * 0.5;
            candidates.Add((slot, Math.Abs(slotMid - viewMid)));
        }

        candidates.Sort(static (a, b) => a.Dist.CompareTo(b.Dist));

        if (candidates.Count > 0)
        {
            Interlocked.Increment(ref _viewportRenderPending);
            try
            {
                var tasks = new List<Task>(candidates.Count);
                for (int i = 0; i < candidates.Count; i++)
                {
                    PageSlot slot = candidates[i].Slot;
                    if (token.IsCancellationRequested || slot.RenderedKey == key || slot.RenderingKey == key) continue;
                    slot.RenderingKey = key;
                    tasks.Add(RenderSingleSlotAsync(slot));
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
        if (Volatile.Read(ref _cachedPageBytes) > (MaxCachedPageBytes * 3) / 4) return;

        int[] prefetchBuf = new int[2];
        int prefetchCount = 0;

        void AddUnique(int pageNum)
        {
            if (pageNum < 1 || pageNum > _pageCount || pageNum == _currentPage) return;
            for (int i = 0; i < prefetchCount; i++)
                if (prefetchBuf[i] == pageNum) return;
            if (prefetchCount < prefetchBuf.Length)
                prefetchBuf[prefetchCount++] = pageNum;
        }

        if (_layoutMode == PageLayoutMode.Continuous)
        {
            AddUnique(_currentPage + 1);
        }
        else
        {
            int next = GetNextPageForLayout();
            AddUnique(next);
            if (_layoutMode is PageLayoutMode.Facing or PageLayoutMode.Book)
                AddUnique(next + 1);
        }

        if (prefetchCount == 0) return;

        bool sideways = _rotation is 90 or 270;
        double zoom = _zoom;
        int rotation = _rotation;

        var tasks = new List<Task>(prefetchCount);
        for (int i = 0; i < prefetchCount; i++)
        {
            if (token.IsCancellationRequested || Volatile.Read(ref _viewportRenderPending) > 0) return;

            int capturedPage = prefetchBuf[i];
            Size pageSize = GetPageSize(capturedPage);
            double w = Math.Max(40, Math.Round((sideways ? pageSize.Height : pageSize.Width) * zoom));
            double h = Math.Max(40, Math.Round((sideways ? pageSize.Width : pageSize.Height) * zoom));

            tasks.Add(Task.Run(async () =>
            {
                if (token.IsCancellationRequested || Volatile.Read(ref _viewportRenderPending) > 0) return;
                NativeWinApi.SetCurrentThreadBelowNormal(true);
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
                finally
                {
                    NativeWinApi.SetCurrentThreadBelowNormal(false);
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
        if (_pdfDoc == null || _renderPool == null || !_sidebarOpen || !_thumbnailsBuilt) return;
        if (Volatile.Read(ref _viewportRenderPending) > 0)
        {
            _thumbRenderTimer.Start();
            return;
        }

        CancellationToken token = _thumbRenderCts?.Token ?? CancellationToken.None;
        double vOffset = ThumbScroll.VerticalOffset;
        double vHeight = ThumbScroll.ViewportHeight;
        double viewTop = vOffset - 260;
        double viewBottom = vOffset + vHeight + 260;
        double evictTop = vOffset - OffscreenThumbEvictMargin;
        double evictBottom = vOffset + vHeight + OffscreenThumbEvictMargin;
        bool sideways = _rotation is 90 or 270;
        int rotation = _rotation;

        var visibleThumbs = new List<(ThumbSlot Slot, double Tw, double Th)>(16);
        foreach (var slot in _thumbSlots.Values)
        {
            if (token.IsCancellationRequested) return;
            if (!ThumbContainer.IsAncestorOf(slot.Card)) continue;

            double posY = slot.Card.TransformToAncestor(ThumbContainer).Transform(new Point(0, 0)).Y;
            if (posY + 180 < viewTop || posY > viewBottom)
            {
                if (slot.Rendered && !slot.Rendering && (posY + 180 < evictTop || posY > evictBottom))
                {
                    slot.Image.Source = null;
                    slot.Rendered = false;
                }
                continue;
            }

            if (slot.Rendered || slot.Rendering) continue;

            Size pageSize = GetPageSize(slot.PageNumber);
            double pw = sideways ? pageSize.Height : pageSize.Width;
            double ph = sideways ? pageSize.Width : pageSize.Height;
            double scale = 148.0 / Math.Max(pw, ph);
            slot.Rendering = true;
            visibleThumbs.Add((slot, pw * scale, ph * scale));
        }

        if (visibleThumbs.Count == 0) return;

        using var thumbGate = new SemaphoreSlim(Math.Min(2, MaxRenderWorkers));
        var tasks = new List<Task>(visibleThumbs.Count);
        for (int i = 0; i < visibleThumbs.Count; i++)
        {
            var item = visibleThumbs[i];
            tasks.Add(RenderSingleThumbAsync(item.Slot, item.Tw, item.Th));
        }

        await Task.WhenAll(tasks);

        async Task RenderSingleThumbAsync(ThumbSlot slot, double tw, double th)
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
                        slot.PageNumber,
                        tw,
                        th,
                        rotation,
                        token,
                        useCache: false);
                    if (token.IsCancellationRequested) return;

                    slot.Image.Width = tw;
                    slot.Image.Height = th;
                    slot.Image.Source = bmp;
                    slot.ImageBorder.MinWidth = 0;
                    slot.ImageBorder.MinHeight = 0;
                    slot.Rendered = true;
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
                slot.Rendering = false;
            }
        }
    }

    private void UpdateActiveHighlights(bool forceFullRefresh = false)
    {
        var activeBg = (Brush)Application.Current.Resources["ActiveBg"];
        var activeFg = (Brush)Application.Current.Resources["ActiveFg"];
        var accent = (Brush)Application.Current.Resources["AccentBrush"];
        var pageBorder = (Brush)Application.Current.Resources["PageBorderColor"];
        var textMuted = (Brush)Application.Current.Resources["TextMuted"];

        if (forceFullRefresh || _lastHighlightedPage < 0)
        {
            for (int i = 0; i < _orderedSlots.Count; i++)
            {
                PageSlot slot = _orderedSlots[i];
                slot.Frame.BorderBrush = slot.PageNumber == _currentPage ? accent : pageBorder;
            }

            foreach (var slot in _thumbSlots.Values)
            {
                ApplyThumbActiveStyle(slot, slot.PageNumber == _currentPage, activeBg, activeFg, accent, pageBorder, textMuted);
            }
        }
        else if (_lastHighlightedPage != _currentPage)
        {
            if (_pageSlots.TryGetValue(_lastHighlightedPage, out var prevPage))
                prevPage.Frame.BorderBrush = pageBorder;
            if (_pageSlots.TryGetValue(_currentPage, out var currPage))
                currPage.Frame.BorderBrush = accent;

            if (_thumbSlots.TryGetValue(_lastHighlightedPage, out var prevThumb))
                ApplyThumbActiveStyle(prevThumb, false, activeBg, activeFg, accent, pageBorder, textMuted);
            if (_thumbSlots.TryGetValue(_currentPage, out var currThumb))
                ApplyThumbActiveStyle(currThumb, true, activeBg, activeFg, accent, pageBorder, textMuted);
        }

        _lastHighlightedPage = _currentPage;
    }

    private static void ApplyThumbActiveStyle(
        ThumbSlot slot,
        bool active,
        Brush activeBg,
        Brush activeFg,
        Brush accent,
        Brush pageBorder,
        Brush textMuted)
    {
        slot.Card.Background = active ? activeBg : Brushes.Transparent;
        slot.ImageBorder.BorderBrush = active ? accent : pageBorder;
        slot.ImageBorder.BorderThickness = active ? BorderThickness2 : BorderThickness1;
        slot.NumberLabel.Foreground = active ? activeFg : textMuted;
        slot.NumberLabel.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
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
        PageInput.Text = hasDoc ? _currentPage.ToString(CultureInfo.InvariantCulture) : "0";
        TotalPagesText.Text = $"/ {_pageCount}";
        ThumbHeaderText.Text = hasDoc ? $"Thumbnails  ·  {_pageCount}" : "Thumbnails";
    }

    private void SetActivePageOnly(int pageNum)
    {
        if (pageNum == _currentPage) return;
        _currentPage = pageNum;
        UpdateActiveHighlights();
        SyncToolbarState();
        if (_sidebarOpen && _thumbSlots.TryGetValue(pageNum, out var thumb))
        {
            thumb.Card.BringIntoView();
        }
    }

    private void ScrollToPageWidget(int pageNum)
    {
        if (!_pageSlots.TryGetValue(pageNum, out var slot)) return;

        _programmaticScroll = true;
        ViewportScroll.ScrollToVerticalOffset(Math.Max(0, slot.TopY));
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

        if (_sidebarOpen && _thumbSlots.TryGetValue(clamped, out var thumb))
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
            PageInput.Text = _currentPage.ToString(CultureInfo.InvariantCulture);
    }

    private void ApplyTheme(bool dark)
    {
        _darkMode = dark;
        ThemePalette p = dark ? DarkPalette : LightPalette;
        var res = Application.Current.Resources;

        res["CanvasBg"] = p.CanvasBg;
        res["SurfaceBg"] = p.SurfaceBg;
        res["CardBg"] = p.CardBg;
        res["InputBg"] = p.InputBg;
        res["BorderBrushColor"] = p.BorderBrushColor;
        res["PageBorderColor"] = p.PageBorderColor;
        res["TextPrimary"] = p.TextPrimary;
        res["TextMuted"] = p.TextMuted;
        res["HoverBg"] = p.HoverBg;
        res["ActiveBg"] = p.ActiveBg;
        res["ActiveFg"] = p.ActiveFg;
        ThemeIconPath.Data = dark ? SunIconGeometry : MoonIconGeometry;

        NativeWinApi.SetWindowDarkTitleBar(_hwnd, dark);
        RebuildTabStrip();
        UpdateActiveHighlights(forceFullRefresh: true);
        SyncToolbarState();
    }

    // ---- UI Event Handlers ----

    private async void BtnOpen_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Open PDF Document",
            Filter = "PDF Documents (*.pdf)|*.pdf|All Files (*.*)|*.*",
            Multiselect = true,
        };
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
        {
            await OpenFilesAsync(dlg.FileNames);
        }
    }

    private void BtnSidebar_Click(object sender, RoutedEventArgs e)
    {
        _sidebarOpen = !_sidebarOpen;
        SidebarPanel.Visibility = _sidebarOpen ? Visibility.Visible : Visibility.Collapsed;
        SidebarColumn.Width = _sidebarOpen ? SidebarOpenWidth : ZeroGridLength;
        SavePreferences();
        SyncToolbarState();

        if (_pdfDoc != null)
        {
            if (_sidebarOpen)
            {
                if (!_thumbnailsBuilt) RebuildThumbnails();
                else _thumbRenderTimer.Start();
            }
            else
            {
                ReleaseThumbnailBitmaps();
                NativeWinApi.TrimWorkingSet();
            }

            if (_fitMode != FitMode.Custom)
                _resizeTimer.Start();
        }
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
        double next = MaxZoom;
        for (int i = 0; i < ZoomPresets.Length; i++)
        {
            if (ZoomPresets[i] > _zoom + 0.02)
            {
                next = ZoomPresets[i];
                break;
            }
        }
        _zoom = next;
        _defaultFitMode = _fitMode;
        _defaultZoom = _zoom;
        SavePreferences();
        RebuildViewportPages(_currentPage);
    }

    private void BtnZoomOut_Click(object sender, RoutedEventArgs e)
    {
        _fitMode = FitMode.Custom;
        double prev = MinZoom;
        for (int i = ZoomPresets.Length - 1; i >= 0; i--)
        {
            if (ZoomPresets[i] < _zoom - 0.02)
            {
                prev = ZoomPresets[i];
                break;
            }
        }
        _zoom = prev;
        _defaultFitMode = _fitMode;
        _defaultZoom = _zoom;
        SavePreferences();
        RebuildViewportPages(_currentPage);
    }

    private void BtnFitWidth_Click(object sender, RoutedEventArgs e)
    {
        _fitMode = FitMode.FitWidth;
        _zoom = ComputeAutoZoom();
        _defaultFitMode = _fitMode;
        _defaultZoom = _zoom;
        SavePreferences();
        RebuildViewportPages(_currentPage);
    }

    private void BtnFitPage_Click(object sender, RoutedEventArgs e)
    {
        _fitMode = FitMode.FitPage;
        _zoom = ComputeAutoZoom();
        _defaultFitMode = _fitMode;
        _defaultZoom = _zoom;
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

        for (int i = 0; i < ZoomPresets.Length; i++)
        {
            double preset = ZoomPresets[i];
            int pct = (int)Math.Round(preset * 100);
            var item = new MenuItem
            {
                Header = pct == 100 ? "100% (Actual Size)" : $"{pct}%",
                IsChecked = _fitMode == FitMode.Custom && Math.Abs(_zoom - preset) < 0.01,
            };
            item.Click += (_, _) =>
            {
                _fitMode = FitMode.Custom;
                _zoom = preset;
                _defaultFitMode = _fitMode;
                _defaultZoom = _zoom;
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
        for (int i = 0; i < LayoutMenuOptions.Length; i++)
        {
            var opt = LayoutMenuOptions[i];
            var item = new MenuItem { Header = opt.Label, IsChecked = _layoutMode == opt.Mode };
            PageLayoutMode captured = opt.Mode;
            item.Click += (_, _) =>
            {
                _layoutMode = captured;
                _defaultLayoutMode = captured;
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
        if (_suppressSearchTimer) return;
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

    private void BtnPrint_Click(object sender, RoutedEventArgs e)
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

        int[] pages;
        if (dlg.PageRangeSelection == PageRangeSelection.CurrentPage)
        {
            pages = [_currentPage];
        }
        else if (dlg.PageRangeSelection == PageRangeSelection.UserPages)
        {
            int from = Math.Clamp(dlg.PageRange.PageFrom, 1, _pageCount);
            int to = Math.Clamp(dlg.PageRange.PageTo, 1, _pageCount);
            int lo = Math.Min(from, to);
            int hi = Math.Max(from, to);
            pages = new int[hi - lo + 1];
            for (int i = 0; i < pages.Length; i++) pages[i] = lo + i;
        }
        else
        {
            pages = new int[_pageCount];
            for (int i = 0; i < _pageCount; i++) pages[i] = i + 1;
        }

        try
        {
            int rotation = _rotation;
            var paginator = new PdfPrintPaginator(
                pages,
                new Size(dlg.PrintableAreaWidth, dlg.PrintableAreaHeight),
                (pNum, targetW, targetH) => RenderPdfPageBitmapAsync(pNum, targetW, targetH, rotation).GetAwaiter().GetResult());

            dlg.PrintDocument(paginator, string.IsNullOrEmpty(_fileName) ? AppTitle : _fileName);
            NativeWinApi.TrimWorkingSet();
        }
        catch (Exception ex)
        {
            ShowError($"Print failed:\n{ex.Message}");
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
            _defaultFitMode = _fitMode;
            _defaultZoom = _zoom;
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
                ulong now = NativeWinApi.GetTickCount64();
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

    /// <summary>
    /// O(log N) binary search over precomputed TopY positions (zero visual-tree TransformToAncestor walks).
    /// </summary>
    private void ViewportScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        _viewportRenderTimer.Start();
        if (_pdfDoc == null || _layoutMode != PageLayoutMode.Continuous || _programmaticScroll || _orderedSlots.Count == 0)
            return;

        double anchor = ViewportScroll.VerticalOffset + Math.Min(180, ViewportScroll.ViewportHeight * 0.28);
        int lo = 0;
        int hi = _orderedSlots.Count - 1;
        int bestIdx = 0;

        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            PageSlot slot = _orderedSlots[mid];
            if (anchor < slot.TopY)
            {
                bestIdx = mid;
                hi = mid - 1;
            }
            else if (anchor > slot.TopY + slot.LogicalHeight)
            {
                bestIdx = mid;
                lo = mid + 1;
            }
            else
            {
                bestIdx = mid;
                break;
            }
        }

        int closest = _orderedSlots[bestIdx].PageNumber;
        if (bestIdx > 0)
        {
            PageSlot cur = _orderedSlots[bestIdx];
            PageSlot prev = _orderedSlots[bestIdx - 1];
            double curDist = Math.Min(Math.Abs(cur.TopY - anchor), Math.Abs(cur.TopY + cur.LogicalHeight - anchor));
            double prevDist = Math.Min(Math.Abs(prev.TopY - anchor), Math.Abs(prev.TopY + prev.LogicalHeight - anchor));
            if (prevDist < curDist) closest = prev.PageNumber;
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

                ToolbarColLeft.Width = StarGridLength;
                ToolbarColCenter.Width = ZeroGridLength;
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
                ToolbarRow2.Height = ZeroGridLength;
                ToolbarRowDivider.Visibility = Visibility.Collapsed;

                ToolbarColLeft.Width = StarGridLength;
                ToolbarColCenter.Width = GridLength.Auto;
                ToolbarColRight.Width = StarGridLength;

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

    private static List<string> FindPdfPaths(DragEventArgs e)
    {
        var result = new List<string>();
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return result;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return result;
        for (int i = 0; i < files.Length; i++)
        {
            if (files[i].EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                result.Add(files[i]);
        }
        return result;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = FindPdfPaths(e).Count > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        List<string> pdfs = FindPdfPaths(e);
        if (pdfs.Count > 0) await OpenFilesAsync(pdfs);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (ctrl && e.Key == Key.F) { e.Handled = true; SearchInput.Focus(); SearchInput.SelectAll(); return; }
        if (ctrl && (e.Key == Key.O || e.Key == Key.T)) { e.Handled = true; BtnOpen_Click(this, new RoutedEventArgs()); return; }
        if (ctrl && e.Key == Key.W) { e.Handled = true; if (_activeTab != null) CloseTab(_activeTab); return; }
        if (ctrl && e.Key == Key.Tab) { e.Handled = true; CycleTab(shift ? -1 : 1); return; }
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

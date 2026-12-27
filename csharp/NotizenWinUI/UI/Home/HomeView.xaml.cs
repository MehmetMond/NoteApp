using System.Globalization;
using System.Numerics;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using NotizenWinUI.Models;
using Windows.Foundation;
using Windows.Storage.Streams;
using UiColor = Windows.UI.Color;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;

namespace NotizenWinUI.UI.Home;

/// <summary>
/// Responsive CSS-Grid-like wrap panel (<c>repeat(auto-fill, minmax(MinColumnWidth, 1fr))</c>)
/// used by <see cref="HomeView"/> for both the Bookshelf and Inside-Book Page Grid.
/// </summary>
public sealed class ResponsiveGridPanel : Panel
{
    public static readonly DependencyProperty MinColumnWidthProperty =
        DependencyProperty.Register(nameof(MinColumnWidth), typeof(double), typeof(ResponsiveGridPanel),
            new PropertyMetadata(178.0, OnLayoutChanged));

    public static readonly DependencyProperty ColumnSpacingProperty =
        DependencyProperty.Register(nameof(ColumnSpacing), typeof(double), typeof(ResponsiveGridPanel),
            new PropertyMetadata(36.0, OnLayoutChanged));

    public static readonly DependencyProperty RowSpacingProperty =
        DependencyProperty.Register(nameof(RowSpacing), typeof(double), typeof(ResponsiveGridPanel),
            new PropertyMetadata(40.0, OnLayoutChanged));

    public double MinColumnWidth
    {
        get => (double)GetValue(MinColumnWidthProperty);
        set => SetValue(MinColumnWidthProperty, value);
    }

    public double ColumnSpacing
    {
        get => (double)GetValue(ColumnSpacingProperty);
        set => SetValue(ColumnSpacingProperty, value);
    }

    public double RowSpacing
    {
        get => (double)GetValue(RowSpacingProperty);
        set => SetValue(RowSpacingProperty, value);
    }

    private static void OnLayoutChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ResponsiveGridPanel p)
            p.InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        int count = Children.Count;
        if (count == 0) return new Size(0, 0);

        double availW = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? Math.Max(MinColumnWidth, 960.0)
            : availableSize.Width;

        double colGap = Math.Max(0, ColumnSpacing);
        double rowGap = Math.Max(0, RowSpacing);
        double minW = Math.Max(80.0, MinColumnWidth);

        int cols = Math.Max(1, (int)Math.Floor((availW + colGap) / (minW + colGap)));
        double colW = Math.Max(1.0, (availW - (cols - 1) * colGap) / cols);

        double totalH = 0;
        double rowH = 0;
        int col = 0;

        for (int i = 0; i < count; i++)
        {
            UIElement child = Children[i];
            child.Measure(new Size(colW, double.PositiveInfinity));
            if (child.DesiredSize.Height > rowH)
                rowH = child.DesiredSize.Height;

            col++;
            if (col == cols || i == count - 1)
            {
                totalH += rowH;
                if (i < count - 1) totalH += rowGap;
                rowH = 0;
                col = 0;
            }
        }

        return new Size(availW, totalH);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int count = Children.Count;
        if (count == 0) return finalSize;

        double availW = Math.Max(1.0, finalSize.Width);
        double colGap = Math.Max(0, ColumnSpacing);
        double rowGap = Math.Max(0, RowSpacing);
        double minW = Math.Max(80.0, MinColumnWidth);

        int cols = Math.Max(1, (int)Math.Floor((availW + colGap) / (minW + colGap)));
        double colW = Math.Max(1.0, (availW - (cols - 1) * colGap) / cols);

        double y = 0;
        for (int rowStart = 0; rowStart < count; rowStart += cols)
        {
            int rowEnd = Math.Min(count, rowStart + cols);
            double rowH = 0;
            for (int i = rowStart; i < rowEnd; i++)
            {
                if (Children[i].DesiredSize.Height > rowH)
                    rowH = Children[i].DesiredSize.Height;
            }

            for (int i = rowStart; i < rowEnd; i++)
            {
                int colIdx = i - rowStart;
                double x = colIdx * (colW + colGap);
                UIElement child = Children[i];
                double arrangeH = child is FrameworkElement fe && fe.VerticalAlignment != VerticalAlignment.Stretch
                    ? Math.Min(rowH, child.DesiredSize.Height)
                    : rowH;
                child.Arrange(new Rect(x, y, colW, arrangeH));
            }

            y += rowH + rowGap;
        }

        return new Size(availW, Math.Max(0, y - rowGap));
    }
}

/// <summary>
/// Lightweight single-child container enforcing a fixed width-to-height <see cref="AspectRatio"/>.
/// </summary>
public sealed class AspectRatioBox : ContentControl
{
    public static readonly DependencyProperty AspectRatioProperty =
        DependencyProperty.Register(nameof(AspectRatio), typeof(double), typeof(AspectRatioBox),
            new PropertyMetadata(4.0 / 3.0, (d, _) => ((AspectRatioBox)d).InvalidateMeasure()));

    public double AspectRatio
    {
        get => (double)GetValue(AspectRatioProperty);
        set => SetValue(AspectRatioProperty, value);
    }

    public AspectRatioBox()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        IsTabStop = false;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double ratio = AspectRatio > 0.01 ? AspectRatio : 1.0;
        if (!double.IsInfinity(availableSize.Width) && availableSize.Width > 0)
        {
            double w = availableSize.Width;
            double h = Math.Round(w / ratio);
            if (!double.IsInfinity(availableSize.Height) && h > availableSize.Height)
            {
                h = availableSize.Height;
                w = Math.Round(h * ratio);
            }
            base.MeasureOverride(new Size(w, h));
            return new Size(w, h);
        }

        return base.MeasureOverride(availableSize);
    }
}

/// <summary>
/// 1:1 NoteApp v1.6.4 Startseite (Bookshelf + Inside-Book Page Grid + Dialogs + Silky 3D Book Transitions).
/// </summary>
public sealed partial class HomeView : UserControl
{
    private const string AddBookTileKey = "__add_book__";
    private static readonly CultureInfo GermanCulture = CultureInfo.GetCultureInfo("de-DE");

    private List<BookEntry> _books = new();
    private List<PageIndexEntry> _pages = new();
    private AppSettings _settings = new();

    private string? _activeBookId;
    private bool _isDarkMode;
    private bool _isAnimating;
    private bool _dialogOpen;
    private double _shelfScrollOffset;
    private int _renderGeneration;

    // Pending New-Book flight state captured right before BookEditDialog closes
    private HashSet<string>? _pendingNewBookExistingIds;
    private Rect? _pendingNewBookSourceRect;
    private Dictionary<string, Point>? _pendingFlipPositions;
    private DateTimeOffset _pendingNewBookStamp;

    private readonly Dictionary<string, BookCoverControl> _bookCoverMap = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FrameworkElement> _bookTileMap = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FrameworkElement> _bookCaptionMap = new(StringComparer.Ordinal);
    private FrameworkElement? _addBookTileElement;

    // Thumbnail cache keyed with file last-write timestamp so returning from Editor NEVER shows stale images
    private readonly Dictionary<(string PageId, long UpdatedMs, int SourceLen, long VersionStamp), BitmapImage> _thumbCache = new();

    public HomeView()
    {
        InitializeComponent();
        SizeChanged += OnHomeSizeChanged;
        Unloaded += (_, _) => BookAnimationHelper.CancelActive();
        ApplyThemeCore(false, reRender: false);
    }

    // ---------- Public Events ----------

    public event Action<PageIndexEntry>? OpenPageRequested;
    public event Action<string, string>? CreateBookRequested;
    public event Action<BookEntry>? UpdateBookRequested;
    public event Action<BookEntry>? DeleteBookRequested;
    public event Action<string, string, PaperConfig>? CreatePageRequested;
    public event Action<PageIndexEntry, string>? RenamePageRequested;
    public event Action<PageIndexEntry, string>? MovePageRequested;
    public event Action<PageIndexEntry>? DeletePageRequested;
    public event Action? BackupRequested;
    public event Action? RestoreRequested;
    public event Action? ToggleDarkModeRequested;

    /// <summary>
    /// Optional event fired when the user chooses "Neues Buch …" inside a page's move submenu.
    /// Parameters: <c>(page, newBookName, newBookColorKey)</c>.
    /// </summary>
    public event Action<PageIndexEntry, string, string>? MovePageToNewBookRequested;

    /// <summary>Currently open book ID, or <c>null</c> when viewing the bookshelf.</summary>
    public string? ActiveBookId => _activeBookId;

    // ---------- Public Methods ----------

    /// <summary>
    /// Binds the current library snapshot (books, pages, and user settings) and refreshes the active view.
    /// Automatically invalidates stale thumbnails and triggers the New-Book flight transition when a
    /// book was just created from the dialog.
    /// </summary>
    public void BindLibrary(
        IReadOnlyList<BookEntry> books,
        IReadOnlyList<PageIndexEntry> pages,
        AppSettings settings)
    {
        _books = books != null ? new List<BookEntry>(books) : new List<BookEntry>();
        _pages = pages != null ? new List<PageIndexEntry>(pages) : new List<PageIndexEntry>();
        _settings = settings ?? new AppSettings();

        PruneStaleThumbnails(_pages);

        if (_settings.DarkMode != _isDarkMode)
            ApplyThemeCore(_settings.DarkMode, reRender: false);

        // If the currently open book was deleted, cancel any stale animation and return cleanly to the shelf
        if (_activeBookId != null && !_books.Exists(b => string.Equals(b.Id, _activeBookId, StringComparison.Ordinal)))
        {
            BookAnimationHelper.CancelActive();
            _isAnimating = false;
            _activeBookId = null;
        }

        // Detect a newly created book right after BookEditDialog confirmed on the shelf
        BookEntry? newlyCreatedBook = null;
        Rect? sourceRect = null;
        Dictionary<string, Point>? flipPositions = null;

        if (_pendingNewBookExistingIds != null)
        {
            bool fresh = (DateTimeOffset.UtcNow - _pendingNewBookStamp).TotalSeconds < 4.0;
            if (fresh && _activeBookId == null)
            {
                for (int i = _books.Count - 1; i >= 0; i--)
                {
                    if (!_pendingNewBookExistingIds.Contains(_books[i].Id))
                    {
                        newlyCreatedBook = _books[i];
                        sourceRect = _pendingNewBookSourceRect;
                        flipPositions = _pendingFlipPositions;
                        break;
                    }
                }
            }

            ClearPendingNewBookState();
        }

        RenderCurrentView(animateEntrance: false);

        if (newlyCreatedBook != null)
            _ = RunNewBookFlightAndOpenAsync(newlyCreatedBook, sourceRect, flipPositions);
    }

    /// <summary>
    /// Explicitly plays the New-Book shelf flight + auto-open transition for <paramref name="bookId"/>.
    /// </summary>
    public void AnimateNewBook(string bookId, Rect? fromRect = null)
    {
        if (string.IsNullOrEmpty(bookId) || _isAnimating) return;
        BookEntry? book = _books.Find(b => string.Equals(b.Id, bookId, StringComparison.Ordinal));
        if (book == null) return;

        if (_activeBookId != null)
        {
            _activeBookId = null;
            RenderCurrentView(animateEntrance: false);
        }

        _ = RunNewBookFlightAndOpenAsync(book, fromRect, flipPositions: null);
    }

    /// <summary>
    /// Opens the specified book into its inside-book page grid, optionally playing the 3D book-open transition.
    /// </summary>
    public void OpenBook(string bookId, bool animate = true)
    {
        if (string.IsNullOrEmpty(bookId) || _isAnimating) return;

        BookEntry? book = _books.Find(b => string.Equals(b.Id, bookId, StringComparison.Ordinal));
        if (book == null) return;

        if (string.Equals(_activeBookId, bookId, StringComparison.Ordinal))
        {
            RenderCurrentView(animateEntrance: false);
            return;
        }

        _shelfScrollOffset = MainScrollViewer.VerticalOffset;

        if (animate
            && _activeBookId == null
            && BookAnimationHelper.AnimationsEnabled
            && _bookCoverMap.TryGetValue(bookId, out BookCoverControl? sourceCover)
            && ActualWidth > 100
            && ActualHeight > 100)
        {
            _ = RunOpenBookAnimatedAsync(book, sourceCover);
            return;
        }

        _activeBookId = book.Id;
        RenderCurrentView(animateEntrance: animate);
        MainScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
    }

    /// <summary>
    /// Returns from inside-book mode back to the bookshelf, optionally playing the 3D book-close transition.
    /// </summary>
    public void ShowShelf(bool animate = true)
    {
        if (_isAnimating) return;

        if (_activeBookId == null)
        {
            RenderCurrentView(animateEntrance: false);
            return;
        }

        string closingBookId = _activeBookId;
        BookEntry? closingBook = _books.Find(b => string.Equals(b.Id, closingBookId, StringComparison.Ordinal));

        if (animate
            && closingBook != null
            && BookAnimationHelper.AnimationsEnabled
            && ActualWidth > 100
            && ActualHeight > 100)
        {
            _ = RunCloseBookAnimatedAsync(closingBook);
            return;
        }

        _activeBookId = null;
        RenderCurrentView(animateEntrance: animate);
        RestoreShelfScroll();
    }

    /// <summary>
    /// Applies NoteApp's exact Light or Dark theme tokens across headers, controls, cards, and overlays.
    /// </summary>
    public void ApplyTheme(bool darkMode) => ApplyThemeCore(darkMode, reRender: true);

    private void ApplyThemeCore(bool darkMode, bool reRender)
    {
        _isDarkMode = darkMode;
        RequestedTheme = darkMode ? ElementTheme.Dark : ElementTheme.Light;

        UiColor bg = HomeThemePalette.Bg(darkMode);
        UiColor panel = HomeThemePalette.Panel(darkMode);
        UiColor text = HomeThemePalette.Text(darkMode);
        UiColor muted = HomeThemePalette.Muted(darkMode);
        UiColor border = HomeThemePalette.Border(darkMode);
        UiColor accent = HomeThemePalette.Accent(darkMode);
        UiColor hover = HomeThemePalette.Hover(darkMode);
        UiColor subtleShadow = UiColor.FromArgb(darkMode ? (byte)95 : (byte)22, 0, 0, 0);
        UiColor accentShadow = HomeThemePalette.WithAlpha(accent, darkMode ? (byte)75 : (byte)85);

        RootGrid.Background = HomeThemePalette.Brush(bg);
        HomeContentRoot.Background = HomeThemePalette.Brush(bg);

        ShelfTitleText.Foreground = HomeThemePalette.Brush(text);
        ShelfSubtitleText.Foreground = HomeThemePalette.Brush(muted);
        BookTitleText.Foreground = HomeThemePalette.Brush(text);
        BookSubtitleText.Foreground = HomeThemePalette.Brush(muted);

        // Back circular button + shadow
        BackBtnShadow.Background = HomeThemePalette.Brush(subtleShadow);
        StyleSurfaceButton(BackToShelfButton, panel, hover, border, text);
        BackToShelfIcon.Foreground = HomeThemePalette.Brush(text);

        // Book header ⋯ menu button
        StyleTransparentIconButton(BookHeaderMenuButton, hover, muted, text);
        BookHeaderMenuIcon.Foreground = HomeThemePalette.Brush(muted);

        // Segmented utility bar + shadow
        ActionSegmentShadow.Background = HomeThemePalette.Brush(subtleShadow);
        ActionSegmentBorder.Background = HomeThemePalette.Brush(panel);
        ActionSegmentBorder.BorderBrush = HomeThemePalette.Brush(border);
        ActionDivider1.Background = HomeThemePalette.Brush(border);
        ActionDivider2.Background = HomeThemePalette.Brush(border);

        StyleSegmentButton(DarkModeButton, hover, text);
        StyleSegmentButton(BackupButton, hover, text);
        StyleSegmentButton(RestoreButton, hover, text);

        DarkModeIcon.Glyph = darkMode ? "\uE706" : "\uE708";
        DarkModeIcon.Foreground = HomeThemePalette.Brush(text);
        DarkModeLabel.Foreground = HomeThemePalette.Brush(text);
        BackupIcon.Foreground = HomeThemePalette.Brush(text);
        BackupLabel.Foreground = HomeThemePalette.Brush(text);
        RestoreIcon.Foreground = HomeThemePalette.Brush(text);
        RestoreLabel.Foreground = HomeThemePalette.Brush(text);

        // Primary CTA buttons + soft accent glow shadow
        NewBookShadow.Background = HomeThemePalette.Brush(accentShadow);
        NewPageShadow.Background = HomeThemePalette.Brush(accentShadow);
        StylePrimaryButton(NewBookButton, accent);
        StylePrimaryButton(NewPageButton, accent);

        HeaderMiniCover.IsDarkMode = darkMode;
        UpdateBookTintOverlay();

        // Re-render cards with updated theme brushes
        if (reRender && (_books.Count > 0 || _pages.Count > 0 || EmptyStateHost.Children.Count > 0))
            RenderCurrentView(animateEntrance: false);
    }

    // ---------- Animated Book Open / Close / New Book Flight ----------

    private async Task RunOpenBookAnimatedAsync(BookEntry book, BookCoverControl sourceCover)
    {
        _isAnimating = true;
        try
        {
            await BookAnimationHelper.AnimateBookOpenAsync(
                FxOverlayCanvas,
                HomeContentRoot,
                sourceCover,
                book,
                _isDarkMode,
                switchToBookView: () =>
                {
                    _activeBookId = book.Id;
                    RenderCurrentView(animateEntrance: false);
                    MainScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
                },
                headerElement: HeaderGrid,
                getPageElements: () =>
                {
                    var list = new List<UIElement>(ContentGrid.Children.Count + 1);
                    if (EmptyStateHost.Visibility == Visibility.Visible)
                        list.Add(EmptyStateHost);
                    foreach (UIElement child in ContentGrid.Children)
                        list.Add(child);
                    return list;
                });
        }
        finally
        {
            _isAnimating = false;
        }
    }

    private async Task RunCloseBookAnimatedAsync(BookEntry closingBook)
    {
        _isAnimating = true;
        try
        {
            await BookAnimationHelper.AnimateBookCloseAsync(
                FxOverlayCanvas,
                HomeContentRoot,
                closingBook,
                _isDarkMode,
                switchToShelfView: () =>
                {
                    _activeBookId = null;
                    RenderCurrentView(animateEntrance: false);
                    RestoreShelfScroll();
                },
                findTargetCover: id => _bookCoverMap.TryGetValue(id, out BookCoverControl? ctrl) ? ctrl : null,
                findTargetCaption: id => _bookCaptionMap.TryGetValue(id, out FrameworkElement? cap) ? cap : null,
                ensureTargetVisible: EnsureShelfElementVisible,
                headerElement: HeaderGrid,
                getOtherShelfElements: () =>
                {
                    var list = new List<UIElement>(ContentGrid.Children.Count);
                    _bookTileMap.TryGetValue(closingBook.Id, out FrameworkElement? targetTile);
                    foreach (UIElement child in ContentGrid.Children)
                    {
                        if (!ReferenceEquals(child, targetTile))
                            list.Add(child);
                    }
                    return list;
                });
        }
        finally
        {
            _isAnimating = false;
        }
    }

    private async Task RunNewBookFlightAndOpenAsync(
        BookEntry newBook,
        Rect? fromRect,
        Dictionary<string, Point>? flipPositions)
    {
        if (!BookAnimationHelper.AnimationsEnabled || ActualWidth < 100 || ActualHeight < 100)
        {
            _activeBookId = newBook.Id;
            RenderCurrentView(animateEntrance: false);
            MainScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
            return;
        }

        if (!_bookCoverMap.TryGetValue(newBook.Id, out BookCoverControl? targetCover))
        {
            _activeBookId = newBook.Id;
            RenderCurrentView(animateEntrance: false);
            return;
        }

        _isAnimating = true;
        try
        {
            UpdateLayout();
            EnsureShelfElementVisible(targetCover);
            UpdateLayout();

            var flipSiblings = new List<(UIElement Element, Point OldOffset)>();
            if (flipPositions != null)
            {
                foreach (var kv in _bookTileMap)
                {
                    if (!string.Equals(kv.Key, newBook.Id, StringComparison.Ordinal)
                        && flipPositions.TryGetValue(kv.Key, out Point oldPt))
                    {
                        flipSiblings.Add((kv.Value, oldPt));
                    }
                }
                if (_addBookTileElement != null && flipPositions.TryGetValue(AddBookTileKey, out Point oldAddPt))
                    flipSiblings.Add((_addBookTileElement, oldAddPt));
            }

            _bookCaptionMap.TryGetValue(newBook.Id, out FrameworkElement? targetCaption);

            await BookAnimationHelper.AnimateNewBookAsync(
                FxOverlayCanvas,
                newBook,
                _isDarkMode,
                fromRect,
                targetCover,
                targetCaption,
                flipSiblings);

            // Seamlessly open the brand-new book right after it lands on the shelf (NoteApp v1.5.1 parity)
            if (_books.Exists(b => string.Equals(b.Id, newBook.Id, StringComparison.Ordinal)))
            {
                _shelfScrollOffset = MainScrollViewer.VerticalOffset;
                await BookAnimationHelper.AnimateBookOpenAsync(
                    FxOverlayCanvas,
                    HomeContentRoot,
                    targetCover,
                    newBook,
                    _isDarkMode,
                    switchToBookView: () =>
                    {
                        _activeBookId = newBook.Id;
                        RenderCurrentView(animateEntrance: false);
                        MainScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
                    },
                    headerElement: HeaderGrid,
                    getPageElements: () =>
                    {
                        var list = new List<UIElement>(ContentGrid.Children.Count + 1);
                        if (EmptyStateHost.Visibility == Visibility.Visible)
                            list.Add(EmptyStateHost);
                        foreach (UIElement child in ContentGrid.Children)
                            list.Add(child);
                        return list;
                    });
            }
        }
        finally
        {
            _isAnimating = false;
        }
    }

    private void EnsureShelfElementVisible(UIElement element)
    {
        Rect scrollRect = BookAnimationHelper.GetRectRelativeTo(MainScrollViewer, FxOverlayCanvas);
        Rect elRect = BookAnimationHelper.GetRectRelativeTo(element, FxOverlayCanvas);
        if (elRect.Height <= 0 || scrollRect.Height <= 0) return;

        if (elRect.Bottom > scrollRect.Bottom - 20 || elRect.Top < scrollRect.Top + 10)
        {
            double delta = elRect.Top - scrollRect.Top - 32;
            double nextOffset = Math.Max(0, MainScrollViewer.VerticalOffset + delta);
            MainScrollViewer.ChangeView(null, nextOffset, null, disableAnimation: true);
        }
    }

    private void RestoreShelfScroll()
    {
        if (_shelfScrollOffset > 0)
            MainScrollViewer.ChangeView(null, _shelfScrollOffset, null, disableAnimation: true);
    }

    private void ClearPendingNewBookState()
    {
        _pendingNewBookExistingIds = null;
        _pendingNewBookSourceRect = null;
        _pendingFlipPositions = null;
    }

    private Dictionary<string, Point> CaptureShelfFlipPositions()
    {
        var map = new Dictionary<string, Point>(StringComparer.Ordinal);
        foreach (var kv in _bookTileMap)
        {
            Rect r = BookAnimationHelper.GetRectRelativeTo(kv.Value, FxOverlayCanvas);
            if (r.Width > 0 && r.Height > 0)
                map[kv.Key] = new Point(r.Left, r.Top);
        }
        if (_addBookTileElement != null)
        {
            Rect r = BookAnimationHelper.GetRectRelativeTo(_addBookTileElement, FxOverlayCanvas);
            if (r.Width > 0 && r.Height > 0)
                map[AddBookTileKey] = new Point(r.Left, r.Top);
        }
        return map;
    }

    // ---------- Core Rendering (Shelf & Inside-Book) ----------

    private void RenderCurrentView(bool animateEntrance)
    {
        int generation = ++_renderGeneration;
        _bookCoverMap.Clear();
        _bookTileMap.Clear();
        _bookCaptionMap.Clear();
        _addBookTileElement = null;
        ContentGrid.Children.Clear();
        EmptyStateHost.Children.Clear();

        BookEntry? activeBook = _activeBookId != null
            ? _books.Find(b => string.Equals(b.Id, _activeBookId, StringComparison.Ordinal))
            : null;

        if (activeBook == null)
        {
            _activeBookId = null;
            RenderShelfMode(animateEntrance);
        }
        else
        {
            RenderBookMode(activeBook, generation, animateEntrance);
        }

        UpdateBookTintOverlay();
        UpdateResponsiveHeader(ActualWidth);
    }

    private void RenderShelfMode(bool animateEntrance)
    {
        ShelfHeaderPanel.Visibility = Visibility.Visible;
        BookHeaderPanel.Visibility = Visibility.Collapsed;
        NewBookButtonHost.Visibility = Visibility.Visible;
        NewPageButtonHost.Visibility = Visibility.Collapsed;

        bool narrow = ActualWidth is > 0 and < 720;
        ContentGrid.MinColumnWidth = narrow ? 156 : 178;
        ContentGrid.ColumnSpacing = narrow ? 22 : 36;
        ContentGrid.RowSpacing = narrow ? 28 : 40;
        ContentGrid.Margin = narrow
            ? new Thickness(18, 18, 18, 44)
            : new Thickness(36, 24, 36, 56);

        ShelfSubtitleText.Text = _books.Count > 0
            ? $"{BooksWord(_books.Count)} · {PagesWord(_pages.Count)}"
            : string.Empty;

        if (_books.Count == 0)
        {
            ContentGrid.Visibility = Visibility.Collapsed;
            EmptyStateHost.Visibility = Visibility.Visible;
            EmptyStateHost.Children.Add(BuildEmptyState(inBook: false, activeBook: null));
            return;
        }

        EmptyStateHost.Visibility = Visibility.Collapsed;
        ContentGrid.Visibility = Visibility.Visible;

        // Precompute page counts & latest update per book
        var countByBook = new Dictionary<string, int>(StringComparer.Ordinal);
        var lastByBook = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (PageIndexEntry p in _pages)
        {
            countByBook[p.BookId] = countByBook.TryGetValue(p.BookId, out int c) ? c + 1 : 1;
            long prev = lastByBook.TryGetValue(p.BookId, out long t) ? t : 0;
            if (p.UpdatedMs > prev) lastByBook[p.BookId] = p.UpdatedMs;
        }

        var sortedBooks = new List<BookEntry>(_books);
        sortedBooks.Sort((a, b) => BookCoverPalette.CompareByCreated(a.CreatedMs, a.Id, b.CreatedMs, b.Id));

        var entranceItems = new List<UIElement>(sortedBooks.Count + 1);
        foreach (BookEntry book in sortedBooks)
        {
            int pageCount = countByBook.TryGetValue(book.Id, out int c) ? c : 0;
            long lastMs = lastByBook.TryGetValue(book.Id, out long lm) && lm > 0 ? lm : book.CreatedMs;
            FrameworkElement tile = BuildShelfBookTile(book, pageCount, lastMs, out BookCoverControl cover, out FrameworkElement caption);
            _bookCoverMap[book.Id] = cover;
            _bookTileMap[book.Id] = tile;
            _bookCaptionMap[book.Id] = caption;
            ContentGrid.Children.Add(tile);
            entranceItems.Add(tile);
        }

        FrameworkElement addBookTile = BuildAddTile(isBookTile: true);
        _addBookTileElement = addBookTile;
        ContentGrid.Children.Add(addBookTile);
        entranceItems.Add(addBookTile);

        if (animateEntrance)
            BookAnimationHelper.AnimateGridEntrance(entranceItems);
    }

    private void RenderBookMode(BookEntry book, int generation, bool animateEntrance)
    {
        ShelfHeaderPanel.Visibility = Visibility.Collapsed;
        BookHeaderPanel.Visibility = Visibility.Visible;
        NewBookButtonHost.Visibility = Visibility.Collapsed;
        NewPageButtonHost.Visibility = Visibility.Visible;

        HeaderMiniCover.BookName = book.Name;
        HeaderMiniCover.ColorKey = book.ColorKey;
        HeaderMiniCover.IsDarkMode = _isDarkMode;

        BookTitleText.Text = book.Name;
        ToolTipService.SetToolTip(BookTitleText, book.Name);

        bool narrow = ActualWidth is > 0 and < 720;
        ContentGrid.MinColumnWidth = narrow ? 196 : 224;
        ContentGrid.ColumnSpacing = narrow ? 18 : 26;
        ContentGrid.RowSpacing = narrow ? 20 : 26;
        ContentGrid.Margin = narrow
            ? new Thickness(18, 12, 18, 44)
            : new Thickness(36, 14, 36, 56);

        var pages = _pages
            .Where(p => string.Equals(p.BookId, book.Id, StringComparison.Ordinal))
            .ToList();
        pages.Sort((a, b) => BookCoverPalette.CompareByCreated(a.CreatedMs, a.Id, b.CreatedMs, b.Id));

        UpdateBookSubtitleText(pages);

        if (pages.Count == 0)
        {
            ContentGrid.Visibility = Visibility.Collapsed;
            EmptyStateHost.Visibility = Visibility.Visible;
            EmptyStateHost.Children.Add(BuildEmptyState(inBook: true, activeBook: book));
            return;
        }

        EmptyStateHost.Visibility = Visibility.Collapsed;
        ContentGrid.Visibility = Visibility.Visible;

        var entranceItems = new List<UIElement>(pages.Count + 1);
        for (int i = 0; i < pages.Count; i++)
        {
            FrameworkElement card = BuildPageCard(pages[i], i + 1, book, generation);
            ContentGrid.Children.Add(card);
            entranceItems.Add(card);
        }

        FrameworkElement addPageTile = BuildAddTile(isBookTile: false);
        ContentGrid.Children.Add(addPageTile);
        entranceItems.Add(addPageTile);

        if (animateEntrance)
            BookAnimationHelper.AnimateGridEntrance(entranceItems);
    }

    private void UpdateBookSubtitleText(IReadOnlyList<PageIndexEntry> pages)
    {
        if (pages.Count == 0)
        {
            BookSubtitleText.Text = "Noch keine Seiten";
            return;
        }

        bool showDateSuffix = ActualWidth <= 0 || ActualWidth >= 1080;
        if (!showDateSuffix)
        {
            BookSubtitleText.Text = PagesWord(pages.Count);
            return;
        }

        long maxUpdated = 0;
        for (int i = 0; i < pages.Count; i++)
        {
            if (pages[i].UpdatedMs > maxUpdated)
                maxUpdated = pages[i].UpdatedMs;
        }

        BookSubtitleText.Text = maxUpdated > 0
            ? $"{PagesWord(pages.Count)} · zuletzt bearbeitet {FormatDay(maxUpdated)}"
            : PagesWord(pages.Count);
    }

    // ---------- Shelf Book Tile Builder ----------

    private FrameworkElement BuildShelfBookTile(
        BookEntry book,
        int pageCount,
        long lastActivityMs,
        out BookCoverControl coverControl,
        out FrameworkElement captionElement)
    {
        var tile = new Grid
        {
            RowSpacing = 13,
            VerticalAlignment = VerticalAlignment.Top
        };
        tile.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        tile.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var cover = new BookCoverControl
        {
            BookName = book.Name,
            ColorKey = book.ColorKey,
            PageCount = pageCount,
            ShowPageCountBadge = true,
            IsMini = false,
            IsDarkMode = _isDarkMode,
            IsInteractive = true,
            EnforceAspectRatio = true,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        ToolTipService.SetToolTip(cover, book.Name);
        cover.Tapped += (_, e) =>
        {
            e.Handled = true;
            OpenBook(book.Id, animate: true);
        };
        Grid.SetRow(cover, 0);
        tile.Children.Add(cover);
        coverControl = cover;

        // Caption row: Name + "N Seiten · dd.MM.yyyy" + ⋯ button
        var captionGrid = new Grid
        {
            ColumnSpacing = 4,
            Padding = new Thickness(2, 0, 0, 0)
        };
        captionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        captionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var textStack = new StackPanel { Spacing = 1 };
        textStack.Children.Add(new TextBlock
        {
            Text = book.Name,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = HomeThemePalette.Brush(HomeThemePalette.Text(_isDarkMode)),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        textStack.Children.Add(new TextBlock
        {
            Text = $"{(pageCount > 0 ? PagesWord(pageCount) : "Leer")} · {FormatDay(lastActivityMs)}",
            FontSize = 12.5,
            Foreground = HomeThemePalette.Brush(HomeThemePalette.Muted(_isDarkMode)),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(textStack, 0);
        captionGrid.Children.Add(textStack);

        var menuBtn = CreateEllipsisButton("Buch bearbeiten");
        menuBtn.Margin = new Thickness(0, -4, -6, 0);
        menuBtn.Tapped += (_, e) => e.Handled = true;
        menuBtn.Click += (_, _) => ShowBookContextMenu(book, menuBtn);
        Grid.SetColumn(menuBtn, 1);
        captionGrid.Children.Add(menuBtn);

        // Right-click anywhere on the book tile opens the same context menu
        tile.RightTapped += (_, e) =>
        {
            e.Handled = true;
            ShowBookContextMenu(book, menuBtn);
        };

        Grid.SetRow(captionGrid, 1);
        tile.Children.Add(captionGrid);
        captionElement = captionGrid;

        return tile;
    }

    // ---------- Inside-Book Page Card Builder ----------

    private FrameworkElement BuildPageCard(
        PageIndexEntry page,
        int pageNumber,
        BookEntry owningBook,
        int generation)
    {
        UiColor panel = HomeThemePalette.Panel(_isDarkMode);
        UiColor border = HomeThemePalette.Border(_isDarkMode);
        UiColor text = HomeThemePalette.Text(_isDarkMode);
        UiColor muted = HomeThemePalette.Muted(_isDarkMode);
        UiColor accent = HomeThemePalette.Accent(_isDarkMode);

        // Outer host for smooth 120Hz elevation lift + animated drop shadow
        var cardHost = new Grid
        {
            VerticalAlignment = VerticalAlignment.Stretch
        };

        var restShadow = new Border
        {
            CornerRadius = new CornerRadius(14),
            Margin = new Thickness(1, 3, 1, -2),
            Background = HomeThemePalette.Brush(UiColor.FromArgb(_isDarkMode ? (byte)95 : (byte)20, 0, 0, 0)),
            IsHitTestVisible = false
        };
        var hoverShadow = new Border
        {
            CornerRadius = new CornerRadius(15),
            Margin = new Thickness(2, 9, 2, -7),
            Background = HomeThemePalette.Brush(UiColor.FromArgb(_isDarkMode ? (byte)115 : (byte)28, 0, 0, 0)),
            Opacity = 0,
            IsHitTestVisible = false
        };

        var cardBorder = new Border
        {
            Background = HomeThemePalette.Brush(panel),
            BorderBrush = HomeThemePalette.Brush(border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            VerticalAlignment = VerticalAlignment.Stretch
        };

        if (BookAnimationHelper.AnimationsEnabled)
        {
            cardHost.TranslationTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(200) };
            cardHost.ScaleTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(140) };
            hoverShadow.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(200) };
        }
        cardHost.SizeChanged += (_, e) =>
            cardHost.CenterPoint = new Vector3((float)(e.NewSize.Width * 0.5), (float)(e.NewSize.Height * 0.5), 0f);

        cardHost.PointerEntered += (_, _) =>
        {
            if (BookAnimationHelper.AnimationsEnabled)
            {
                cardHost.Translation = new Vector3(0f, -3f, 0f);
                hoverShadow.Opacity = 1.0f;
            }
            cardBorder.BorderBrush = HomeThemePalette.Brush(HomeThemePalette.Mix(accent, border, 0.42));
        };
        cardHost.PointerExited += (_, _) =>
        {
            cardHost.Translation = Vector3.Zero;
            cardHost.Scale = Vector3.One;
            hoverShadow.Opacity = 0;
            cardBorder.BorderBrush = HomeThemePalette.Brush(border);
        };
        cardHost.PointerPressed += (_, _) =>
        {
            if (BookAnimationHelper.AnimationsEnabled)
            {
                cardHost.Translation = new Vector3(0f, -1f, 0f);
                cardHost.Scale = new Vector3(0.99f, 0.99f, 1f);
                hoverShadow.Opacity = 0.45f;
            }
        };
        cardHost.PointerReleased += (_, _) =>
        {
            cardHost.Scale = Vector3.One;
            if (BookAnimationHelper.AnimationsEnabled)
            {
                cardHost.Translation = new Vector3(0f, -3f, 0f);
                hoverShadow.Opacity = 1.0f;
            }
        };
        cardHost.PointerCaptureLost += (_, _) =>
        {
            cardHost.Scale = Vector3.One;
            cardHost.Translation = Vector3.Zero;
            hoverShadow.Opacity = 0;
        };

        cardHost.Tapped += (_, e) =>
        {
            e.Handled = true;
            OpenPageRequested?.Invoke(page);
        };

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Top 4:3 thumbnail / paper placeholder area
        var thumbBox = new AspectRatioBox
        {
            AspectRatio = 4.0 / 3.0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var thumbContainer = new Border
        {
            CornerRadius = new CornerRadius(13, 13, 0, 0),
            BorderBrush = HomeThemePalette.Brush(border),
            BorderThickness = new Thickness(0, 0, 0, 1)
        };

        var thumbLayers = new Grid();

        // Layer 1: Crisp paper-format placeholder (always built cleanly as fallback / initial view)
        FrameworkElement placeholder = BuildPaperPlaceholder(page);
        thumbLayers.Children.Add(placeholder);

        // Layer 2: Async thumbnail image if available
        if (!string.IsNullOrWhiteSpace(page.ThumbnailDataUrl))
        {
            var img = new Image
            {
                Stretch = Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0,
                Visibility = Visibility.Collapsed
            };
            if (BookAnimationHelper.AnimationsEnabled)
                img.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(140) };
            thumbLayers.Children.Add(img);
            _ = LoadThumbnailAsync(page, img, placeholder, generation);
        }

        // Layer 3: Page number pill (bottom-left)
        UiColor pillBg = HomeThemePalette.WithAlpha(panel, 232);
        var pageNoBadge = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(10, 0, 0, 9),
            MinWidth = 24,
            Height = 22,
            Padding = new Thickness(7, 0, 7, 0),
            CornerRadius = new CornerRadius(11),
            Background = HomeThemePalette.Brush(pillBg),
            BorderBrush = HomeThemePalette.Brush(border),
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = pageNumber.ToString(GermanCulture),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = HomeThemePalette.Brush(muted),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        thumbLayers.Children.Add(pageNoBadge);

        // Layer 4: Format tag pill (bottom-right: "DIN A4 hoch", "Cornell (DIN A4)", "Unendlich", etc.)
        string formatLabel = FormatPageTag(page.Paper);
        var formatBadge = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(42, 0, 10, 9),
            Height = 22,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(11),
            Background = HomeThemePalette.Brush(pillBg),
            BorderBrush = HomeThemePalette.Brush(border),
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = formatLabel,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = HomeThemePalette.Brush(muted),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        thumbLayers.Children.Add(formatBadge);

        thumbContainer.Child = thumbLayers;
        thumbBox.Content = thumbContainer;
        Grid.SetRow(thumbBox, 0);
        rootGrid.Children.Add(thumbBox);

        // Bottom metadata bar: title, last-modified timestamp, and ⋯ button
        var metaGrid = new Grid
        {
            MinHeight = 62,
            Padding = new Thickness(15, 10, 8, 10),
            ColumnSpacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var metaText = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center
        };
        var titleBlock = new TextBlock
        {
            Text = page.Name,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = HomeThemePalette.Brush(text),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        ToolTipService.SetToolTip(titleBlock, page.Name);
        metaText.Children.Add(titleBlock);

        metaText.Children.Add(new TextBlock
        {
            Text = FormatDateTime(page.UpdatedMs),
            FontSize = 12.5,
            Foreground = HomeThemePalette.Brush(muted),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(metaText, 0);
        metaGrid.Children.Add(metaText);

        var menuBtn = CreateEllipsisButton("Seite bearbeiten");
        menuBtn.PointerPressed += (_, e) => e.Handled = true;
        menuBtn.Tapped += (_, e) => e.Handled = true;
        menuBtn.Click += (_, _) => ShowPageContextMenu(page, owningBook, menuBtn);
        Grid.SetColumn(menuBtn, 1);
        metaGrid.Children.Add(menuBtn);

        // Right-click anywhere on the page card opens the same context menu
        cardHost.RightTapped += (_, e) =>
        {
            e.Handled = true;
            ShowPageContextMenu(page, owningBook, menuBtn);
        };

        Grid.SetRow(metaGrid, 1);
        rootGrid.Children.Add(metaGrid);

        cardBorder.Child = rootGrid;
        cardHost.Children.Add(hoverShadow);
        cardHost.Children.Add(restShadow);
        cardHost.Children.Add(cardBorder);
        return cardHost;
    }

    private FrameworkElement BuildPaperPlaceholder(PageIndexEntry page)
    {
        PaperConfig paper = page.Paper ?? PaperConfig.CreateInfinite(page.Background);
        BgPattern bg = page.Background;
        UiColor paperCol = HomeThemePalette.Paper(_isDarkMode);
        UiColor deskCol = HomeThemePalette.Desk(_isDarkMode);
        UiColor dotCol = HomeThemePalette.Dot(_isDarkMode);
        UiColor borderCol = HomeThemePalette.Border(_isDarkMode);

        if (paper.IsInfinite)
        {
            var infGrid = new Grid
            {
                Background = HomeThemePalette.Brush(paperCol),
                IsHitTestVisible = false
            };
            var patternPath = CreatePatternPath(bg, dotCol, 14.0, 17.0);
            infGrid.Children.Add(patternPath);
            infGrid.SizeChanged += (_, e) => UpdatePatternGeometry(patternPath, bg, e.NewSize.Width, e.NewSize.Height, 14.0, 17.0);
            return infGrid;
        }

        // Fixed DIN sheet centered over desk surface
        var deskGrid = new Grid
        {
            Background = HomeThemePalette.Brush(deskCol),
            Padding = new Thickness(14),
            IsHitTestVisible = false
        };

        double aspect = paper.SheetWidth > 0 && paper.SheetHeight > 0
            ? paper.SheetWidth / paper.SheetHeight
            : (210.0 / 297.0);

        var sheetShadow = new Border
        {
            CornerRadius = new CornerRadius(3),
            Background = HomeThemePalette.Brush(UiColor.FromArgb(_isDarkMode ? (byte)115 : (byte)38, 0, 0, 0)),
            Margin = new Thickness(0, 3, 0, -2),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var sheetBorder = new Border
        {
            Background = HomeThemePalette.Brush(paperCol),
            BorderBrush = HomeThemePalette.Brush(borderCol),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var sheetInner = new Grid();

        if (paper.IsA3Landscape)
        {
            // Left half PDF tint + center fold
            var leftTint = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = HomeThemePalette.Brush(
                    HomeThemePalette.WithAlpha(HomeThemePalette.Accent(_isDarkMode), 24))
            };
            var foldLine = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Width = 1,
                Background = HomeThemePalette.Brush(HomeThemePalette.WithAlpha(borderCol, 170))
            };
            sheetInner.Children.Add(leftTint);
            sheetInner.Children.Add(foldLine);
            sheetInner.SizeChanged += (_, e) => leftTint.Width = Math.Max(0, e.NewSize.Width * 0.5);
        }

        var sheetPattern = CreatePatternPath(bg, dotCol, 9.5, 11.0);
        sheetInner.Children.Add(sheetPattern);

        // Cornell overlay lines & tints
        if (paper.IsCornell)
        {
            UiColor cl = HomeThemePalette.CornellLine(_isDarkMode);
            UiColor clt = HomeThemePalette.CornellTint(_isDarkMode);
            var cornellCanvas = new Canvas { IsHitTestVisible = false };
            var cueTint = new Rectangle { Fill = HomeThemePalette.Brush(clt) };
            var sumTint = new Rectangle { Fill = HomeThemePalette.Brush(clt) };
            var hLine = new Rectangle { Height = 1, Fill = HomeThemePalette.Brush(cl) };
            var sLine = new Rectangle { Height = 1, Fill = HomeThemePalette.Brush(cl) };
            var cLine = new Rectangle { Width = 1, Fill = HomeThemePalette.Brush(cl) };
            cornellCanvas.Children.Add(cueTint);
            cornellCanvas.Children.Add(sumTint);
            cornellCanvas.Children.Add(hLine);
            cornellCanvas.Children.Add(sLine);
            cornellCanvas.Children.Add(cLine);
            sheetInner.Children.Add(cornellCanvas);

            sheetInner.SizeChanged += (_, e) =>
            {
                double sw = e.NewSize.Width;
                double sh = e.NewSize.Height;
                if (sw <= 2 || sh <= 2) return;
                double hy = Math.Round(sh * (24.0 / 297.0));
                double sy = Math.Round(sh * ((297.0 - 50.0) / 297.0));
                double cx = Math.Round(sw * (63.5 / 210.0));

                Canvas.SetLeft(cueTint, 0);
                Canvas.SetTop(cueTint, hy);
                cueTint.Width = cx;
                cueTint.Height = Math.Max(0, sy - hy);

                Canvas.SetLeft(sumTint, 0);
                Canvas.SetTop(sumTint, sy);
                sumTint.Width = sw;
                sumTint.Height = Math.Max(0, sh - sy);

                Canvas.SetLeft(hLine, 0);
                Canvas.SetTop(hLine, hy);
                hLine.Width = sw;

                Canvas.SetLeft(sLine, 0);
                Canvas.SetTop(sLine, sy);
                sLine.Width = sw;

                Canvas.SetLeft(cLine, cx);
                Canvas.SetTop(cLine, hy);
                cLine.Height = Math.Max(0, sy - hy);
            };
        }

        sheetInner.SizeChanged += (_, e) =>
            UpdatePatternGeometry(sheetPattern, bg, e.NewSize.Width, e.NewSize.Height, 9.5, 11.0);

        sheetBorder.Child = sheetInner;
        deskGrid.Children.Add(sheetShadow);
        deskGrid.Children.Add(sheetBorder);

        deskGrid.SizeChanged += (_, e) =>
        {
            double availW = Math.Max(20, e.NewSize.Width - 28);
            double availH = Math.Max(20, e.NewSize.Height - 28);
            double sw, sh;
            if (availW / availH > aspect)
            {
                sh = availH;
                sw = Math.Round(sh * aspect);
            }
            else
            {
                sw = availW;
                sh = Math.Round(sw / aspect);
            }
            sheetBorder.Width = sw;
            sheetBorder.Height = sh;
            sheetShadow.Width = sw;
            sheetShadow.Height = sh;
        };

        return deskGrid;
    }

    private static XamlPath CreatePatternPath(BgPattern bg, UiColor color, double dotStep, double lineStep)
    {
        var path = new XamlPath { IsHitTestVisible = false };
        if (bg == BgPattern.Dots)
            path.Fill = HomeThemePalette.Brush(color);
        else if (bg is BgPattern.Grid or BgPattern.Lines)
        {
            path.Stroke = HomeThemePalette.Brush(color);
            path.StrokeThickness = 1.0;
        }
        return path;
    }

    private static void UpdatePatternGeometry(
        XamlPath path,
        BgPattern bg,
        double width,
        double height,
        double step,
        double lineStep)
    {
        if (bg == BgPattern.Blank || width <= 4 || height <= 4)
        {
            path.Data = null;
            return;
        }

        var group = new GeometryGroup();
        if (bg == BgPattern.Dots)
        {
            for (double y = step * 0.65; y < height - 2; y += step)
            {
                for (double x = step * 0.65; x < width - 2; x += step)
                {
                    group.Children.Add(new EllipseGeometry
                    {
                        Center = new Point(x, y),
                        RadiusX = 1.0,
                        RadiusY = 1.0
                    });
                }
            }
        }
        else if (bg == BgPattern.Grid)
        {
            for (double x = step; x < width - 1; x += step)
                group.Children.Add(new LineGeometry { StartPoint = new Point(x, 0), EndPoint = new Point(x, height) });
            for (double y = step; y < height - 1; y += step)
                group.Children.Add(new LineGeometry { StartPoint = new Point(0, y), EndPoint = new Point(width, y) });
        }
        else if (bg == BgPattern.Lines)
        {
            for (double y = lineStep; y < height - 1; y += lineStep)
                group.Children.Add(new LineGeometry { StartPoint = new Point(0, y), EndPoint = new Point(width, y) });
        }

        path.Data = group;
    }

    private static long ComputeThumbnailVersionStamp(string src)
    {
        if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return src.GetHashCode(StringComparison.Ordinal);

        try
        {
            string path = src;
            if (!File.Exists(path) && Uri.TryCreate(src, UriKind.Absolute, out Uri? uri) && uri.IsFile)
                path = uri.LocalPath;

            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                return info.LastWriteTimeUtc.Ticks ^ (info.Length * 397L);
            }
        }
        catch
        {
            // Fall back to string hash if filesystem metadata cannot be queried
        }

        return src.GetHashCode(StringComparison.Ordinal);
    }

    private void PruneStaleThumbnails(IReadOnlyList<PageIndexEntry> pages)
    {
        if (_thumbCache.Count == 0) return;

        var liveKeys = new HashSet<(string PageId, long UpdatedMs, int SourceLen, long VersionStamp)>();
        for (int i = 0; i < pages.Count; i++)
        {
            PageIndexEntry p = pages[i];
            if (!string.IsNullOrWhiteSpace(p.ThumbnailDataUrl))
            {
                long stamp = ComputeThumbnailVersionStamp(p.ThumbnailDataUrl);
                liveKeys.Add((p.Id, p.UpdatedMs, p.ThumbnailDataUrl.Length, stamp));
            }
        }

        List<(string PageId, long UpdatedMs, int SourceLen, long VersionStamp)>? toRemove = null;
        foreach (var key in _thumbCache.Keys)
        {
            if (!liveKeys.Contains(key))
                (toRemove ??= new()).Add(key);
        }

        if (toRemove != null)
        {
            for (int i = 0; i < toRemove.Count; i++)
                _thumbCache.Remove(toRemove[i]);
        }
    }

    private async Task LoadThumbnailAsync(
        PageIndexEntry page,
        Image targetImage,
        FrameworkElement placeholder,
        int generation)
    {
        string? src = page.ThumbnailDataUrl;
        if (string.IsNullOrWhiteSpace(src)) return;

        long versionStamp = ComputeThumbnailVersionStamp(src);
        var cacheKey = (page.Id, page.UpdatedMs, src.Length, versionStamp);
        if (_thumbCache.TryGetValue(cacheKey, out BitmapImage? cached))
        {
            if (generation != _renderGeneration) return;
            targetImage.Source = cached;
            targetImage.Visibility = Visibility.Visible;
            targetImage.Opacity = 1;
            placeholder.Visibility = Visibility.Collapsed;
            return;
        }

        try
        {
            byte[]? bytes = null;
            if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                int comma = src.IndexOf(',');
                if (comma > 0 && comma + 1 < src.Length)
                {
                    string header = src[..comma];
                    string payload = src[(comma + 1)..];
                    if (header.Contains(";base64", StringComparison.OrdinalIgnoreCase))
                        bytes = Convert.FromBase64String(payload);
                }
            }
            else if (File.Exists(src))
            {
                bytes = await File.ReadAllBytesAsync(src);
            }
            else if (Uri.TryCreate(src, UriKind.Absolute, out Uri? uri) && uri.IsFile && File.Exists(uri.LocalPath))
            {
                bytes = await File.ReadAllBytesAsync(uri.LocalPath);
            }

            if (bytes == null || bytes.Length == 0 || generation != _renderGeneration)
                return;

            var bmp = new BitmapImage();
            using (var stream = new InMemoryRandomAccessStream())
            {
                using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(bytes);
                    await writer.StoreAsync();
                    writer.DetachStream();
                }
                stream.Seek(0);
                await bmp.SetSourceAsync(stream);
            }

            if (generation != _renderGeneration) return;

            if (_thumbCache.Count > 128)
                _thumbCache.Clear();
            _thumbCache[cacheKey] = bmp;

            targetImage.Source = bmp;
            targetImage.Visibility = Visibility.Visible;
            targetImage.Opacity = 1;
            placeholder.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // Keep crisp paper placeholder on corrupt/unreadable thumbnail
        }
    }

    // ---------- Dashed Add-Tile & Empty State Builders ----------

    private FrameworkElement BuildAddTile(bool isBookTile)
    {
        UiColor dash = HomeThemePalette.Dash(_isDarkMode);
        UiColor accent = HomeThemePalette.Accent(_isDarkMode);
        UiColor accentSoft = HomeThemePalette.AccentSoft(_isDarkMode);
        UiColor panel = HomeThemePalette.Panel(_isDarkMode);
        UiColor muted = HomeThemePalette.Muted(_isDarkMode);

        double radius = isBookTile ? 12 : 14;
        var bgBorder = new Border
        {
            CornerRadius = isBookTile ? new CornerRadius(5, 13, 13, 5) : new CornerRadius(14),
            Background = HomeThemePalette.Brush(UiColor.FromArgb(0, 0, 0, 0))
        };

        var dashedOutline = new Rectangle
        {
            RadiusX = radius,
            RadiusY = radius,
            Stroke = HomeThemePalette.Brush(dash),
            StrokeThickness = 2,
            StrokeDashArray = new DoubleCollection { 4.0, 3.0 },
            Fill = HomeThemePalette.Brush(UiColor.FromArgb(0, 0, 0, 0)),
            IsHitTestVisible = false
        };

        var plusCircle = new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(23),
            Background = HomeThemePalette.Brush(panel),
            BorderBrush = HomeThemePalette.Brush(HomeThemePalette.Border(_isDarkMode)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            CenterPoint = new Vector3(23f, 23f, 0f),
            Child = new FontIcon
            {
                Glyph = "\uE710",
                FontSize = 18,
                Foreground = HomeThemePalette.Brush(accent),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        if (BookAnimationHelper.AnimationsEnabled)
            plusCircle.ScaleTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(160) };

        var label = new TextBlock
        {
            Text = isBookTile ? "Neues Buch" : "Neue Seite",
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = HomeThemePalette.Brush(muted),
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var contentStack = new StackPanel
        {
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        contentStack.Children.Add(plusCircle);
        contentStack.Children.Add(label);

        var innerGrid = new Grid();
        innerGrid.Children.Add(bgBorder);
        innerGrid.Children.Add(dashedOutline);
        innerGrid.Children.Add(contentStack);

        innerGrid.PointerEntered += (_, _) =>
        {
            dashedOutline.Stroke = HomeThemePalette.Brush(accent);
            bgBorder.Background = HomeThemePalette.Brush(accentSoft);
            label.Foreground = HomeThemePalette.Brush(accent);
            if (BookAnimationHelper.AnimationsEnabled)
                plusCircle.Scale = new Vector3(1.08f, 1.08f, 1f);
        };
        innerGrid.PointerExited += (_, _) =>
        {
            dashedOutline.Stroke = HomeThemePalette.Brush(dash);
            bgBorder.Background = HomeThemePalette.Brush(UiColor.FromArgb(0, 0, 0, 0));
            label.Foreground = HomeThemePalette.Brush(muted);
            plusCircle.Scale = Vector3.One;
        };
        innerGrid.Tapped += async (_, e) =>
        {
            e.Handled = true;
            if (isBookTile)
                await ShowCreateBookDialogAsync();
            else
                await ShowCreatePageDialogAsync();
        };

        if (isBookTile)
        {
            // Aligns cleanly with the 3:4 book cover height
            return new AspectRatioBox
            {
                AspectRatio = 3.0 / 4.0,
                VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = innerGrid
            };
        }

        // In book mode stretches to match sibling page cards
        innerGrid.VerticalAlignment = VerticalAlignment.Stretch;
        innerGrid.MinHeight = 215;
        return innerGrid;
    }

    private FrameworkElement BuildEmptyState(bool inBook, BookEntry? activeBook)
    {
        UiColor text = HomeThemePalette.Text(_isDarkMode);
        UiColor muted = HomeThemePalette.Muted(_isDarkMode);
        UiColor accent = HomeThemePalette.Accent(_isDarkMode);

        var root = new StackPanel
        {
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 440
        };

        // Illustration matching NoteApp emptyState()
        var illCanvas = new Canvas
        {
            Width = 200,
            Height = 150,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 14)
        };

        if (!inBook)
        {
            // 3 fanned mini books: teal (-9°), blue (center taller), mustard (+8°)
            AddMiniEmptyBook(illCanvas, "teal", left: 8, top: 38, width: 84, height: 112, angle: -9, originX: 1, originY: 1);
            AddMiniEmptyBook(illCanvas, "mustard", left: 108, top: 38, width: 84, height: 112, angle: 8, originX: 0, originY: 1);
            AddMiniEmptyBook(illCanvas, "blue", left: 58, top: 26, width: 84, height: 124, angle: 0, originX: 0.5, originY: 1);
        }
        else
        {
            // 2 stacked dotted paper sheets with accent strokes in the book's color
            UiColor sheetBg = HomeThemePalette.Paper(_isDarkMode);
            UiColor borderCol = HomeThemePalette.Border(_isDarkMode);
            UiColor dotCol = HomeThemePalette.Dot(_isDarkMode);
            UiColor accentLine = activeBook != null ? activeBook.CoverColor.LightColor : accent;

            var backSheet = new Border
            {
                Width = 124,
                Height = 142,
                CornerRadius = new CornerRadius(10),
                Background = HomeThemePalette.Brush(sheetBg),
                BorderBrush = HomeThemePalette.Brush(borderCol),
                BorderThickness = new Thickness(1),
                Opacity = 0.72,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new CompositeTransform { Rotation = -7, TranslateX = -10, TranslateY = 4 }
            };
            Canvas.SetLeft(backSheet, 38);
            Canvas.SetTop(backSheet, 8);
            illCanvas.Children.Add(backSheet);

            var frontGrid = new Grid();
            var dotPath = CreatePatternPath(BgPattern.Dots, dotCol, 14, 17);
            UpdatePatternGeometry(dotPath, BgPattern.Dots, 122, 140, 14, 17);
            frontGrid.Children.Add(dotPath);
            frontGrid.Children.Add(new Border
            {
                VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(18, 36, 0, 0),
                Width = 74,
                Height = 3.5,
                CornerRadius = new CornerRadius(2),
                Background = HomeThemePalette.Brush(accentLine),
                Opacity = 0.85
            });
            frontGrid.Children.Add(new Border
            {
                VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(18, 54, 0, 0),
                Width = 48,
                Height = 3.5,
                CornerRadius = new CornerRadius(2),
                Background = HomeThemePalette.Brush(accentLine),
                Opacity = 0.85
            });

            var frontSheet = new Border
            {
                Width = 124,
                Height = 142,
                CornerRadius = new CornerRadius(10),
                Background = HomeThemePalette.Brush(sheetBg),
                BorderBrush = HomeThemePalette.Brush(borderCol),
                BorderThickness = new Thickness(1),
                Child = frontGrid
            };
            Canvas.SetLeft(frontSheet, 38);
            Canvas.SetTop(frontSheet, 8);
            illCanvas.Children.Add(frontSheet);
        }

        root.Children.Add(illCanvas);

        root.Children.Add(new TextBlock
        {
            Text = inBook ? "Dieses Buch ist noch leer" : "Dein Regal ist noch leer",
            FontSize = 22,
            FontWeight = FontWeights.SemiBold,
            Foreground = HomeThemePalette.Brush(text),
            TextAlignment = Microsoft.UI.Xaml.TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        });

        root.Children.Add(new TextBlock
        {
            Text = inBook
                ? "Lege die erste Seite an und schreib los."
                : "Lege ein Buch an – zum Beispiel „Mathe“ – und sammle darin deine Seiten.",
            FontSize = 14.5,
            Foreground = HomeThemePalette.Brush(muted),
            TextAlignment = Microsoft.UI.Xaml.TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
            HorizontalAlignment = HorizontalAlignment.Center
        });

        var cta = new Button
        {
            MinHeight = 44,
            Padding = new Thickness(18, 10, 18, 10),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new FontIcon { Glyph = "\uE710", FontSize = 15, Foreground = HomeThemePalette.Brush(UiColor.FromArgb(255, 255, 255, 255)) },
                    new TextBlock
                    {
                        Text = inBook ? "Erste Seite anlegen" : "Erstes Buch anlegen",
                        FontSize = 14.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = HomeThemePalette.Brush(UiColor.FromArgb(255, 255, 255, 255)),
                        VerticalAlignment = VerticalAlignment.Center
                    }
                }
            }
        };
        StylePrimaryButton(cta, accent);
        cta.Click += async (_, _) =>
        {
            if (inBook)
                await ShowCreatePageDialogAsync();
            else
                await ShowCreateBookDialogAsync();
        };
        root.Children.Add(cta);

        return root;
    }

    private void AddMiniEmptyBook(
        Canvas canvas,
        string colorKey,
        double left,
        double top,
        double width,
        double height,
        double angle,
        double originX,
        double originY)
    {
        var mini = new BookCoverControl
        {
            Width = width,
            Height = height,
            ColorKey = colorKey,
            BookName = string.Empty,
            IsMini = true,
            IsDarkMode = _isDarkMode,
            IsInteractive = false,
            EnforceAspectRatio = false,
            RenderTransformOrigin = new Point(originX, originY),
            RenderTransform = new RotateTransform { Angle = angle }
        };
        Canvas.SetLeft(mini, left);
        Canvas.SetTop(mini, top);
        canvas.Children.Add(mini);
    }

    // ---------- Context Menus (⋯) ----------

    private void ShowBookContextMenu(BookEntry book, FrameworkElement anchor)
    {
        var flyout = new MenuFlyout
        {
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight
        };

        var editItem = new MenuFlyoutItem
        {
            Text = "Umbenennen / Farbe",
            Icon = new FontIcon { Glyph = "\uE70F" }
        };
        editItem.Click += async (_, _) => await ShowEditBookDialogAsync(book);
        flyout.Items.Add(editItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var deleteItem = new MenuFlyoutItem
        {
            Text = "Löschen",
            Icon = new FontIcon
            {
                Glyph = "\uE74D",
                Foreground = HomeThemePalette.Brush(HomeThemePalette.Danger(_isDarkMode))
            },
            Foreground = HomeThemePalette.Brush(HomeThemePalette.Danger(_isDarkMode))
        };
        deleteItem.Click += async (_, _) => await ConfirmDeleteBookAsync(book);
        flyout.Items.Add(deleteItem);

        flyout.ShowAt(anchor);
    }

    private void ShowPageContextMenu(PageIndexEntry page, BookEntry owningBook, FrameworkElement anchor)
    {
        var flyout = new MenuFlyout
        {
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight
        };

        var renameItem = new MenuFlyoutItem
        {
            Text = "Umbenennen",
            Icon = new FontIcon { Glyph = "\uE70F" }
        };
        renameItem.Click += async (_, _) => await ShowRenamePageDialogAsync(page);
        flyout.Items.Add(renameItem);

        // Move to another book submenu
        var moveSub = new MenuFlyoutSubItem
        {
            Text = "In anderes Buch verschieben",
            Icon = new FontIcon { Glyph = "\uE8DE" }
        };

        var countByBook = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (PageIndexEntry p in _pages)
            countByBook[p.BookId] = countByBook.TryGetValue(p.BookId, out int c) ? c + 1 : 1;

        var otherBooks = _books
            .Where(b => !string.Equals(b.Id, owningBook.Id, StringComparison.Ordinal))
            .ToList();
        otherBooks.Sort((a, b) => BookCoverPalette.CompareByCreated(a.CreatedMs, a.Id, b.CreatedMs, b.Id));

        foreach (BookEntry target in otherBooks)
        {
            int cnt = countByBook.TryGetValue(target.Id, out int c) ? c : 0;
            var targetItem = new MenuFlyoutItem
            {
                Text = $"{target.Name}  ({PagesWord(cnt)})",
                Icon = new FontIcon
                {
                    Glyph = "\uE82D",
                    Foreground = HomeThemePalette.Brush(target.CoverColor.LightColor)
                }
            };
            targetItem.Click += (_, _) => MovePageRequested?.Invoke(page, target.Id);
            moveSub.Items.Add(targetItem);
        }

        if (MovePageToNewBookRequested != null)
        {
            if (otherBooks.Count > 0)
                moveSub.Items.Add(new MenuFlyoutSeparator());

            var newBookItem = new MenuFlyoutItem
            {
                Text = "Neues Buch …",
                Icon = new FontIcon { Glyph = "\uE710" }
            };
            newBookItem.Click += async (_, _) => await ShowMovePageToNewBookDialogAsync(page);
            moveSub.Items.Add(newBookItem);
        }
        else if (otherBooks.Count == 0)
        {
            moveSub.Items.Add(new MenuFlyoutItem
            {
                Text = "Keine weiteren Bücher",
                IsEnabled = false
            });
        }

        flyout.Items.Add(moveSub);
        flyout.Items.Add(new MenuFlyoutSeparator());

        var deleteItem = new MenuFlyoutItem
        {
            Text = "Löschen",
            Icon = new FontIcon
            {
                Glyph = "\uE74D",
                Foreground = HomeThemePalette.Brush(HomeThemePalette.Danger(_isDarkMode))
            },
            Foreground = HomeThemePalette.Brush(HomeThemePalette.Danger(_isDarkMode))
        };
        deleteItem.Click += async (_, _) => await ConfirmDeletePageAsync(page);
        flyout.Items.Add(deleteItem);

        flyout.ShowAt(anchor);
    }

    // ---------- Dialog Flows ----------

    private async Task ShowCreateBookDialogAsync()
    {
        if (_dialogOpen || _isAnimating || XamlRoot == null) return;
        _dialogOpen = true;
        try
        {
            string suggestedColor = BookCoverPalette.PickNextFreeColorKey(_books.Select(b => b.ColorKey));
            var dlg = new BookEditDialog("Neues Buch", "Neues Buch", suggestedColor, "Anlegen", _isDarkMode)
            {
                XamlRoot = XamlRoot
            };

            Rect? capturedPreviewRect = null;
            dlg.BeforeConfirmClose += previewEl =>
            {
                Rect r = BookAnimationHelper.GetRectRelativeTo(previewEl, FxOverlayCanvas);
                if (r.Width >= 24 && r.Height >= 24)
                    capturedPreviewRect = r;
            };

            ContentDialogResult result = await dlg.ShowAsync();
            if (result == ContentDialogResult.Primary || dlg.IsConfirmed)
            {
                _pendingNewBookExistingIds = new HashSet<string>(_books.Select(b => b.Id), StringComparer.Ordinal);
                _pendingNewBookSourceRect = capturedPreviewRect;
                _pendingFlipPositions = CaptureShelfFlipPositions();
                _pendingNewBookStamp = DateTimeOffset.UtcNow;

                CreateBookRequested?.Invoke(dlg.BookName, dlg.SelectedColorKey);
            }
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private async Task ShowEditBookDialogAsync(BookEntry book)
    {
        if (_dialogOpen || XamlRoot == null) return;
        _dialogOpen = true;
        try
        {
            var dlg = new BookEditDialog("Buch bearbeiten", book.Name, book.ColorKey, "Speichern", _isDarkMode)
            {
                XamlRoot = XamlRoot
            };

            ContentDialogResult result = await dlg.ShowAsync();
            if (result == ContentDialogResult.Primary || dlg.IsConfirmed)
            {
                BookEntry updated = book.Clone();
                updated.Name = dlg.BookName;
                updated.ColorKey = dlg.SelectedColorKey;
                updated.UpdatedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                UpdateBookRequested?.Invoke(updated);
            }
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private async Task ShowMovePageToNewBookDialogAsync(PageIndexEntry page)
    {
        if (_dialogOpen || XamlRoot == null) return;
        _dialogOpen = true;
        try
        {
            string suggestedColor = BookCoverPalette.PickNextFreeColorKey(_books.Select(b => b.ColorKey));
            var dlg = new BookEditDialog("Neues Buch", "Neues Buch", suggestedColor, "Anlegen", _isDarkMode)
            {
                XamlRoot = XamlRoot
            };

            ContentDialogResult result = await dlg.ShowAsync();
            if (result == ContentDialogResult.Primary || dlg.IsConfirmed)
            {
                MovePageToNewBookRequested?.Invoke(page, dlg.BookName, dlg.SelectedColorKey);
            }
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private async Task ConfirmDeleteBookAsync(BookEntry book)
    {
        if (_dialogOpen || XamlRoot == null) return;
        _dialogOpen = true;
        try
        {
            int pageCount = _pages.Count(p => string.Equals(p.BookId, book.Id, StringComparison.Ordinal));
            string msg = pageCount > 0
                ? $"Buch „{book.Name}“ mit {PagesWord(pageCount)} löschen? Das kann nicht rückgängig gemacht werden."
                : $"Buch „{book.Name}“ löschen?";

            if (await ShowConfirmDangerDialogAsync("Buch löschen", msg, "Löschen"))
                DeleteBookRequested?.Invoke(book);
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private async Task ShowCreatePageDialogAsync()
    {
        if (_dialogOpen || XamlRoot == null) return;

        string? targetBookId = _activeBookId;
        if (string.IsNullOrEmpty(targetBookId) && _books.Count > 0)
            targetBookId = _books[0].Id;
        if (string.IsNullOrEmpty(targetBookId))
            return;

        _dialogOpen = true;
        try
        {
            var bookPages = _pages
                .Where(p => string.Equals(p.BookId, targetBookId, StringComparison.Ordinal))
                .ToList();
            bookPages.Sort((a, b) => BookCoverPalette.CompareByCreated(a.CreatedMs, a.Id, b.CreatedMs, b.Id));

            string suggestedTitle = $"Seite {bookPages.Count + 1}";
            BgPattern defaultBg = bookPages.Count > 0 ? bookPages[^1].Background : BgPattern.Dots;
            LastPaperPreference initialPref = _settings.LastPaper ?? new LastPaperPreference();

            var dlg = new PageFormatDialog(suggestedTitle, initialPref, defaultBg, _isDarkMode)
            {
                XamlRoot = XamlRoot
            };

            ContentDialogResult result = await dlg.ShowAsync();
            if (result == ContentDialogResult.Primary || dlg.IsConfirmed)
            {
                _settings.LastPaper = dlg.ResultPreference.Clone();
                CreatePageRequested?.Invoke(targetBookId, dlg.PageTitle, dlg.ResultPaper);
            }
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private async Task ShowRenamePageDialogAsync(PageIndexEntry page)
    {
        if (_dialogOpen || XamlRoot == null) return;
        _dialogOpen = true;
        try
        {
            var input = new TextBox
            {
                Text = page.Name,
                MaxLength = 80,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 9, 12, 9),
                FontSize = 15,
                MinWidth = 340
            };

            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = _isDarkMode ? ElementTheme.Dark : ElementTheme.Light,
                Background = HomeThemePalette.Brush(HomeThemePalette.Panel(_isDarkMode)),
                BorderBrush = HomeThemePalette.Brush(HomeThemePalette.Border(_isDarkMode)),
                Title = "Seite umbenennen",
                PrimaryButtonText = "Umbenennen",
                CloseButtonText = "Abbrechen",
                DefaultButton = ContentDialogButton.Primary,
                CornerRadius = new CornerRadius(16),
                Content = input
            };

            UiColor accent = HomeThemePalette.Accent(_isDarkMode);
            dlg.Resources["AccentButtonBackground"] = HomeThemePalette.Brush(accent);
            dlg.Resources["AccentButtonForeground"] = HomeThemePalette.Brush(UiColor.FromArgb(255, 255, 255, 255));

            dlg.Opened += (_, _) =>
            {
                input.Focus(FocusState.Programmatic);
                input.SelectAll();
            };

            ContentDialogResult result = await dlg.ShowAsync();
            if (result == ContentDialogResult.Primary)
            {
                string trimmed = (input.Text ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(trimmed) && !string.Equals(trimmed, page.Name, StringComparison.Ordinal))
                    RenamePageRequested?.Invoke(page, trimmed);
            }
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private async Task ConfirmDeletePageAsync(PageIndexEntry page)
    {
        if (_dialogOpen || XamlRoot == null) return;
        _dialogOpen = true;
        try
        {
            string msg = $"„{page.Name}“ wirklich löschen? Das kann nicht rückgängig gemacht werden.";
            if (await ShowConfirmDangerDialogAsync("Seite löschen", msg, "Löschen"))
                DeletePageRequested?.Invoke(page);
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private async Task<bool> ShowConfirmDangerDialogAsync(string title, string message, string confirmLabel)
    {
        UiColor danger = HomeThemePalette.Danger(_isDarkMode);
        UiColor dangerHover = HomeThemePalette.Mix(danger, UiColor.FromArgb(255, 255, 255, 255), 0.88);
        UiColor dangerPressed = HomeThemePalette.Mix(danger, UiColor.FromArgb(255, 0, 0, 0), 0.85);
        UiColor white = UiColor.FromArgb(255, 255, 255, 255);

        var primaryStyle = new Style(typeof(Button));
        primaryStyle.Setters.Add(new Setter(Control.BackgroundProperty, HomeThemePalette.Brush(danger)));
        primaryStyle.Setters.Add(new Setter(Control.ForegroundProperty, HomeThemePalette.Brush(white)));
        primaryStyle.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(10)));

        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = _isDarkMode ? ElementTheme.Dark : ElementTheme.Light,
            Background = HomeThemePalette.Brush(HomeThemePalette.Panel(_isDarkMode)),
            BorderBrush = HomeThemePalette.Brush(HomeThemePalette.Border(_isDarkMode)),
            Title = title,
            Content = new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 400,
                FontSize = 14.5,
                Foreground = HomeThemePalette.Brush(HomeThemePalette.Text(_isDarkMode))
            },
            PrimaryButtonText = confirmLabel,
            CloseButtonText = "Abbrechen",
            DefaultButton = ContentDialogButton.Close,
            PrimaryButtonStyle = primaryStyle,
            CornerRadius = new CornerRadius(16)
        };
        dlg.Resources["AccentButtonBackground"] = HomeThemePalette.Brush(danger);
        dlg.Resources["AccentButtonBackgroundPointerOver"] = HomeThemePalette.Brush(dangerHover);
        dlg.Resources["AccentButtonBackgroundPressed"] = HomeThemePalette.Brush(dangerPressed);
        dlg.Resources["AccentButtonForeground"] = HomeThemePalette.Brush(white);

        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }

    // ---------- Header Event Handlers ----------

    private void BackToShelfButton_Click(object sender, RoutedEventArgs e)
        => ShowShelf(animate: true);

    private void BookHeaderMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeBookId == null) return;
        BookEntry? book = _books.Find(b => string.Equals(b.Id, _activeBookId, StringComparison.Ordinal));
        if (book != null)
            ShowBookContextMenu(book, BookHeaderMenuButton);
    }

    private void DarkModeButton_Click(object sender, RoutedEventArgs e)
        => ToggleDarkModeRequested?.Invoke();

    private void BackupButton_Click(object sender, RoutedEventArgs e)
        => BackupRequested?.Invoke();

    private void RestoreButton_Click(object sender, RoutedEventArgs e)
        => RestoreRequested?.Invoke();

    private async void NewBookButton_Click(object sender, RoutedEventArgs e)
        => await ShowCreateBookDialogAsync();

    private async void NewPageButton_Click(object sender, RoutedEventArgs e)
        => await ShowCreatePageDialogAsync();

    // ---------- Responsive Layout & Visual Helpers ----------

    private void OnHomeSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateResponsiveHeader(e.NewSize.Width);
    }

    private void UpdateResponsiveHeader(double width)
    {
        if (width <= 0) return;

        bool compact = width < 1140;
        bool narrow = width < 840;
        bool stacked = width < 680;

        DarkModeLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        DarkModeButton.Padding = compact ? new Thickness(12, 8, 12, 8) : new Thickness(14, 8, 14, 8);

        BackupLabel.Visibility = narrow && !stacked ? Visibility.Collapsed : Visibility.Visible;
        RestoreLabel.Visibility = narrow && !stacked ? Visibility.Collapsed : Visibility.Visible;

        // Clean 2-row wrap below 680 DIPs (portrait / half-screen Surface Pro 11) so nothing clips
        if (stacked)
        {
            Grid.SetRow(HeaderActionsPanel, 1);
            Grid.SetColumn(HeaderActionsPanel, 0);
            Grid.SetColumnSpan(HeaderActionsPanel, 2);
            HeaderActionsPanel.HorizontalAlignment = HorizontalAlignment.Left;
            Grid.SetColumnSpan(ShelfHeaderPanel, 2);
            Grid.SetColumnSpan(BookHeaderPanel, 2);
            HeaderGrid.Padding = new Thickness(18, 16, 18, 10);
            ShelfTitleText.FontSize = 26;
            BookTitleText.FontSize = 26;
        }
        else
        {
            Grid.SetRow(HeaderActionsPanel, 0);
            Grid.SetColumn(HeaderActionsPanel, 1);
            Grid.SetColumnSpan(HeaderActionsPanel, 1);
            HeaderActionsPanel.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumnSpan(ShelfHeaderPanel, 1);
            Grid.SetColumnSpan(BookHeaderPanel, 1);
            HeaderGrid.Padding = narrow
                ? new Thickness(20, 18, 20, 10)
                : new Thickness(36, 22, 36, 12);
            ShelfTitleText.FontSize = 30;
            BookTitleText.FontSize = 30;
        }

        if (_activeBookId != null)
        {
            var pages = _pages.Where(p => string.Equals(p.BookId, _activeBookId, StringComparison.Ordinal)).ToList();
            UpdateBookSubtitleText(pages);
        }
    }

    private void UpdateBookTintOverlay()
    {
        if (_activeBookId == null)
        {
            BookTintOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        BookEntry? book = _books.Find(b => string.Equals(b.Id, _activeBookId, StringComparison.Ordinal));
        if (book == null)
        {
            BookTintOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        UiColor c1 = book.CoverColor.LightColor;
        byte tintAlpha = _isDarkMode ? (byte)34 : (byte)28; // ~13% dark / ~11% light matching #home.inbook

        var wash = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        wash.GradientStops.Add(new GradientStop { Color = HomeThemePalette.WithAlpha(c1, tintAlpha), Offset = 0.0 });
        wash.GradientStops.Add(new GradientStop { Color = HomeThemePalette.WithAlpha(c1, 0), Offset = 1.0 });

        BookTintOverlay.Background = wash;
        BookTintOverlay.Visibility = Visibility.Visible;
    }

    private Button CreateEllipsisButton(string tooltip)
    {
        UiColor hover = HomeThemePalette.Hover(_isDarkMode);
        UiColor muted = HomeThemePalette.Muted(_isDarkMode);
        UiColor text = HomeThemePalette.Text(_isDarkMode);

        var btn = new Button
        {
            Width = 40,
            Height = 40,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(20),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Top,
            Content = new FontIcon
            {
                Glyph = "\uE712",
                FontSize = 17,
                Foreground = HomeThemePalette.Brush(muted)
            }
        };
        ToolTipService.SetToolTip(btn, tooltip);
        StyleTransparentIconButton(btn, hover, muted, text);
        return btn;
    }

    private static void StylePrimaryButton(Button btn, UiColor accent)
    {
        UiColor hover = HomeThemePalette.Mix(accent, UiColor.FromArgb(255, 255, 255, 255), 0.90);
        UiColor pressed = HomeThemePalette.Mix(accent, UiColor.FromArgb(255, 0, 0, 0), 0.88);
        UiColor white = UiColor.FromArgb(255, 255, 255, 255);

        btn.Background = HomeThemePalette.Brush(accent);
        btn.Foreground = HomeThemePalette.Brush(white);
        btn.Resources["ButtonBackground"] = HomeThemePalette.Brush(accent);
        btn.Resources["ButtonBackgroundPointerOver"] = HomeThemePalette.Brush(hover);
        btn.Resources["ButtonBackgroundPressed"] = HomeThemePalette.Brush(pressed);
        btn.Resources["ButtonForeground"] = HomeThemePalette.Brush(white);
        btn.Resources["ButtonForegroundPointerOver"] = HomeThemePalette.Brush(white);
        btn.Resources["ButtonForegroundPressed"] = HomeThemePalette.Brush(white);
    }

    private static void StyleSurfaceButton(Button btn, UiColor surface, UiColor hover, UiColor border, UiColor text)
    {
        btn.Background = HomeThemePalette.Brush(surface);
        btn.BorderBrush = HomeThemePalette.Brush(border);
        btn.Foreground = HomeThemePalette.Brush(text);
        btn.Resources["ButtonBackground"] = HomeThemePalette.Brush(surface);
        btn.Resources["ButtonBackgroundPointerOver"] = HomeThemePalette.Brush(hover);
        btn.Resources["ButtonBackgroundPressed"] = HomeThemePalette.Brush(hover);
        btn.Resources["ButtonBorderBrush"] = HomeThemePalette.Brush(border);
        btn.Resources["ButtonBorderBrushPointerOver"] = HomeThemePalette.Brush(border);
        btn.Resources["ButtonBorderBrushPressed"] = HomeThemePalette.Brush(border);
        btn.Resources["ButtonForeground"] = HomeThemePalette.Brush(text);
        btn.Resources["ButtonForegroundPointerOver"] = HomeThemePalette.Brush(text);
        btn.Resources["ButtonForegroundPressed"] = HomeThemePalette.Brush(text);
    }

    private static void StyleSegmentButton(Button btn, UiColor hover, UiColor text)
    {
        UiColor clear = UiColor.FromArgb(0, 0, 0, 0);
        btn.Background = HomeThemePalette.Brush(clear);
        btn.Foreground = HomeThemePalette.Brush(text);
        btn.Resources["ButtonBackground"] = HomeThemePalette.Brush(clear);
        btn.Resources["ButtonBackgroundPointerOver"] = HomeThemePalette.Brush(hover);
        btn.Resources["ButtonBackgroundPressed"] = HomeThemePalette.Brush(hover);
        btn.Resources["ButtonForeground"] = HomeThemePalette.Brush(text);
        btn.Resources["ButtonForegroundPointerOver"] = HomeThemePalette.Brush(text);
        btn.Resources["ButtonForegroundPressed"] = HomeThemePalette.Brush(text);
    }

    private static void StyleTransparentIconButton(Button btn, UiColor hover, UiColor normalFg, UiColor hoverFg)
    {
        UiColor clear = UiColor.FromArgb(0, 0, 0, 0);
        btn.Background = HomeThemePalette.Brush(clear);
        btn.Foreground = HomeThemePalette.Brush(normalFg);
        btn.Resources["ButtonBackground"] = HomeThemePalette.Brush(clear);
        btn.Resources["ButtonBackgroundPointerOver"] = HomeThemePalette.Brush(hover);
        btn.Resources["ButtonBackgroundPressed"] = HomeThemePalette.Brush(hover);
        btn.Resources["ButtonForeground"] = HomeThemePalette.Brush(normalFg);
        btn.Resources["ButtonForegroundPointerOver"] = HomeThemePalette.Brush(hoverFg);
        btn.Resources["ButtonForegroundPressed"] = HomeThemePalette.Brush(hoverFg);
    }

    // ---------- German Formatters ----------

    private static string BooksWord(int n) => n == 1 ? "1 Buch" : $"{n} Bücher";
    private static string PagesWord(int n) => n == 1 ? "1 Seite" : $"{n} Seiten";
    private static string SheetsWord(int n) => n == 1 ? "1 Blatt" : $"{n} Blätter";

    private static string FormatPageTag(PaperConfig? paper)
    {
        if (paper == null || paper.IsInfinite)
            return "Unendlich";

        string baseName = paper.DisplayName;
        int sheets = paper.EffectiveSheetCount;
        return sheets > 1 ? $"{baseName} · {SheetsWord(sheets)}" : baseName;
    }

    private static string FormatDay(long epochMs)
    {
        if (epochMs <= 0) return string.Empty;
        return DateTimeOffset.FromUnixTimeMilliseconds(epochMs)
            .ToLocalTime()
            .ToString("dd.MM.yyyy", GermanCulture);
    }

    private static string FormatDateTime(long epochMs)
    {
        if (epochMs <= 0) return string.Empty;
        return DateTimeOffset.FromUnixTimeMilliseconds(epochMs)
            .ToLocalTime()
            .ToString("dd.MM.yyyy, HH:mm", GermanCulture);
    }
}

using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using NotizenWinUI.Engine;
using NotizenWinUI.Models;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using WinRT.Interop;

namespace NotizenWinUI.UI.Editor;

/// <summary>
/// NoteApp v1.6.4 Explanation / Note Card overlay (<c>#noteCard</c> + <c>#ncDim</c>):
/// anchored compact card, Glance 85% fullscreen mode, horizontal multi-image strip + centered
/// swipe/arrow image viewer (Clipboard / File Picker / Drag &amp; Drop), multiline text editor,
/// and 120Hz zoomable Win2D writing surface on a SINGLE opaque <see cref="CanvasSwapChainPanel"/>
/// (<see cref="CanvasAlphaMode.Ignore"/>) + <c>_sceneCache</c> (zero black-cutout bugs, 0% idle GPU).
/// </summary>
public sealed partial class NoteCardOverlay : UserControl
{
    private const float MinInkZoom = 1f;
    private const float MaxInkZoom = 8f;
    private const double HoldStraightMs = 450.0;
    private const long PalmRejectWindowMs = 500;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif"
    };

    private sealed class ActiveStrokeSession
    {
        public required uint PointerId { get; init; }
        public required bool IsErase { get; init; }
        public required bool IsTouch { get; init; }
        public required NoteCardToolKind Tool { get; init; }
        public required float InkScaleAtStart { get; init; }
        public required Vector2 PanAtStart { get; init; }
        public required Vector2 StartScreen { get; init; }
        public Vector2 StillScreen { get; set; }
        public OneEuroStrokeFilter? Filter { get; init; }
        public string ColorKey { get; init; } = "ink";
        public float Width { get; init; } = 3.5f;
        public float? CustomOpacity { get; init; }
        public TapePattern TapePattern { get; init; } = TapePattern.Streifen;
        public string? AttachedToId { get; set; }
        public bool IsStraight { get; set; }

        public bool IsHighlighter => Tool == NoteCardToolKind.Highlighter;
        public bool IsTape => Tool == NoteCardToolKind.Tape;
    }

    private sealed class PinchState
    {
        public required float InitialDistance { get; init; }
        public required float InitialZoom { get; init; }
        public required Vector2 AnchorInk { get; init; }
    }

    // UI guard initialized true BEFORE InitializeComponent()
    private bool _updatingUi = true;
    private bool _darkMode;
    private bool _isOpen;
    private bool _isGlance;
    private bool _isPaletteOpen;

    // Document & working state
    private StrokeItem? _noteItem;
    private NoteCardData _workingNote = new();
    private Rect _anchorScreenRect;
    private DocumentState? _doc;
    private ImageStore? _imageStore;

    // Active writing tool inside NoteCard
    private NoteCardToolKind _ncTool = NoteCardToolKind.Pen;

    // Writing surface zoom/pan state (100%..800% over auto-fit _ncInkScale)
    private float _ncInkScale = 1f;
    private float _ncZoom = 1f;
    private float _ncPanX;
    private float _ncPanY;

    // Single opaque CanvasSwapChainPanel + _sceneCache rendering state
    private CanvasDevice? _device;
    private CanvasSwapChain? _swapChain;
    private CanvasRenderTarget? _sceneCache;
    private bool _sceneCacheDirty = true;
    private bool _swapChainLoaded;
    private float _surfaceW;
    private float _surfaceH;
    private float _dpiScale = 1f;

    private BackgroundRenderer _bgRenderer = new();
    private TapeEngine _tapeEngine = new();

    // Pointer, pen, palm rejection, straight-hold timer, pinch-zoom
    private ActiveStrokeSession? _activeDraw;
    private readonly Dictionary<uint, Vector2> _activeTouches = new();
    private PinchState? _pinch;
    private long _penActiveUntilMs;
    private bool _cardPalmTouch;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _holdTimer;

    // Image strip cache (imageId -> decoded ImageSource) & viewer state
    private readonly Dictionary<string, BitmapImage> _stripThumbCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ImageRecord> _localImageRecords = new(StringComparer.Ordinal);
    private int _viewerIndex = -1;
    private int _imageLoadGeneration;

    /// <summary>
    /// Raised when the note card is closed or deleted.
    /// Second argument is <c>true</c> if the note was deleted or saved completely empty.
    /// </summary>
    public event Action<StrokeItem, bool>? NoteSaved;

    /// <summary>
    /// Raised whenever a new image is pasted, picked, or dropped into the note card so the host
    /// can persist it to <c>LocalLibraryStore</c>.
    /// </summary>
    public event Action<ImageRecord>? ImageAdded;

    /// <summary>
    /// Raised when the user modifies shared tool color, width preset, or tape pattern inside the NoteCard picker.
    /// </summary>
    public event Action? ToolSettingsChanged;

    /// <summary>True while a note card is open.</summary>
    public bool IsOpen => _isOpen;

    /// <summary>Currently open note mark item (if any).</summary>
    public StrokeItem? ActiveNoteItem => _isOpen ? _noteItem : null;

    /// <summary>Owner Win32 HWND used to initialize <see cref="FileOpenPicker"/>.</summary>
    public nint WindowHandle { get; set; }

    /// <summary>Top toolbar clearance in DIPs for compact card placement.</summary>
    public double TopSafeInset { get; set; } = 66.0;

    public NoteCardOverlay()
    {
        _updatingUi = true;
        InitializeComponent();
        SetupHoldTimer();
        ApplyThemeInternal(false);
        UpdateToolButtonVisual();
        UpdateGrowButtonVisual();
        Unloaded += NoteCardOverlay_Unloaded;
        _updatingUi = false;
    }

    // =========================================================================
    // Public API
    // =========================================================================

    /// <summary>
    /// Opens the Note Card anchored near <paramref name="anchorScreenRect"/> for <paramref name="noteItem"/>.
    /// </summary>
    public void Open(StrokeItem noteItem, Rect anchorScreenRect, DocumentState doc, ImageStore? imageStore)
    {
        ArgumentNullException.ThrowIfNull(noteItem);
        ArgumentNullException.ThrowIfNull(doc);

        if (_isOpen)
            Close();

        _noteItem = noteItem;
        _workingNote = (noteItem.Note ?? new NoteCardData()).Clone();
        _anchorScreenRect = anchorScreenRect;
        _doc = doc;
        _imageStore = imageStore;
        _darkMode = doc.DarkMode;
        _isOpen = true;
        _isGlance = false;
        _isPaletteOpen = false;
        _viewerIndex = -1;
        _activeDraw = null;
        _activeTouches.Clear();
        _pinch = null;
        _holdTimer?.Stop();

        ResetInkView();

        _updatingUi = true;
        try
        {
            ApplyThemeInternal(_darkMode);
            NoteTextBox.Text = _workingNote.Text;
            NcPalettePanel.Visibility = Visibility.Collapsed;
            ImageViewerOverlay.Visibility = Visibility.Collapsed;
            Backdrop.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
            Backdrop.Opacity = 1.0;

            ApplyCompactOrGlanceLayout(animate: false);
            UpdateToolButtonVisual();
            UpdateGrowButtonVisual();
            UpdateInkHintVisibility();
            RootOverlay.Visibility = Visibility.Visible;
        }
        finally
        {
            _updatingUi = false;
        }

        _sceneCacheDirty = true;
        RefreshImageStrip();

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isOpen) return;
            PlaceCompactCard();
            EnsureSwapChainAndPresent();
        });
    }

    /// <summary>
    /// Copies the live card text, image ID list, and ink strokes back into the bound <see cref="StrokeItem.Note"/>.
    /// </summary>
    public void SyncToModel()
    {
        if (_noteItem == null) return;

        _workingNote.Text = (NoteTextBox.Text ?? string.Empty).Trim();
        _noteItem.Note = _workingNote.Clone();
    }

    /// <summary>
    /// Syncs edits to the model, hides the overlay, and raises <see cref="NoteSaved"/>.
    /// </summary>
    public void Close()
    {
        if (!_isOpen || _noteItem == null)
            return;

        SyncToModel();
        StrokeItem savedItem = _noteItem;
        bool isEmpty = savedItem.Note == null || savedItem.Note.IsEmpty;

        HideInternal();
        NoteSaved?.Invoke(savedItem, isEmpty);
    }

    /// <summary>
    /// Updates anchor screen rect (e.g., if host viewport resizes while card is open).
    /// </summary>
    public void UpdateAnchor(Rect anchorScreenRect)
    {
        _anchorScreenRect = anchorScreenRect;
        if (_isOpen && !_isGlance)
            PlaceCompactCard();
    }

    /// <summary>
    /// Applies Light or Dark theme tokens and immediately redraws the writing surface.
    /// </summary>
    public void ApplyTheme(bool darkMode)
    {
        _darkMode = darkMode;
        _updatingUi = true;
        try
        {
            ApplyThemeInternal(darkMode);
            UpdateToolButtonVisual();
            if (_isPaletteOpen)
                BuildPaletteContent();
        }
        finally
        {
            _updatingUi = false;
        }

        if (_isOpen)
        {
            _sceneCacheDirty = true;
            PresentFrame();
        }
    }

    /// <summary>
    /// Pastes image(s) or text from the system clipboard into this open note card.
    /// </summary>
    public async Task HandlePasteAsync()
    {
        if (!_isOpen) return;

        try
        {
            DataPackageView content = Clipboard.GetContent();

            if (content.Contains(StandardDataFormats.StorageItems))
            {
                IReadOnlyList<IStorageItem> items = await content.GetStorageItemsAsync();
                var files = new List<StorageFile>();
                foreach (IStorageItem item in items)
                {
                    if (item is StorageFile sf && IsSupportedImageFile(sf.Name))
                        files.Add(sf);
                }

                if (files.Count > 0)
                {
                    await ImportStorageFilesAsync(files);
                    return;
                }
            }

            if (content.Contains(StandardDataFormats.Bitmap))
            {
                RandomAccessStreamReference bmpRef = await content.GetBitmapAsync();
                using IRandomAccessStreamWithContentType stream = await bmpRef.OpenReadAsync();
                byte[] bytes = await ReadStreamBytesAsync(stream);
                if (bytes.Length > 0)
                {
                    string mime = string.IsNullOrWhiteSpace(stream.ContentType) ? "image/png" : stream.ContentType;
                    await ImportImageBytesAsync(bytes, mime);
                    return;
                }
            }

            if (content.Contains(StandardDataFormats.Text))
            {
                string text = await content.GetTextAsync();
                if (!string.IsNullOrEmpty(text))
                {
                    InsertTextAtCaret(text);
                }
            }
        }
        catch
        {
            // Clipboard unavailable or locked by another process
        }
    }

    private void HideInternal()
    {
        _isOpen = false;
        _isGlance = false;
        _isPaletteOpen = false;
        _viewerIndex = -1;
        _activeDraw = null;
        _activeTouches.Clear();
        _pinch = null;
        _holdTimer?.Stop();
        _imageLoadGeneration++;
        _noteItem = null;

        _updatingUi = true;
        try
        {
            HoverDot.Visibility = Visibility.Collapsed;
            NcPalettePanel.Visibility = Visibility.Collapsed;
            ImageViewerOverlay.Visibility = Visibility.Collapsed;
            ViewerImage.Source = null;
            RootOverlay.Visibility = Visibility.Collapsed;
            ImageStripPanel.Children.Clear();
            _stripThumbCache.Clear();
        }
        finally
        {
            _updatingUi = false;
        }
    }

    // =========================================================================
    // Compact <-> Glance Fullscreen Mode (#ncGrow + #ncDim)
    // =========================================================================

    private void BtnNcGrow_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || !_isOpen || _cardPalmTouch) return;
        SetGlance(!_isGlance);
    }

    private void SetGlance(bool on)
    {
        if (!_isOpen || _isGlance == on) return;

        Rect r0 = GetCurrentCardRect();
        _isGlance = on;
        ResetInkView();
        _isPaletteOpen = false;
        NcPalettePanel.Visibility = Visibility.Collapsed;

        ApplyCompactOrGlanceLayout(animate: true, fromRect: r0);
        UpdateGrowButtonVisual();
        RefreshImageStrip();

        _sceneCacheDirty = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isOpen) return;
            EnsureSwapChainAndPresent();
        });
    }

    private Rect GetCurrentCardRect()
    {
        double x = Canvas.GetLeft(CardBorder);
        double y = Canvas.GetTop(CardBorder);
        if (double.IsNaN(x)) x = 0;
        if (double.IsNaN(y)) y = 0;
        double w = CardBorder.ActualWidth > 1 ? CardBorder.ActualWidth : 320;
        double h = CardBorder.ActualHeight > 1 ? CardBorder.ActualHeight : 300;
        return new Rect(x, y, w, h);
    }

    private void ApplyCompactOrGlanceLayout(bool animate, Rect? fromRect = null)
    {
        double hostW = RootOverlay.ActualWidth > 1 ? RootOverlay.ActualWidth : 1280;
        double hostH = RootOverlay.ActualHeight > 1 ? RootOverlay.ActualHeight : 800;
        bool hasImages = _workingNote.ImageIds.Count > 0;

        if (_isGlance)
        {
            // Glance 85% centered window with top row [images | text | 2x2 buttons] + full-width ink below
            double targetW = Math.Max(360, hostW * 0.85);
            double targetH = Math.Max(320, hostH * 0.85);
            double targetX = (hostW - targetW) * 0.5;
            double targetY = (hostH - targetH) * 0.5;

            CardBorder.Width = targetW;
            CardBorder.Height = targetH;
            CardBorder.MaxHeight = double.PositiveInfinity;
            CardBorder.Padding = new Thickness(14);
            CardBorder.CornerRadius = new CornerRadius(16);
            Canvas.SetLeft(CardBorder, targetX);
            Canvas.SetTop(CardBorder, targetY);

            // Configure 2-row x 3-column grid
            Row0.Height = GridLength.Auto;
            Row1.Height = new GridLength(1, GridUnitType.Star);
            Row2.Height = new GridLength(0);
            Row3.Height = new GridLength(0);

            Col0.Width = hasImages ? GridLength.Auto : new GridLength(0);
            Col1.Width = new GridLength(1, GridUnitType.Star);
            Col2.Width = GridLength.Auto;

            CardLayoutGrid.RowSpacing = 12;
            CardLayoutGrid.ColumnSpacing = hasImages ? 12 : 8;

            Grid.SetRow(ImageStripScroll, 0);
            Grid.SetColumn(ImageStripScroll, 0);
            Grid.SetColumnSpan(ImageStripScroll, 1);
            ImageStripScroll.MaxWidth = Math.Min(440, hostW * 0.34);

            Grid.SetRow(NoteTextBox, 0);
            Grid.SetColumn(NoteTextBox, 1);
            Grid.SetColumnSpan(NoteTextBox, 1);
            NoteTextBox.MinHeight = 76;
            NoteTextBox.MaxHeight = 148;
            NoteTextBox.VerticalAlignment = VerticalAlignment.Stretch;

            Grid.SetRow(ActionButtonsGrid, 0);
            Grid.SetColumn(ActionButtonsGrid, 2);
            Grid.SetColumnSpan(ActionButtonsGrid, 1);
            ActionButtonsGrid.VerticalAlignment = VerticalAlignment.Top;

            // 2x2 action buttons in Glance mode
            BtnCol0.Width = GridLength.Auto;
            BtnCol1.Width = GridLength.Auto;
            BtnCol2.Width = new GridLength(0);
            BtnCol3.Width = new GridLength(0);
            BtnRow1.Height = GridLength.Auto;

            Grid.SetRow(BtnNcPaste, 0); Grid.SetColumn(BtnNcPaste, 0);
            Grid.SetRow(BtnNcFile, 0); Grid.SetColumn(BtnNcFile, 1);
            Grid.SetRow(BtnNcClear, 1); Grid.SetColumn(BtnNcClear, 0);
            Grid.SetRow(BtnNcDel, 1); Grid.SetColumn(BtnNcDel, 1);
            BtnNcPaste.Padding = new Thickness(12, 8, 12, 8);
            BtnNcFile.Padding = new Thickness(12, 8, 12, 8);
            BtnNcClear.Padding = new Thickness(12, 8, 12, 8);
            BtnNcDel.Padding = new Thickness(12, 8, 12, 8);

            // Full-width writing surface spanning all 3 columns
            Grid.SetRow(InkSurfaceBorder, 1);
            Grid.SetColumn(InkSurfaceBorder, 0);
            Grid.SetColumnSpan(InkSurfaceBorder, 3);
            InkSurfaceBorder.Height = double.NaN;
            InkSurfaceBorder.MinHeight = 160;
            InkSurfaceBorder.VerticalAlignment = VerticalAlignment.Stretch;

            // Translucent dark backdrop (#ncDim) — solid translucent SolidColorBrush, NO AcrylicBrush
            Backdrop.Background = new SolidColorBrush(Color.FromArgb(90, 0, 0, 0));
            if (animate && AnimationsEnabled())
            {
                AnimateOpacity(Backdrop, 0.0, 1.0, 200);
                if (fromRect.HasValue)
                    AnimateCardTransition(fromRect.Value, new Rect(targetX, targetY, targetW, targetH));
            }
            else
            {
                Backdrop.Opacity = 1.0;
                ResetCardTransform();
            }
        }
        else
        {
            // Compact anchored card (320 DIP wide, 4 stacked rows)
            double compactW = Math.Min(320, Math.Max(240, hostW - 16));
            CardBorder.Width = compactW;
            CardBorder.Height = double.NaN;
            CardBorder.MaxHeight = Math.Max(180, hostH - TopSafeInset - 8);
            CardBorder.Padding = new Thickness(12, 10, 12, 12);
            CardBorder.CornerRadius = new CornerRadius(14);

            Row0.Height = GridLength.Auto;
            Row1.Height = GridLength.Auto;
            Row2.Height = GridLength.Auto;
            Row3.Height = GridLength.Auto;

            Col0.Width = new GridLength(1, GridUnitType.Star);
            Col1.Width = new GridLength(0);
            Col2.Width = new GridLength(0);

            CardLayoutGrid.RowSpacing = 8;
            CardLayoutGrid.ColumnSpacing = 0;

            Grid.SetRow(ImageStripScroll, 0);
            Grid.SetColumn(ImageStripScroll, 0);
            Grid.SetColumnSpan(ImageStripScroll, 1);
            ImageStripScroll.MaxWidth = double.PositiveInfinity;

            Grid.SetRow(NoteTextBox, 1);
            Grid.SetColumn(NoteTextBox, 0);
            Grid.SetColumnSpan(NoteTextBox, 1);
            NoteTextBox.MinHeight = 58;
            NoteTextBox.MaxHeight = 180;
            NoteTextBox.VerticalAlignment = VerticalAlignment.Top;

            Grid.SetRow(InkSurfaceBorder, 2);
            Grid.SetColumn(InkSurfaceBorder, 0);
            Grid.SetColumnSpan(InkSurfaceBorder, 1);
            InkSurfaceBorder.Height = 140;
            InkSurfaceBorder.MinHeight = 140;

            Grid.SetRow(ActionButtonsGrid, 3);
            Grid.SetColumn(ActionButtonsGrid, 0);
            Grid.SetColumnSpan(ActionButtonsGrid, 1);
            ActionButtonsGrid.VerticalAlignment = VerticalAlignment.Top;

            // Single horizontal action row
            BtnCol0.Width = new GridLength(1, GridUnitType.Star);
            BtnCol1.Width = new GridLength(1, GridUnitType.Star);
            BtnCol2.Width = new GridLength(1, GridUnitType.Star);
            BtnCol3.Width = new GridLength(44);
            BtnRow1.Height = new GridLength(0);

            Grid.SetRow(BtnNcPaste, 0); Grid.SetColumn(BtnNcPaste, 0);
            Grid.SetRow(BtnNcFile, 0); Grid.SetColumn(BtnNcFile, 1);
            Grid.SetRow(BtnNcClear, 0); Grid.SetColumn(BtnNcClear, 2);
            Grid.SetRow(BtnNcDel, 0); Grid.SetColumn(BtnNcDel, 3);
            BtnNcPaste.Padding = new Thickness(6, 8, 6, 8);
            BtnNcFile.Padding = new Thickness(6, 8, 6, 8);
            BtnNcClear.Padding = new Thickness(6, 8, 6, 8);
            BtnNcDel.Padding = new Thickness(6, 8, 6, 8);

            Backdrop.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
            Backdrop.Opacity = 1.0;

            PlaceCompactCard();

            if (animate && fromRect.HasValue && AnimationsEnabled())
            {
                Rect r1 = GetCurrentCardRect();
                AnimateCardTransition(fromRect.Value, r1);
            }
            else
            {
                ResetCardTransform();
            }
        }
    }

    private void PlaceCompactCard()
    {
        if (!_isOpen || _isGlance) return;

        double hostW = RootOverlay.ActualWidth > 1 ? RootOverlay.ActualWidth : 1280;
        double hostH = RootOverlay.ActualHeight > 1 ? RootOverlay.ActualHeight : 800;
        double top = TopSafeInset;

        CardBorder.MaxHeight = Math.Max(180, hostH - top - 8);
        CardBorder.Measure(new Size(CardBorder.Width > 1 ? CardBorder.Width : 320, CardBorder.MaxHeight));

        double w = CardBorder.ActualWidth > 1 ? CardBorder.ActualWidth : Math.Max(240, CardBorder.DesiredSize.Width);
        double h = CardBorder.ActualHeight > 1 ? CardBorder.ActualHeight : Math.Max(220, CardBorder.DesiredSize.Height);

        double y = _anchorScreenRect.Bottom + 12.0;
        if (y + h > hostH - 8.0)
            y = _anchorScreenRect.Top - 12.0 - h;
        if (y < top)
            y = Math.Clamp(hostH - h - 8.0, top, Math.Max(top, hostH - 8.0));

        double x = Math.Clamp(_anchorScreenRect.Left, 8.0, Math.Max(8.0, hostW - w - 8.0));
        Canvas.SetLeft(CardBorder, x);
        Canvas.SetTop(CardBorder, Math.Max(top, y));
    }

    private void UpdateGrowButtonVisual()
    {
        string tip = _isGlance ? "Schreibfläche verkleinern" : "Schreibfläche vergrößern";
        ToolTipService.SetToolTip(BtnNcGrow, tip);
        NcGrowIconPath.Data = CreateGrowOrShrinkGeometry(_isGlance);
    }

    private void AnimateCardTransition(Rect fromRect, Rect toRect)
    {
        if (toRect.Width < 1 || toRect.Height < 1)
        {
            ResetCardTransform();
            return;
        }

        double dx = fromRect.X - toRect.X;
        double dy = fromRect.Y - toRect.Y;
        double sx = Math.Clamp(fromRect.Width / toRect.Width, 0.2, 5.0);
        double sy = Math.Clamp(fromRect.Height / toRect.Height, 0.2, 5.0);

        CardTransform.TranslateX = dx;
        CardTransform.TranslateY = dy;
        CardTransform.ScaleX = sx;
        CardTransform.ScaleY = sy;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = new Duration(TimeSpan.FromMilliseconds(220));
        var sb = new Storyboard();

        void AddAnim(string prop, double from, double to)
        {
            var anim = new DoubleAnimation { From = from, To = to, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(anim, CardTransform);
            Storyboard.SetTargetProperty(anim, prop);
            sb.Children.Add(anim);
        }

        AddAnim("TranslateX", dx, 0);
        AddAnim("TranslateY", dy, 0);
        AddAnim("ScaleX", sx, 1);
        AddAnim("ScaleY", sy, 1);
        sb.Begin();
    }

    private void ResetCardTransform()
    {
        CardTransform.TranslateX = 0;
        CardTransform.TranslateY = 0;
        CardTransform.ScaleX = 1;
        CardTransform.ScaleY = 1;
    }

    private static void AnimateOpacity(UIElement target, double from, double to, int ms)
    {
        var sb = new Storyboard();
        var anim = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, "Opacity");
        sb.Children.Add(anim);
        sb.Begin();
    }

    private static bool AnimationsEnabled()
    {
        try
        {
            return new UISettings().AnimationsEnabled;
        }
        catch
        {
            return true;
        }
    }

    // =========================================================================
    // Multi-Image Strip & Centered Viewer (Clipboard / File Picker / Drag & Drop)
    // =========================================================================

    private void RefreshImageStrip()
    {
        ImageStripPanel.Children.Clear();
        int count = _workingNote.ImageIds.Count;
        bool hasImages = count > 0;
        ImageStripScroll.Visibility = hasImages ? Visibility.Visible : Visibility.Collapsed;

        if (_isGlance)
        {
            Col0.Width = hasImages ? GridLength.Auto : new GridLength(0);
            CardLayoutGrid.ColumnSpacing = hasImages ? 12 : 8;
        }

        if (!hasImages)
        {
            if (!_isGlance) PlaceCompactCard();
            return;
        }

        int gen = ++_imageLoadGeneration;
        bool many = count > 1;
        double thumbH = _isGlance ? (many ? 96 : 120) : (many ? 108 : 168);
        double maxW = _isGlance ? (many ? 180 : 240) : (many ? 180 : 292);

        for (int i = 0; i < count; i++)
        {
            string imgId = _workingNote.ImageIds[i];
            int capturedIndex = i;

            var img = new Image
            {
                Height = thumbH,
                MaxWidth = maxW,
                Stretch = many ? Stretch.UniformToFill : Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            if (_stripThumbCache.TryGetValue(imgId, out BitmapImage? cached))
            {
                img.Source = cached;
            }
            else
            {
                _ = LoadStripThumbnailAsync(imgId, img, gen);
            }

            var frame = new Border
            {
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(FieldBgColor(_darkMode)),
                BorderBrush = new SolidColorBrush(BorderColor(_darkMode)),
                BorderThickness = new Thickness(1),
                MaxWidth = maxW,
                MaxHeight = thumbH,
                Child = img
            };

            var imgClickHost = new Grid();
            imgClickHost.Children.Add(frame);
            ToolTipService.SetToolTip(imgClickHost, "Antippen: groß ansehen");
            imgClickHost.Tapped += (_, args) =>
            {
                if (_cardPalmTouch) return;
                args.Handled = true;
                OpenImageViewer(capturedIndex);
            };

            // Per-image ✕ delete button
            var delBtn = new Button
            {
                Width = 26,
                Height = 26,
                MinWidth = 26,
                MinHeight = 26,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(13),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 4, 4, 0),
                Background = new SolidColorBrush(Color.FromArgb(148, 0, 0, 0)),
                BorderThickness = new Thickness(0),
                Content = CreateSmallCrossPath(Color.FromArgb(255, 255, 255, 255))
            };
            ToolTipService.SetToolTip(delBtn, "Bild entfernen");
            string capturedId = imgId;
            delBtn.Click += (_, _) =>
            {
                if (_cardPalmTouch) return;
                RemoveImageById(capturedId);
            };

            var card = new Grid();
            card.Children.Add(imgClickHost);
            card.Children.Add(delBtn);
            ImageStripPanel.Children.Add(card);
        }

        if (!_isGlance)
            DispatcherQueue.TryEnqueue(PlaceCompactCard);
    }

    private async Task LoadStripThumbnailAsync(string imgId, Image targetImage, int generation)
    {
        byte[]? bytes = await ResolveImageBytesAsync(imgId, preferLowRes: true);
        if (bytes == null || bytes.Length == 0 || !_isOpen || generation != _imageLoadGeneration)
            return;

        BitmapImage? bmp = await DecodeBitmapImageAsync(bytes);
        if (bmp == null || !_isOpen || generation != _imageLoadGeneration)
            return;

        _stripThumbCache[imgId] = bmp;
        targetImage.Source = bmp;
    }

    private void RemoveImageById(string imageId)
    {
        _workingNote.ImageIds.Remove(imageId);
        _stripThumbCache.Remove(imageId);
        RefreshImageStrip();
    }

    private void OpenImageViewer(int index)
    {
        if (!_isOpen || _workingNote.ImageIds.Count == 0) return;

        _viewerIndex = Math.Clamp(index, 0, _workingNote.ImageIds.Count - 1);
        ImageViewerOverlay.Visibility = Visibility.Visible;
        _ = RefreshViewerImageAsync();
    }

    private void CloseImageViewer()
    {
        _viewerIndex = -1;
        ImageViewerOverlay.Visibility = Visibility.Collapsed;
        ViewerImage.Source = null;
    }

    private async Task RefreshViewerImageAsync()
    {
        int count = _workingNote.ImageIds.Count;
        if (_viewerIndex < 0 || _viewerIndex >= count)
        {
            CloseImageViewer();
            return;
        }

        bool multi = count > 1;
        ViewerCounterBadge.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        BtnViewerPrev.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        BtnViewerNext.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        TxtViewerCounter.Text = $"{_viewerIndex + 1} / {count}";

        string imgId = _workingNote.ImageIds[_viewerIndex];
        int requestedIdx = _viewerIndex;

        // Show cached low-res immediately if present while loading full-res
        if (_stripThumbCache.TryGetValue(imgId, out BitmapImage? preview))
            ViewerImage.Source = preview;

        byte[]? fullBytes = await ResolveImageBytesAsync(imgId, preferLowRes: false);
        if (fullBytes == null || fullBytes.Length == 0 || _viewerIndex != requestedIdx || !_isOpen)
            return;

        BitmapImage? fullBmp = await DecodeBitmapImageAsync(fullBytes);
        if (fullBmp != null && _viewerIndex == requestedIdx && _isOpen)
            ViewerImage.Source = fullBmp;
    }

    private void StepViewer(int delta)
    {
        int count = _workingNote.ImageIds.Count;
        if (count <= 1 || _viewerIndex < 0) return;
        _viewerIndex = (_viewerIndex + delta + count) % count;
        _ = RefreshViewerImageAsync();
    }

    private void BtnViewerPrev_Click(object sender, RoutedEventArgs e) => StepViewer(-1);
    private void BtnViewerNext_Click(object sender, RoutedEventArgs e) => StepViewer(+1);
    private void BtnViewerClose_Click(object sender, RoutedEventArgs e) => CloseImageViewer();

    private void BtnViewerDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_viewerIndex < 0 || _viewerIndex >= _workingNote.ImageIds.Count) return;
        string imgId = _workingNote.ImageIds[_viewerIndex];
        _workingNote.ImageIds.RemoveAt(_viewerIndex);
        _stripThumbCache.Remove(imgId);
        RefreshImageStrip();

        if (_workingNote.ImageIds.Count == 0)
        {
            CloseImageViewer();
        }
        else
        {
            _viewerIndex = Math.Clamp(_viewerIndex, 0, _workingNote.ImageIds.Count - 1);
            _ = RefreshViewerImageAsync();
        }
    }

    private void ImageViewerOverlay_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, ImageViewerOverlay))
        {
            e.Handled = true;
            CloseImageViewer();
        }
    }

    private void ViewerImage_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        CloseImageViewer();
    }

    private void ImageViewerOverlay_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
    {
        double tx = e.Cumulative.Translation.X;
        if (Math.Abs(tx) >= 48)
        {
            StepViewer(tx < 0 ? +1 : -1);
        }
    }

    private void ImageStripScroll_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (ImageStripScroll.ScrollableWidth < 1) return;
        int delta = e.GetCurrentPoint(ImageStripScroll).Properties.MouseWheelDelta;
        double next = Math.Clamp(ImageStripScroll.HorizontalOffset - delta * 0.6, 0, ImageStripScroll.ScrollableWidth);
        if (Math.Abs(next - ImageStripScroll.HorizontalOffset) > 0.5)
        {
            ImageStripScroll.ChangeView(next, null, null, disableAnimation: true);
            e.Handled = true;
        }
    }

    private async Task<byte[]?> ResolveImageBytesAsync(string imgId, bool preferLowRes)
    {
        ImageRecord? rec = null;
        if (_localImageRecords.TryGetValue(imgId, out ImageRecord? local))
            rec = local;
        else if (_imageStore != null)
            rec = await _imageStore.GetOrLoadRecordAsync(imgId);

        if (rec == null) return null;

        if (preferLowRes && rec.LowResBytes is { Length: > 0 })
            return rec.LowResBytes;
        if (rec.FullBytes is { Length: > 0 })
            return rec.FullBytes;
        if (!string.IsNullOrEmpty(rec.LocalFilePath) && File.Exists(rec.LocalFilePath))
        {
            try { return await File.ReadAllBytesAsync(rec.LocalFilePath); }
            catch { /* Ignore transient I/O errors */ }
        }
        return rec.LowResBytes;
    }

    private static async Task<BitmapImage?> DecodeBitmapImageAsync(byte[] bytes)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(stream);
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private async Task ImportStorageFilesAsync(IReadOnlyList<StorageFile> files)
    {
        foreach (StorageFile file in files)
        {
            if (!_isOpen) break;
            if (!IsSupportedImageFile(file.Name)) continue;

            try
            {
                using IRandomAccessStreamWithContentType stream = await file.OpenReadAsync();
                byte[] bytes = await ReadStreamBytesAsync(stream);
                if (bytes.Length == 0) continue;

                string mime = GuessMimeType(file.Name, stream.ContentType);
                await ImportImageBytesAsync(bytes, mime);
            }
            catch
            {
                // Skip unreadable image file
            }
        }
    }

    private async Task ImportImageBytesAsync(byte[] fullBytes, string mimeType)
    {
        if (!_isOpen || fullBytes.Length == 0) return;

        byte[]? lowBytes = null;
        int pixelW = 0;
        int pixelH = 0;

        try
        {
            CanvasDevice device = _device ?? CanvasDevice.GetSharedDevice();
            var preview = await ImageStore.CreateLowResPreviewAsync(fullBytes, device);
            lowBytes = preview.LowBytes;
            pixelW = preview.PixelWidth;
            pixelH = preview.PixelHeight;
        }
        catch
        {
            // Keep full bytes even if preview downscale fails
        }

        var rec = new ImageRecord
        {
            Id = IdGenerator.NewId(),
            PageId = _doc?.CurrentPage?.Id ?? string.Empty,
            MimeType = string.IsNullOrWhiteSpace(mimeType) ? "image/png" : mimeType,
            PixelWidth = pixelW,
            PixelHeight = pixelH,
            FullBytes = fullBytes,
            LowResBytes = lowBytes
        };

        _localImageRecords[rec.Id] = rec;
        _imageStore?.RegisterRecord(rec);
        ImageAdded?.Invoke(rec);

        if (_isOpen)
        {
            _workingNote.ImageIds.Add(rec.Id);
            RefreshImageStrip();
        }
    }

    private static async Task<byte[]> ReadStreamBytesAsync(IRandomAccessStream stream)
    {
        stream.Seek(0);
        uint size = (uint)Math.Min(stream.Size, 128UL * 1024 * 1024);
        if (size == 0) return Array.Empty<byte>();
        var buffer = new Windows.Storage.Streams.Buffer(size);
        IBuffer read = await stream.ReadAsync(buffer, size, InputStreamOptions.None);
        return read.ToArray();
    }

    private static bool IsSupportedImageFile(string fileName)
        => ImageExtensions.Contains(System.IO.Path.GetExtension(fileName));

    private static string GuessMimeType(string fileName, string? streamType)
    {
        if (!string.IsNullOrWhiteSpace(streamType) && streamType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            return streamType;
        return System.IO.Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            _ => "image/png"
        };
    }

    // =========================================================================
    // Action Row Buttons, TextBox Paste & Drag-Drop
    // =========================================================================

    private async void BtnNcPaste_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || !_isOpen || _cardPalmTouch) return;
        await HandlePasteAsync();
    }

    private async void BtnNcFile_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || !_isOpen || _cardPalmTouch) return;

        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.Thumbnail,
                SuggestedStartLocation = PickerLocationId.PicturesLibrary
            };
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".webp");
            picker.FileTypeFilter.Add(".bmp");
            picker.FileTypeFilter.Add(".gif");

            nint hwnd = WindowHandle != 0 ? WindowHandle : Process.GetCurrentProcess().MainWindowHandle;
            if (hwnd != 0)
                InitializeWithWindow.Initialize(picker, hwnd);

            IReadOnlyList<StorageFile> files = await picker.PickMultipleFilesAsync();
            if (files is { Count: > 0 })
                await ImportStorageFilesAsync(files);
        }
        catch
        {
            // Picker cancelled or unavailable
        }
    }

    private void BtnNcClear_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || !_isOpen || _cardPalmTouch) return;
        _workingNote.InkStrokes.Clear();
        _sceneCacheDirty = true;
        UpdateInkHintVisibility();
        PresentFrame();
    }

    private void BtnNcDel_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || !_isOpen || _cardPalmTouch || _noteItem == null) return;
        StrokeItem deletedItem = _noteItem;
        HideInternal();
        NoteSaved?.Invoke(deletedItem, true);
    }

    private void NoteTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingUi || !_isOpen) return;
        _workingNote.Text = NoteTextBox.Text ?? string.Empty;
        if (!_isGlance)
            DispatcherQueue.TryEnqueue(PlaceCompactCard);
    }

    private async void NoteTextBox_Paste(object sender, TextControlPasteEventArgs e)
    {
        // If clipboard contains an image while TextBox has focus, add image to strip instead of doing nothing
        try
        {
            DataPackageView content = Clipboard.GetContent();
            if (content.Contains(StandardDataFormats.Bitmap) || content.Contains(StandardDataFormats.StorageItems))
            {
                e.Handled = true;
                await HandlePasteAsync();
            }
        }
        catch
        {
            // Let default TextBox text paste proceed
        }
    }

    private void InsertTextAtCaret(string text)
    {
        string current = NoteTextBox.Text ?? string.Empty;
        int start = Math.Clamp(NoteTextBox.SelectionStart, 0, current.Length);
        int length = Math.Clamp(NoteTextBox.SelectionLength, 0, current.Length - start);
        string updated = current[..start] + text + current[(start + length)..];
        NoteTextBox.Text = updated;
        NoteTextBox.SelectionStart = start + text.Length;
        NoteTextBox.SelectionLength = 0;
        _workingNote.Text = updated;
    }

    private void CardBorder_DragOver(object sender, DragEventArgs e)
    {
        if (!_isOpen) return;
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.Handled = true;
        }
    }

    private async void CardBorder_Drop(object sender, DragEventArgs e)
    {
        if (!_isOpen) return;
        e.Handled = true;

        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;

        try
        {
            IReadOnlyList<IStorageItem> items = await e.DataView.GetStorageItemsAsync();
            var files = new List<StorageFile>();
            foreach (IStorageItem item in items)
            {
                if (item is StorageFile sf && IsSupportedImageFile(sf.Name))
                    files.Add(sf);
            }
            if (files.Count > 0)
                await ImportStorageFilesAsync(files);
        }
        catch
        {
            // Ignore drop read failures
        }
    }

    private void CardBorder_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _cardPalmTouch = e.Pointer.PointerDeviceType == PointerDeviceType.Touch
            && Environment.TickCount64 < _penActiveUntilMs;
    }

    private void Backdrop_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_isOpen) return;
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch && Environment.TickCount64 < _penActiveUntilMs)
            return;

        e.Handled = true;
        Close();
    }

    private async void RootOverlay_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_isOpen) return;

        if (ImageViewerOverlay.Visibility == Visibility.Visible)
        {
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                CloseImageViewer();
                return;
            }
            if (e.Key == VirtualKey.Left)
            {
                e.Handled = true;
                StepViewer(-1);
                return;
            }
            if (e.Key == VirtualKey.Right)
            {
                e.Handled = true;
                StepViewer(+1);
                return;
            }
        }

        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            if (_isPaletteOpen)
            {
                _isPaletteOpen = false;
                NcPalettePanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                Close();
            }
            return;
        }

        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(CoreVirtualKeyStates.Down);
        if (ctrl && e.Key == VirtualKey.V && XamlRoot != null && !ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), NoteTextBox))
        {
            e.Handled = true;
            await HandlePasteAsync();
        }
    }

    private void RootOverlay_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isOpen) return;
        if (_isGlance)
            ApplyCompactOrGlanceLayout(animate: false);
        else
            PlaceCompactCard();
    }

    // =========================================================================
    // Inline Tool / Color / Width / Tape-Pattern Picker (#ncTools & #ncPal)
    // =========================================================================

    private void BtnNcTools_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || !_isOpen || _cardPalmTouch) return;
        _isPaletteOpen = !_isPaletteOpen;
        if (_isPaletteOpen)
        {
            BuildPaletteContent();
            NcPalettePanel.Visibility = Visibility.Visible;
        }
        else
        {
            NcPalettePanel.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateToolButtonVisual()
    {
        string name = _ncTool switch
        {
            NoteCardToolKind.Highlighter => "Textmarker",
            NoteCardToolKind.Tape => "Tape",
            NoteCardToolKind.Eraser => "Radierer",
            _ => "Stift"
        };
        ToolTipService.SetToolTip(BtnNcTools, $"{name}: Werkzeug, Farbe und Dicke");
        NcToolIconPath.Data = CreateToolIconGeometry(_ncTool);

        if (_ncTool == NoteCardToolKind.Eraser)
        {
            NcToolColorDot.Visibility = Visibility.Collapsed;
        }
        else
        {
            NcToolColorDot.Visibility = Visibility.Visible;
            string colKey = GetActiveToolColorKey(_ncTool);
            NcToolColorDot.Background = new SolidColorBrush(AppPalette.ResolveColor(colKey, _darkMode));
            NcToolColorDot.BorderBrush = new SolidColorBrush(PanelColor(_darkMode));
        }
    }

    private void BuildPaletteContent()
    {
        NcPaletteContent.Children.Clear();
        AppSettings settings = _doc?.Settings ?? new AppSettings();
        int btnSize = _isGlance ? 28 : 24;

        // 1. Tools column (2x2)
        var toolsGrid = new Grid { RowSpacing = 3, ColumnSpacing = 3 };
        toolsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        toolsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        (NoteCardToolKind Kind, string Title)[] tools =
        [
            (NoteCardToolKind.Pen, "Stift"),
            (NoteCardToolKind.Highlighter, "Textmarker"),
            (NoteCardToolKind.Tape, "Tape"),
            (NoteCardToolKind.Eraser, "Radierer")
        ];

        for (int i = 0; i < tools.Length; i++)
        {
            var (kind, title) = tools[i];
            bool active = _ncTool == kind;

            var iconPath = new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = CreateToolIconGeometry(kind),
                Stroke = new SolidColorBrush(active ? AccentColor(_darkMode) : TextColor(_darkMode)),
                StrokeThickness = 1.8,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
            var vb = new Viewbox { Width = 16, Height = 16, Child = new Canvas { Width = 24, Height = 24, Children = { iconPath } } };

            var b = new Button
            {
                Width = btnSize,
                Height = btnSize,
                MinWidth = btnSize,
                MinHeight = btnSize,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(active ? AccentSoftColor(_darkMode) : Color.FromArgb(0, 0, 0, 0)),
                BorderBrush = new SolidColorBrush(active ? AccentColor(_darkMode) : Color.FromArgb(0, 0, 0, 0)),
                BorderThickness = new Thickness(1.5),
                Content = vb
            };
            ToolTipService.SetToolTip(b, title);
            b.Click += (_, _) =>
            {
                _ncTool = kind;
                UpdateToolButtonVisual();
                BuildPaletteContent();
            };

            Grid.SetRow(b, i / 2);
            Grid.SetColumn(b, i % 2);
            toolsGrid.Children.Add(b);
        }

        NcPaletteContent.Children.Add(toolsGrid);

        if (_ncTool == NoteCardToolKind.Eraser)
            return;

        NcPaletteContent.Children.Add(CreatePaletteSeparator());

        // 2. Color swatches sharing AppSettings
        ToolKind toolKind = ToToolKind(_ncTool);
        string activeColor = settings.GetColorFor(toolKind);
        string[] palette = _ncTool == NoteCardToolKind.Tape ? AppPalette.TapePalette : AppPalette.Palette;
        var colorList = new List<string>(palette.Length + 1);
        if (!Array.Exists(palette, c => string.Equals(c, activeColor, StringComparison.OrdinalIgnoreCase)))
            colorList.Add(activeColor);
        colorList.AddRange(palette);

        var colorsGrid = new Grid { RowSpacing = 4, ColumnSpacing = 4 };
        int colorRows = 3;
        int colorCols = (colorList.Count + colorRows - 1) / colorRows;
        for (int r = 0; r < colorRows; r++) colorsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int c = 0; c < colorCols; c++) colorsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        for (int i = 0; i < colorList.Count; i++)
        {
            string cKey = colorList[i];
            bool selected = string.Equals(activeColor, cKey, StringComparison.OrdinalIgnoreCase);
            Color resolved = AppPalette.ResolveColor(cKey, _darkMode);

            var swBtn = new Button
            {
                Width = btnSize,
                Height = btnSize,
                MinWidth = btnSize,
                MinHeight = btnSize,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(btnSize * 0.5),
                Background = new SolidColorBrush(resolved),
                BorderBrush = new SolidColorBrush(PanelColor(_darkMode)),
                BorderThickness = new Thickness(2)
            };

            var ring = new Border
            {
                Width = btnSize + 2,
                Height = btnSize + 2,
                CornerRadius = new CornerRadius((btnSize + 2) * 0.5),
                BorderBrush = new SolidColorBrush(selected ? AccentColor(_darkMode) : BorderColor(_darkMode)),
                BorderThickness = new Thickness(selected ? 2 : 1),
                Child = swBtn
            };
            ToolTipService.SetToolTip(swBtn, string.Equals(cKey, "ink", StringComparison.Ordinal) ? "Schwarz / Weiß" : cKey);

            string captured = cKey;
            swBtn.Click += (_, _) =>
            {
                settings.SetColorFor(toolKind, captured);
                UpdateToolButtonVisual();
                ClosePalette();
                ToolSettingsChanged?.Invoke();
            };

            Grid.SetRow(ring, i % colorRows);
            Grid.SetColumn(ring, i / colorRows);
            colorsGrid.Children.Add(ring);
        }

        NcPaletteContent.Children.Add(colorsGrid);

        // 3. Tape patterns (when Tape active) rendered with Win2D TapeEngine.RenderTapeSwatch
        if (_ncTool == NoteCardToolKind.Tape)
        {
            NcPaletteContent.Children.Add(CreatePaletteSeparator());
            var patGrid = new Grid { RowSpacing = 3, ColumnSpacing = 3 };
            int patRows = 3;
            int patCols = (AppPalette.TapePatterns.Count + patRows - 1) / patRows;
            for (int r = 0; r < patRows; r++) patGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int c = 0; c < patCols; c++) patGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            for (int i = 0; i < AppPalette.TapePatterns.Count; i++)
            {
                TapePatternDescriptor desc = AppPalette.TapePatterns[i];
                bool selected = settings.TapePattern == desc.Pattern;
                WriteableBitmap? swatchBmp = RenderTapePatternSwatch(desc.Pattern, selected, settings.TapeColor);

                var patBtn = new Button
                {
                    Width = 30,
                    Height = 24,
                    MinWidth = 30,
                    MinHeight = 24,
                    Padding = new Thickness(0),
                    CornerRadius = new CornerRadius(6),
                    Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                    BorderThickness = new Thickness(0),
                    Content = swatchBmp != null
                        ? new Image { Source = swatchBmp, Width = 26, Height = 18, Stretch = Stretch.Uniform }
                        : new TextBlock { Text = desc.DisplayName[..1], FontSize = 11 }
                };
                ToolTipService.SetToolTip(patBtn, desc.DisplayName);

                TapePattern capturedPat = desc.Pattern;
                string? motifHex = desc.DefaultColorHex;
                patBtn.Click += (_, _) =>
                {
                    settings.TapePattern = capturedPat;
                    if (!string.IsNullOrEmpty(motifHex))
                        settings.TapeColor = motifHex;
                    UpdateToolButtonVisual();
                    ClosePalette();
                    ToolSettingsChanged?.Invoke();
                };

                Grid.SetRow(patBtn, i % patRows);
                Grid.SetColumn(patBtn, i / patRows);
                patGrid.Children.Add(patBtn);
            }

            NcPaletteContent.Children.Add(patGrid);
        }

        // 4. Width preset chips sharing AppSettings
        NcPaletteContent.Children.Add(CreatePaletteSeparator());
        float[] presets = settings.GetWidthPresetsFor(toolKind);
        int activeIdx = settings.GetSizeIndexFor(toolKind);

        var sizesGrid = new Grid { RowSpacing = 3, ColumnSpacing = 3 };
        int sizeRows = 3;
        int sizeCols = (presets.Length + sizeRows - 1) / sizeRows;
        for (int r = 0; r < sizeRows; r++) sizesGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int c = 0; c < sizeCols; c++) sizesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        for (int i = 0; i < presets.Length; i++)
        {
            float val = presets[i];
            bool selected = i == activeIdx;
            double dotPx = Math.Min(18.0, AppPalette.DotPreviewSizeDip(toolKind, val));

            var dot = new Ellipse
            {
                Width = dotPx,
                Height = dotPx,
                Fill = new SolidColorBrush(selected ? AccentColor(_darkMode) : TextColor(_darkMode))
            };

            var szBtn = new Button
            {
                Width = btnSize,
                Height = btnSize,
                MinWidth = btnSize,
                MinHeight = btnSize,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(selected ? AccentSoftColor(_darkMode) : Color.FromArgb(0, 0, 0, 0)),
                BorderBrush = new SolidColorBrush(selected ? AccentColor(_darkMode) : Color.FromArgb(0, 0, 0, 0)),
                BorderThickness = new Thickness(1.5),
                Content = dot
            };
            ToolTipService.SetToolTip(szBtn, "Dicke " + AppPalette.FormatWidthGerman(val));

            int capturedIdx = i;
            szBtn.Click += (_, _) =>
            {
                settings.SetSizeIndexFor(toolKind, capturedIdx);
                ClosePalette();
                ToolSettingsChanged?.Invoke();
            };

            Grid.SetRow(szBtn, i % sizeRows);
            Grid.SetColumn(szBtn, i / sizeRows);
            sizesGrid.Children.Add(szBtn);
        }

        NcPaletteContent.Children.Add(sizesGrid);
    }

    private Border CreatePaletteSeparator() => new()
    {
        Width = 1,
        Margin = new Thickness(2, 0, 2, 0),
        Background = new SolidColorBrush(BorderColor(_darkMode))
    };

    private void ClosePalette()
    {
        _isPaletteOpen = false;
        NcPalettePanel.Visibility = Visibility.Collapsed;
    }

    private WriteableBitmap? RenderTapePatternSwatch(TapePattern pattern, bool selected, string activeTapeColor)
    {
        try
        {
            CanvasDevice device = _device ?? CanvasDevice.GetSharedDevice();
            using CanvasRenderTarget rt = _tapeEngine.RenderTapeSwatch(
                device,
                pattern,
                widthDip: 20f,
                heightDip: 12f,
                selected: selected,
                colorOverride: null,
                activeTapeColor: activeTapeColor,
                dark: _darkMode,
                dpiScale: MathF.Max(1f, _dpiScale));

            int pxW = (int)rt.SizeInPixels.Width;
            int pxH = (int)rt.SizeInPixels.Height;
            if (pxW <= 0 || pxH <= 0) return null;

            byte[] bytes = rt.GetPixelBytes();
            var wb = new WriteableBitmap(pxW, pxH);
            using (Stream s = wb.PixelBuffer.AsStream())
                s.Write(bytes, 0, bytes.Length);
            wb.Invalidate();
            return wb;
        }
        catch
        {
            return null;
        }
    }

    // =========================================================================
    // Single Opaque CanvasSwapChainPanel (CanvasAlphaMode.Ignore) + _sceneCache
    // =========================================================================

    private void InkSwapChainPanel_Loaded(object sender, RoutedEventArgs e)
    {
        _swapChainLoaded = true;
        if (_isOpen)
            EnsureSwapChainAndPresent();
    }

    private void InkSwapChainPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isOpen) return;
        EnsureSwapChainAndPresent();
    }

    private void InkSwapChainPanel_CompositionScaleChanged(SwapChainPanel sender, object args)
    {
        if (!_isOpen) return;
        EnsureSwapChainAndPresent();
    }

    private void EnsureSwapChainAndPresent()
    {
        if (!_swapChainLoaded || !_isOpen)
            return;

        float w = (float)InkSwapChainPanel.ActualWidth;
        float h = (float)InkSwapChainPanel.ActualHeight;
        if (w < 2f || h < 2f)
            return;

        float scale = MathF.Max(1f, InkSwapChainPanel.CompositionScaleX);
        float dpi = 96f * scale;

        try
        {
            CanvasDevice device = CanvasDevice.GetSharedDevice();
            bool deviceChanged = !ReferenceEquals(_device, device);
            if (deviceChanged)
            {
                DisposeGpuResources();
                _device = device;
            }

            bool sizeChanged = MathF.Abs(w - _surfaceW) > 0.5f
                || MathF.Abs(h - _surfaceH) > 0.5f
                || MathF.Abs(scale - _dpiScale) > 0.01f;

            _surfaceW = w;
            _surfaceH = h;
            _dpiScale = scale;

            if (_swapChain == null)
            {
                // Single opaque CanvasSwapChainPanel (CanvasAlphaMode.Ignore) — zero black cutout bugs!
                // Pass DIPs + DPI directly; Win2D configures DXGI scale automatically (#12).
                _swapChain = new CanvasSwapChain(
                    device,
                    w,
                    h,
                    dpi,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    2,
                    CanvasAlphaMode.Ignore);
                InkSwapChainPanel.SwapChain = _swapChain;
                _sceneCacheDirty = true;
            }
            else if (sizeChanged)
            {
                _swapChain.ResizeBuffers(w, h, dpi);
                _sceneCache?.Dispose();
                _sceneCache = null;
                _sceneCacheDirty = true;
            }

            PresentFrame();
        }
        catch (Exception ex) when (_device != null && _device.IsDeviceLost(ex.HResult))
        {
            RecoverDeviceLost();
        }
        catch
        {
            // Ignore transient layout sizing exceptions before visual tree settles
        }
    }

    private void RebuildSceneCache()
    {
        if (_device == null || _surfaceW < 2f || _surfaceH < 2f)
            return;

        float dpi = 96f * _dpiScale;

        // Recompute auto-fit scale when idle so Glance ink stays fully visible in Compact mode
        if (_activeDraw == null)
            _ncInkScale = ComputeAutoInkScale(_surfaceW, _surfaceH);
        ClampInkView();

        if (_sceneCache == null
            || MathF.Abs((float)_sceneCache.Size.Width - _surfaceW) > 0.5f
            || MathF.Abs((float)_sceneCache.Size.Height - _surfaceH) > 0.5f
            || MathF.Abs(_sceneCache.Dpi - dpi) > 0.5f)
        {
            _sceneCache?.Dispose();
            _sceneCache = new CanvasRenderTarget(_device, _surfaceW, _surfaceH, dpi);
        }

        float s = EffectiveInkScale;
        BgPattern bg = _doc?.Paper.Pattern ?? BgPattern.Dots;
        float baseSp = bg == BgPattern.Lines ? PaperConfig.LineSpacing : PaperConfig.GridSpacing;
        float sp = baseSp * s;
        while (sp < 14f) sp *= 2f;

        using (CanvasDrawingSession ds = _sceneCache.CreateDrawingSession())
        {
            ds.Clear(AppPalette.PaperColor(_darkMode));
            ds.Antialiasing = CanvasAntialiasing.Antialiased;

            // 1. Page paper + ruling pattern (shifted & zoomed with writing surface)
            _bgRenderer.DrawBackground(
                ds,
                _device,
                PaperConfig.CreateInfinite(bg),
                _darkMode,
                s,
                sp * 0.5f + _ncPanX,
                sp * 0.5f + _ncPanY,
                _surfaceW,
                _surfaceH);

            // 2. Committed ink strokes in exact NoteApp Z-order (HL -> Pen -> Tapes + on-tape strokes)
            ds.Transform = Matrix3x2.CreateScale(s) * Matrix3x2.CreateTranslation(_ncPanX, _ncPanY);

            List<NoteInkStroke> ordered = TapeEngine.GetNoteInkPaintOrder(_workingNote.InkStrokes);
            int idx = 0;
            while (idx < ordered.Count)
            {
                NoteInkStroke st = ordered[idx];
                if (st.Points.Count == 0)
                {
                    idx++;
                    continue;
                }

                // Batch consecutive unattached highlighters into flat opacity layers (no self-overlap darkening)
                if (st.IsHighlighterStroke && st.AttachedToId == null)
                {
                    int start = idx;
                    while (idx < ordered.Count && ordered[idx].IsHighlighterStroke && ordered[idx].AttachedToId == null)
                        idx++;
                    DrawNoteHighlighterBatch(ds, _device, ordered, start, idx);
                    continue;
                }

                if (st.IsTape)
                {
                    _tapeEngine.DrawNoteTape(
                        ds,
                        _device,
                        st,
                        devScale: _dpiScale * s,
                        dark: _darkMode,
                        isLive: false,
                        dpiScale: _dpiScale);
                }
                else
                {
                    GeometryBuilder.DrawNoteInkStroke(ds, _device, st, _darkMode);
                }

                idx++;
            }

            ds.Transform = Matrix3x2.Identity;
        }

        _sceneCacheDirty = false;
        UpdateInkHintVisibility();
    }

    private void DrawNoteHighlighterBatch(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        List<NoteInkStroke> ordered,
        int start,
        int end)
    {
        var buckets = new List<(float Alpha, List<NoteInkStroke> Strokes)>();
        var keyMap = new Dictionary<int, int>();

        for (int i = start; i < end; i++)
        {
            NoteInkStroke st = ordered[i];
            if (st.Points.Count == 0) continue;
            int key = (int)MathF.Round(st.EffectiveOpacity(_darkMode) * 1000f);
            if (!keyMap.TryGetValue(key, out int bIdx))
            {
                bIdx = buckets.Count;
                keyMap[key] = bIdx;
                buckets.Add((Math.Clamp(key / 1000f, 0f, 1f), new List<NoteInkStroke>()));
            }
            buckets[bIdx].Strokes.Add(st);
        }

        using var hlStyle = GeometryBuilder.CreateHighlighterStrokeStyle();
        for (int b = 0; b < buckets.Count; b++)
        {
            var (alpha, strokes) = buckets[b];
            using (ds.CreateLayer(alpha))
            {
                for (int i = 0; i < strokes.Count; i++)
                {
                    NoteInkStroke st = strokes[i];
                    using CanvasGeometry? geo = GeometryBuilder.BuildHighlighterGeometry(creator, st.Points, st.Width);
                    if (geo != null)
                        ds.DrawGeometry(geo, AppPalette.ResolveColor(st.ColorKey, _darkMode), st.Width, hlStyle);
                }
            }
        }
    }

    private void PresentFrame()
    {
        if (!_isOpen || _swapChain == null || _device == null || _surfaceW < 2f || _surfaceH < 2f)
            return;

        try
        {
            if (_sceneCacheDirty || _sceneCache == null)
                RebuildSceneCache();

            using (CanvasDrawingSession ds = _swapChain.CreateDrawingSession(AppPalette.PaperColor(_darkMode)))
            {
                ds.Antialiasing = CanvasAntialiasing.Antialiased;

                if (_sceneCache != null)
                    ds.DrawImage(_sceneCache);

                // Live 120Hz in-progress stroke directly over _sceneCache blit
                ActiveStrokeSession? d = _activeDraw;
                if (d != null && !d.IsErase && d.Filter != null)
                {
                    float s = d.InkScaleAtStart;
                    Vector2 pan = d.PanAtStart;
                    ds.Transform = Matrix3x2.CreateScale(s) * Matrix3x2.CreateTranslation(pan.X, pan.Y);

                    List<StrokePoint> pts = d.IsStraight ? d.Filter.MakeStraightPoints() : d.Filter.Points;
                    if (d.IsTape)
                    {
                        if (!IsTinyTapeTap(d, pts))
                        {
                            _tapeEngine.DrawLiveTape(
                                ds,
                                _device,
                                pts,
                                d.Width,
                                d.ColorKey,
                                d.TapePattern,
                                devScale: _dpiScale * s,
                                dark: _darkMode,
                                dpiScale: _dpiScale);
                        }
                    }
                    else
                    {
                        GeometryBuilder.DrawLivePoints(
                            ds,
                            _device,
                            pts,
                            d.ColorKey,
                            d.Width,
                            d.CustomOpacity,
                            d.IsHighlighter,
                            _darkMode);
                    }

                    ds.Transform = Matrix3x2.Identity;
                }
            }

            _swapChain.Present(0);
        }
        catch (Exception ex) when (_device != null && _device.IsDeviceLost(ex.HResult))
        {
            RecoverDeviceLost();
        }
        catch
        {
            // Swallow transient present errors if window is closing/minimizing
        }
    }

    private void RecoverDeviceLost()
    {
        DisposeGpuResources();
        if (_isOpen && _swapChainLoaded)
        {
            _sceneCacheDirty = true;
            DispatcherQueue.TryEnqueue(EnsureSwapChainAndPresent);
        }
    }

    private void DisposeGpuResources()
    {
        _sceneCache?.Dispose();
        _sceneCache = null;

        if (_swapChain != null)
        {
            try { InkSwapChainPanel.SwapChain = null; } catch { }
            _swapChain.Dispose();
            _swapChain = null;
        }

        _bgRenderer.Dispose();
        _bgRenderer = new BackgroundRenderer();

        _tapeEngine.Dispose();
        _tapeEngine = new TapeEngine();

        _device = null;
        _sceneCacheDirty = true;
    }

    private void NoteCardOverlay_Unloaded(object sender, RoutedEventArgs e)
    {
        _holdTimer?.Stop();
        DisposeGpuResources();
    }

    // =========================================================================
    // Writing Surface Zoom / Pan / Auto-Scale
    // =========================================================================

    private float EffectiveInkScale => _ncInkScale * _ncZoom;

    private float ComputeAutoInkScale(float surfaceW, float surfaceH)
    {
        float mx = 0f;
        float my = 0f;
        for (int i = 0; i < _workingNote.InkStrokes.Count; i++)
        {
            NoteInkStroke st = _workingNote.InkStrokes[i];
            float pad = st.Width + 8f;
            for (int j = 0; j < st.Points.Count; j++)
            {
                StrokePoint pt = st.Points[j];
                if (pt.X + pad > mx) mx = pt.X + pad;
                if (pt.Y + pad > my) my = pt.Y + pad;
            }
        }

        if (mx <= 1f && my <= 1f)
            return 1f;

        return MathF.Min(1f, MathF.Min(surfaceW / MathF.Max(1f, mx), surfaceH / MathF.Max(1f, my)));
    }

    private void ClampInkView()
    {
        float w = _surfaceW > 1f ? _surfaceW : 296f;
        float h = _surfaceH > 1f ? _surfaceH : 140f;
        _ncZoom = Math.Clamp(_ncZoom, MinInkZoom, MaxInkZoom);
        _ncPanX = Math.Clamp(_ncPanX, w - w * _ncZoom, 0f);
        _ncPanY = Math.Clamp(_ncPanY, h - h * _ncZoom, 0f);

        bool zoomed = _ncZoom >= 1.01f;
        BtnNcZoom.Visibility = zoomed ? Visibility.Visible : Visibility.Collapsed;
        string label = $"{(int)MathF.Round(_ncZoom * 100f)} %";
        if (!string.Equals(BtnNcZoom.Content as string, label, StringComparison.Ordinal))
            BtnNcZoom.Content = label;
    }

    private void ResetInkView()
    {
        _ncZoom = 1f;
        _ncPanX = 0f;
        _ncPanY = 0f;
        ClampInkView();
    }

    private void ZoomInkAt(float cx, float cy, float targetZoom)
    {
        float s0 = EffectiveInkScale;
        float ux = (cx - _ncPanX) / s0;
        float uy = (cy - _ncPanY) / s0;

        _ncZoom = Math.Clamp(targetZoom, MinInkZoom, MaxInkZoom);
        float s1 = EffectiveInkScale;
        _ncPanX = cx - ux * s1;
        _ncPanY = cy - uy * s1;
        ClampInkView();

        _sceneCacheDirty = true;
        PresentFrame();
    }

    private void BtnNcZoom_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || !_isOpen || _cardPalmTouch) return;
        ResetInkView();
        _sceneCacheDirty = true;
        PresentFrame();
    }

    private void InkSwapChainPanel_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!_isOpen) return;

        PointerPoint pt = e.GetCurrentPoint(InkSwapChainPanel);
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(CoreVirtualKeyStates.Down);

        if (ctrl)
        {
            e.Handled = true;
            float factor = MathF.Exp(pt.Properties.MouseWheelDelta / 120f * 0.25f);
            ZoomInkAt((float)pt.Position.X, (float)pt.Position.Y, _ncZoom * factor);
        }
        else if (_ncZoom > 1.01f)
        {
            e.Handled = true;
            float delta = pt.Properties.MouseWheelDelta * 0.45f;
            if (pt.Properties.IsHorizontalMouseWheel)
                _ncPanX += delta;
            else
                _ncPanY += delta;
            ClampInkView();
            _sceneCacheDirty = true;
            PresentFrame();
        }
    }

    // =========================================================================
    // 120Hz Pen / Touch / Mouse Input on Writing Surface
    // =========================================================================

    private void SetupHoldTimer()
    {
        _holdTimer = DispatcherQueue.CreateTimer();
        _holdTimer.Interval = TimeSpan.FromMilliseconds(HoldStraightMs);
        _holdTimer.IsRepeating = false;
        _holdTimer.Tick += (_, _) =>
        {
            if (_activeDraw != null && !_activeDraw.IsErase && !_activeDraw.IsStraight
                && (_activeDraw.IsHighlighter || _activeDraw.IsTape)
                && _activeDraw.Filter != null && _activeDraw.Filter.Points.Count > 3)
            {
                _activeDraw.IsStraight = true;
                PresentFrame();
            }
        };
    }

    private void ArmHoldTimer()
    {
        if (_holdTimer == null) return;
        _holdTimer.Stop();
        _holdTimer.Start();
    }

    private void InkSwapChainPanel_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_isOpen) return;

        PointerPoint pt = e.GetCurrentPoint(InkSwapChainPanel);
        PointerDeviceType devType = e.Pointer.PointerDeviceType;

        if (devType == PointerDeviceType.Pen)
            _penActiveUntilMs = Environment.TickCount64 + PalmRejectWindowMs;

        // Palm rejection: ignore touch shortly after pen activity
        if (devType == PointerDeviceType.Touch && Environment.TickCount64 < _penActiveUntilMs)
            return;

        if (devType == PointerDeviceType.Mouse && !pt.Properties.IsLeftButtonPressed)
            return;

        var screenPos = new Vector2((float)pt.Position.X, (float)pt.Position.Y);

        // 2-finger pinch-zoom & pan tracking
        if (devType == PointerDeviceType.Touch)
        {
            _activeTouches[e.Pointer.PointerId] = screenPos;
            InkSwapChainPanel.CapturePointer(e.Pointer);

            if (_activeTouches.Count == 2)
            {
                // Cancel any just-started single-finger stroke
                if (_activeDraw != null && _activeDraw.IsTouch)
                {
                    _holdTimer?.Stop();
                    _activeDraw = null;
                    _sceneCacheDirty = true;
                }

                (Vector2 mid, float dist) = ComputePinchMetrics();
                float s = EffectiveInkScale;
                _pinch = new PinchState
                {
                    InitialDistance = dist,
                    InitialZoom = _ncZoom,
                    AnchorInk = new Vector2((mid.X - _ncPanX) / s, (mid.Y - _ncPanY) / s)
                };
                PresentFrame();
                e.Handled = true;
                return;
            }

            if (_activeTouches.Count > 2)
            {
                e.Handled = true;
                return;
            }
        }

        e.Handled = true;
        InkSwapChainPanel.CapturePointer(e.Pointer);
        HoverDot.Visibility = Visibility.Collapsed;
        if (_isPaletteOpen) ClosePalette();

        NoteCardToolKind effectiveTool = pt.Properties.IsEraser ? NoteCardToolKind.Eraser : _ncTool;

        if (effectiveTool == NoteCardToolKind.Eraser)
        {
            _activeDraw = new ActiveStrokeSession
            {
                PointerId = e.Pointer.PointerId,
                IsErase = true,
                IsTouch = devType == PointerDeviceType.Touch,
                Tool = NoteCardToolKind.Eraser,
                InkScaleAtStart = EffectiveInkScale,
                PanAtStart = new Vector2(_ncPanX, _ncPanY),
                StartScreen = screenPos,
                StillScreen = screenPos
            };
            EraseAtScreenPoint(screenPos);
            return;
        }

        AppSettings settings = _doc?.Settings ?? new AppSettings();
        ToolKind toolKind = ToToolKind(effectiveTool);
        float scale = EffectiveInkScale;
        var pan = new Vector2(_ncPanX, _ncPanY);
        float pressure = devType == PointerDeviceType.Pen ? Math.Clamp(pt.Properties.Pressure, 0.05f, 1f) : 0.5f;
        double timeMs = pt.Timestamp / 1000.0;

        var filter = new OneEuroStrokeFilter(
            settings.Smoothing,
            screenPos.X,
            screenPos.Y,
            pressure,
            timeMs,
            (sx, sy) => new Vector2((sx - pan.X) / scale, (sy - pan.Y) / scale));

        float? customOpacity = null;
        if (effectiveTool != NoteCardToolKind.Tape)
        {
            float op = settings.GetOpacityFor(toolKind);
            float defOp = effectiveTool == NoteCardToolKind.Highlighter
                ? AppPalette.HighlighterAlphaLight
                : AppPalette.PenAlphaDefault;
            if (MathF.Abs(op - defOp) > 1e-4f)
                customOpacity = op;
        }

        string? attachedTapeId = null;
        if (effectiveTool != NoteCardToolKind.Tape)
        {
            Vector2 localPt = new((screenPos.X - pan.X) / scale, (screenPos.Y - pan.Y) / scale);
            NoteInkStroke? coveredTape = TapeEngine.FindCoveredNoteTapeAt(_workingNote.InkStrokes, localPt, scale);
            if (coveredTape != null && !string.IsNullOrEmpty(coveredTape.Id))
                attachedTapeId = coveredTape.Id;
        }

        bool alwaysStraight = effectiveTool switch
        {
            NoteCardToolKind.Highlighter => settings.HighlighterStraight,
            NoteCardToolKind.Tape => settings.TapeStraight,
            _ => false
        };

        _activeDraw = new ActiveStrokeSession
        {
            PointerId = e.Pointer.PointerId,
            IsErase = false,
            IsTouch = devType == PointerDeviceType.Touch,
            Tool = effectiveTool,
            InkScaleAtStart = scale,
            PanAtStart = pan,
            StartScreen = screenPos,
            StillScreen = screenPos,
            Filter = filter,
            ColorKey = settings.GetColorFor(toolKind),
            Width = settings.GetWidthFor(toolKind),
            CustomOpacity = customOpacity,
            TapePattern = settings.TapePattern,
            AttachedToId = attachedTapeId,
            IsStraight = alwaysStraight
        };

        if ((effectiveTool == NoteCardToolKind.Highlighter || effectiveTool == NoteCardToolKind.Tape) && !alwaysStraight)
            ArmHoldTimer();

        UpdateInkHintVisibility();
        PresentFrame();
    }

    private void InkSwapChainPanel_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isOpen) return;

        PointerPoint current = e.GetCurrentPoint(InkSwapChainPanel);
        PointerDeviceType devType = e.Pointer.PointerDeviceType;

        if (devType == PointerDeviceType.Pen)
            _penActiveUntilMs = Environment.TickCount64 + PalmRejectWindowMs;

        var screenPos = new Vector2((float)current.Position.X, (float)current.Position.Y);

        // Active 2-finger pinch-zoom & pan
        if (devType == PointerDeviceType.Touch && _activeTouches.ContainsKey(e.Pointer.PointerId))
        {
            _activeTouches[e.Pointer.PointerId] = screenPos;
            if (_pinch != null && _activeTouches.Count >= 2)
            {
                e.Handled = true;
                (Vector2 mid, float dist) = ComputePinchMetrics();
                _ncZoom = Math.Clamp(_pinch.InitialZoom * dist / _pinch.InitialDistance, MinInkZoom, MaxInkZoom);
                float s = EffectiveInkScale;
                _ncPanX = mid.X - _pinch.AnchorInk.X * s;
                _ncPanY = mid.Y - _pinch.AnchorInk.Y * s;
                ClampInkView();
                _sceneCacheDirty = true;
                PresentFrame();
                return;
            }
        }

        ActiveStrokeSession? d = _activeDraw;
        if (d == null)
        {
            UpdateHoverDot(current, devType);
            return;
        }

        if (e.Pointer.PointerId != d.PointerId)
            return;

        e.Handled = true;

        // Process coalesced 120-240Hz intermediate points in chronological order (WinUI returns newest-first!)
        IList<PointerPoint> intermediates = e.GetIntermediatePoints(InkSwapChainPanel);
        for (int i = intermediates.Count - 1; i >= 0; i--)
        {
            PointerPoint p = intermediates[i];
            var pos = new Vector2((float)p.Position.X, (float)p.Position.Y);

            if (d.IsErase)
            {
                EraseAtScreenPoint(pos);
                continue;
            }

            if (d.Filter != null)
            {
                float pressure = devType == PointerDeviceType.Pen ? Math.Clamp(p.Properties.Pressure, 0.05f, 1f) : 0.5f;
                d.Filter.AddSample(pos.X, pos.Y, pressure, p.Timestamp / 1000.0);

                if ((d.IsHighlighter || d.IsTape) && !d.IsStraight && Vector2.Distance(pos, d.StillScreen) > 4f)
                {
                    d.StillScreen = pos;
                    ArmHoldTimer();
                }
            }
        }

        if (!d.IsErase)
            PresentFrame();
    }

    private void InkSwapChainPanel_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        FinishPointer(e, canceled: false);
    }

    private void InkSwapChainPanel_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        FinishPointer(e, canceled: true);
    }

    private void InkSwapChainPanel_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        HoverDot.Visibility = Visibility.Collapsed;
    }

    private void FinishPointer(PointerRoutedEventArgs e, bool canceled)
    {
        if (_activeTouches.Remove(e.Pointer.PointerId) && _activeTouches.Count < 2)
            _pinch = null;

        ActiveStrokeSession? d = _activeDraw;
        if (d == null || e.Pointer.PointerId != d.PointerId)
            return;

        _activeDraw = null;
        _holdTimer?.Stop();
        InkSwapChainPanel.ReleasePointerCapture(e.Pointer);

        if (!canceled && !d.IsErase && d.Filter != null && _isOpen)
        {
            List<StrokePoint> finalPts;
            if (d.IsStraight)
            {
                finalPts = d.Filter.MakeStraightPoints();
            }
            else
            {
                d.Filter.CatchUp();
                finalPts = d.Filter.Points;
            }

            float moveDist = Vector2.Distance(d.Filter.LastRawScreen, d.StartScreen);
            float pathLenDip = OneEuroStrokeFilter.ComputePathLength(finalPts) * d.InkScaleAtStart;
            bool isTap = !d.IsStraight && moveDist < 6f && pathLenDip < 12f;

            // Tap on a tape (with Tape tool or touch) toggles cover/uncover!
            NoteInkStroke? tappedTape = null;
            if (isTap && (d.IsTape || d.IsTouch))
            {
                Vector2 startLocal = new(
                    (d.StartScreen.X - d.PanAtStart.X) / d.InkScaleAtStart,
                    (d.StartScreen.Y - d.PanAtStart.Y) / d.InkScaleAtStart);
                tappedTape = TapeEngine.NoteTapeAt(_workingNote.InkStrokes, startLocal, d.InkScaleAtStart);
            }

            if (tappedTape != null)
            {
                tappedTape.IsTapeCovered = !tappedTape.IsTapeCovered;
            }
            else if (finalPts.Count > 0 && !(isTap && d.IsTape))
            {
                var rounded = new List<StrokePoint>(finalPts.Count);
                for (int i = 0; i < finalPts.Count; i++)
                {
                    StrokePoint p = finalPts[i];
                    rounded.Add(new StrokePoint(
                        MathF.Round(p.X * 10f) / 10f,
                        MathF.Round(p.Y * 10f) / 10f,
                        MathF.Round(p.Pressure * 100f) / 100f));
                }

                var stroke = new NoteInkStroke
                {
                    Id = d.IsTape ? IdGenerator.NewId() : null,
                    Points = rounded,
                    ColorKey = d.ColorKey,
                    Width = d.Width,
                    IsHighlighter = d.IsHighlighter,
                    CustomOpacity = d.IsTape ? null : d.CustomOpacity,
                    TapePattern = d.IsTape ? d.TapePattern : null,
                    IsTapeCovered = true,
                    AttachedToId = d.AttachedToId
                };

                _workingNote.InkStrokes.Add(stroke);
            }
        }

        // Atomic commit: rebuild _sceneCache and present in ONE frame (zero flicker!)
        _sceneCacheDirty = true;
        UpdateInkHintVisibility();
        PresentFrame();
    }

    private void EraseAtScreenPoint(Vector2 screenPos)
    {
        float s = EffectiveInkScale;
        var localPt = new Vector2((screenPos.X - _ncPanX) / s, (screenPos.Y - _ncPanY) / s);
        float eraserR = AppPalette.EraserRadiusDip / MathF.Max(s, 0.01f);

        // Compute uncovered tapes so strokes hidden on uncovered tapes are not erased blindly
        var openTapes = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < _workingNote.InkStrokes.Count; i++)
        {
            NoteInkStroke st = _workingNote.InkStrokes[i];
            if (st.IsTape && !st.IsTapeCovered && !string.IsNullOrEmpty(st.Id))
                openTapes.Add(st.Id);
        }

        HashSet<NoteInkStroke>? toRemove = null;
        for (int i = 0; i < _workingNote.InkStrokes.Count; i++)
        {
            NoteInkStroke st = _workingNote.InkStrokes[i];
            if (st.AttachedToId != null && openTapes.Contains(st.AttachedToId))
                continue;

            WorldRect box = st.ComputeBounds();
            if (!box.IsNear(localPt.X, localPt.Y, eraserR))
                continue;

            if (HitNoteStroke(st, localPt, eraserR + st.Width * 0.5f))
            {
                (toRemove ??= new HashSet<NoteInkStroke>(ReferenceEqualityComparer.Instance)).Add(st);
            }
        }

        if (toRemove == null || toRemove.Count == 0)
            return;

        // Erasing a tape also removes every stroke written onto it
        var erasedTapeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (NoteInkStroke st in toRemove)
        {
            if (st.IsTape && !string.IsNullOrEmpty(st.Id))
                erasedTapeIds.Add(st.Id);
        }

        if (erasedTapeIds.Count > 0)
        {
            for (int i = 0; i < _workingNote.InkStrokes.Count; i++)
            {
                NoteInkStroke st = _workingNote.InkStrokes[i];
                if (st.AttachedToId != null && erasedTapeIds.Contains(st.AttachedToId))
                    toRemove.Add(st);
            }
        }

        _workingNote.InkStrokes.RemoveAll(st => toRemove.Contains(st));
        _sceneCacheDirty = true;
        UpdateInkHintVisibility();
        PresentFrame();
    }

    private static bool HitNoteStroke(NoteInkStroke stroke, Vector2 pt, float radius)
    {
        List<StrokePoint> pts = stroke.Points;
        if (pts.Count == 0) return false;

        float rSq = radius * radius;
        if (pts.Count == 1)
            return Vector2.DistanceSquared(pt, pts[0].Position) <= rSq;

        for (int i = 1; i < pts.Count; i++)
        {
            if (GeometryBuilder.DistanceToSegmentSquared(pt, pts[i - 1].Position, pts[i].Position) <= rSq)
                return true;
        }
        return false;
    }

    private void UpdateHoverDot(PointerPoint pt, PointerDeviceType devType)
    {
        bool show = devType == PointerDeviceType.Pen
            && !pt.Properties.IsEraser
            && !pt.Properties.IsBarrelButtonPressed
            && _ncTool != NoteCardToolKind.Eraser;

        if (!show)
        {
            HoverDot.Visibility = Visibility.Collapsed;
            return;
        }

        AppSettings settings = _doc?.Settings ?? new AppSettings();
        ToolKind tk = ToToolKind(_ncTool);
        float d = MathF.Max(3f, settings.GetWidthFor(tk) * EffectiveInkScale);
        Color col = AppPalette.ResolveColor(settings.GetColorFor(tk), _darkMode);

        HoverDot.Width = d;
        HoverDot.Height = d;
        HoverDot.Fill = new SolidColorBrush(col);
        Canvas.SetLeft(HoverDot, pt.Position.X - d * 0.5);
        Canvas.SetTop(HoverDot, pt.Position.Y - d * 0.5);
        HoverDot.Visibility = Visibility.Visible;
    }

    private (Vector2 Midpoint, float Distance) ComputePinchMetrics()
    {
        Vector2 a = default, b = default;
        int n = 0;
        foreach (Vector2 v in _activeTouches.Values)
        {
            if (n == 0) a = v;
            else if (n == 1) { b = v; break; }
            n++;
        }
        Vector2 mid = (a + b) * 0.5f;
        float dist = MathF.Max(8f, Vector2.Distance(a, b));
        return (mid, dist);
    }

    private static bool IsTinyTapeTap(ActiveStrokeSession d, IReadOnlyList<StrokePoint> pts)
    {
        if (d.IsStraight || d.Filter == null) return false;
        float rawMove = Vector2.Distance(d.Filter.LastRawScreen, d.StartScreen);
        return rawMove < 6f && OneEuroStrokeFilter.ComputePathLength(pts) * d.InkScaleAtStart < 12f;
    }

    private void UpdateInkHintVisibility()
    {
        bool hasInk = _workingNote.InkStrokes.Count > 0 || (_activeDraw != null && !_activeDraw.IsErase);
        TxtInkHint.Visibility = hasInk ? Visibility.Collapsed : Visibility.Visible;
    }

    // =========================================================================
    // Theme Styling & Vector Icon Helpers
    // =========================================================================

    private void ApplyThemeInternal(bool dark)
    {
        ElementTheme theme = dark ? ElementTheme.Dark : ElementTheme.Light;
        RootOverlay.RequestedTheme = theme;
        CardBorder.RequestedTheme = theme;

        var panelBrush = new SolidColorBrush(PanelColor(dark));
        var fieldBrush = new SolidColorBrush(FieldBgColor(dark));
        var paperBrush = new SolidColorBrush(AppPalette.PaperColor(dark));
        var borderBrush = new SolidColorBrush(BorderColor(dark));
        var textBrush = new SolidColorBrush(TextColor(dark));
        var mutedBrush = new SolidColorBrush(MutedColor(dark));
        var dangerBrush = new SolidColorBrush(DangerColor(dark));

        CardBorder.Background = panelBrush;
        CardBorder.BorderBrush = borderBrush;

        NoteTextBox.Background = fieldBrush;
        NoteTextBox.BorderBrush = borderBrush;
        NoteTextBox.Foreground = textBrush;

        InkSurfaceBorder.Background = paperBrush;
        InkSurfaceBorder.BorderBrush = borderBrush;
        TxtInkHint.Foreground = mutedBrush;

        BtnNcTools.Background = panelBrush;
        BtnNcTools.BorderBrush = borderBrush;
        BtnNcTools.Foreground = textBrush;

        NcPalettePanel.Background = panelBrush;
        NcPalettePanel.BorderBrush = borderBrush;

        BtnNcGrow.Background = panelBrush;
        BtnNcGrow.BorderBrush = borderBrush;
        BtnNcGrow.Foreground = textBrush;

        BtnNcZoom.Background = panelBrush;
        BtnNcZoom.BorderBrush = borderBrush;
        BtnNcZoom.Foreground = textBrush;

        foreach (Button btn in new[] { BtnNcPaste, BtnNcFile, BtnNcClear })
        {
            btn.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
            btn.BorderBrush = borderBrush;
            btn.Foreground = textBrush;
        }

        BtnNcDel.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        BtnNcDel.BorderBrush = borderBrush;
        BtnNcDel.Foreground = dangerBrush;
    }

    private string GetActiveToolColorKey(NoteCardToolKind tool)
    {
        AppSettings settings = _doc?.Settings ?? new AppSettings();
        return settings.GetColorFor(ToToolKind(tool));
    }

    private static ToolKind ToToolKind(NoteCardToolKind tool) => tool switch
    {
        NoteCardToolKind.Highlighter => ToolKind.Highlighter,
        NoteCardToolKind.Tape => ToolKind.Tape,
        NoteCardToolKind.Eraser => ToolKind.Eraser,
        _ => ToolKind.Pen
    };

    private static PathGeometry CreateToolIconGeometry(NoteCardToolKind tool)
    {
        var geom = new PathGeometry();
        switch (tool)
        {
            case NoteCardToolKind.Pen:
            {
                // M 16.5 3.5 L 19.5 6.5 L 7 19 L 3 20 L 4 16 Z  +  M 14 6 L 17 9
                var f1 = new PathFigure { StartPoint = new Point(16.5, 3.5), IsClosed = true };
                f1.Segments.Add(new LineSegment { Point = new Point(20.0, 7.0) });
                f1.Segments.Add(new LineSegment { Point = new Point(7.5, 19.5) });
                f1.Segments.Add(new LineSegment { Point = new Point(3.0, 20.5) });
                f1.Segments.Add(new LineSegment { Point = new Point(4.0, 16.0) });
                var f2 = new PathFigure { StartPoint = new Point(14.0, 6.0), IsClosed = false };
                f2.Segments.Add(new LineSegment { Point = new Point(17.5, 9.5) });
                geom.Figures.Add(f1);
                geom.Figures.Add(f2);
                break;
            }
            case NoteCardToolKind.Highlighter:
            {
                // Tip + chisel body
                var f1 = new PathFigure { StartPoint = new Point(9.0, 11.0), IsClosed = false };
                f1.Segments.Add(new LineSegment { Point = new Point(3.0, 17.0) });
                f1.Segments.Add(new LineSegment { Point = new Point(3.0, 20.0) });
                f1.Segments.Add(new LineSegment { Point = new Point(12.0, 20.0) });
                f1.Segments.Add(new LineSegment { Point = new Point(15.0, 17.0) });
                var f2 = new PathFigure { StartPoint = new Point(14.0, 4.0), IsClosed = false };
                f2.Segments.Add(new LineSegment { Point = new Point(8.5, 9.5) });
                f2.Segments.Add(new LineSegment { Point = new Point(14.5, 15.5) });
                f2.Segments.Add(new LineSegment { Point = new Point(21.0, 9.0) });
                geom.Figures.Add(f1);
                geom.Figures.Add(f2);
                break;
            }
            case NoteCardToolKind.Tape:
            {
                // Diagonal torn tape strip + two inner stripes
                var f1 = new PathFigure { StartPoint = new Point(7.1, 21.1), IsClosed = true };
                f1.Segments.Add(new LineSegment { Point = new Point(21.1, 7.1) });
                f1.Segments.Add(new LineSegment { Point = new Point(18.0, 6.0) });
                f1.Segments.Add(new LineSegment { Point = new Point(16.9, 2.9) });
                f1.Segments.Add(new LineSegment { Point = new Point(2.9, 16.9) });
                f1.Segments.Add(new LineSegment { Point = new Point(6.0, 18.0) });
                var f2 = new PathFigure { StartPoint = new Point(8.6, 12.6), IsClosed = false };
                f2.Segments.Add(new LineSegment { Point = new Point(11.4, 15.4) });
                var f3 = new PathFigure { StartPoint = new Point(12.6, 8.6), IsClosed = false };
                f3.Segments.Add(new LineSegment { Point = new Point(15.4, 11.4) });
                geom.Figures.Add(f1);
                geom.Figures.Add(f2);
                geom.Figures.Add(f3);
                break;
            }
            case NoteCardToolKind.Eraser:
            {
                var f1 = new PathFigure { StartPoint = new Point(7.0, 20.5), IsClosed = false };
                f1.Segments.Add(new LineSegment { Point = new Point(19.0, 20.5) });
                var f2 = new PathFigure { StartPoint = new Point(5.0, 14.5), IsClosed = true };
                f2.Segments.Add(new LineSegment { Point = new Point(13.5, 6.0) });
                f2.Segments.Add(new LineSegment { Point = new Point(19.0, 11.5) });
                f2.Segments.Add(new LineSegment { Point = new Point(11.5, 19.5) });
                f2.Segments.Add(new LineSegment { Point = new Point(8.0, 19.5) });
                var f3 = new PathFigure { StartPoint = new Point(9.0, 10.5), IsClosed = false };
                f3.Segments.Add(new LineSegment { Point = new Point(14.5, 16.0) });
                geom.Figures.Add(f1);
                geom.Figures.Add(f2);
                geom.Figures.Add(f3);
                break;
            }
        }
        return geom;
    }

    private static PathGeometry CreateGrowOrShrinkGeometry(bool isGlance)
    {
        var geom = new PathGeometry();
        if (isGlance)
        {
            // Shrink arrows pointing inward
            var f1 = new PathFigure { StartPoint = new Point(14, 4), IsClosed = false };
            f1.Segments.Add(new LineSegment { Point = new Point(14, 10) });
            f1.Segments.Add(new LineSegment { Point = new Point(20, 10) });
            var f2 = new PathFigure { StartPoint = new Point(20, 4), IsClosed = false };
            f2.Segments.Add(new LineSegment { Point = new Point(14, 10) });
            var f3 = new PathFigure { StartPoint = new Point(10, 20), IsClosed = false };
            f3.Segments.Add(new LineSegment { Point = new Point(10, 14) });
            f3.Segments.Add(new LineSegment { Point = new Point(4, 14) });
            var f4 = new PathFigure { StartPoint = new Point(4, 20), IsClosed = false };
            f4.Segments.Add(new LineSegment { Point = new Point(10, 14) });
            geom.Figures.Add(f1);
            geom.Figures.Add(f2);
            geom.Figures.Add(f3);
            geom.Figures.Add(f4);
        }
        else
        {
            // Grow arrows pointing outward
            var f1 = new PathFigure { StartPoint = new Point(14, 4), IsClosed = false };
            f1.Segments.Add(new LineSegment { Point = new Point(20, 4) });
            f1.Segments.Add(new LineSegment { Point = new Point(20, 10) });
            var f2 = new PathFigure { StartPoint = new Point(20, 4), IsClosed = false };
            f2.Segments.Add(new LineSegment { Point = new Point(14, 10) });
            var f3 = new PathFigure { StartPoint = new Point(10, 20), IsClosed = false };
            f3.Segments.Add(new LineSegment { Point = new Point(4, 20) });
            f3.Segments.Add(new LineSegment { Point = new Point(4, 14) });
            var f4 = new PathFigure { StartPoint = new Point(4, 20), IsClosed = false };
            f4.Segments.Add(new LineSegment { Point = new Point(10, 14) });
            geom.Figures.Add(f1);
            geom.Figures.Add(f2);
            geom.Figures.Add(f3);
            geom.Figures.Add(f4);
        }
        return geom;
    }

    private static Microsoft.UI.Xaml.Shapes.Path CreateSmallCrossPath(Color color)
    {
        var geom = new PathGeometry();
        var f1 = new PathFigure { StartPoint = new Point(3, 3), IsClosed = false };
        f1.Segments.Add(new LineSegment { Point = new Point(11, 11) });
        var f2 = new PathFigure { StartPoint = new Point(11, 3), IsClosed = false };
        f2.Segments.Add(new LineSegment { Point = new Point(3, 11) });
        geom.Figures.Add(f1);
        geom.Figures.Add(f2);

        return new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = geom,
            Width = 14,
            Height = 14,
            Stroke = new SolidColorBrush(color),
            StrokeThickness = 2.0,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
    }

    // Theme tokens matching NoteApp v1.6.4 (app.src.html :root / html.dark)
    private static Color PanelColor(bool dark) => dark ? Color.FromArgb(255, 0x23, 0x24, 0x27) : Color.FromArgb(255, 0xFF, 0xFF, 0xFF);
    private static Color FieldBgColor(bool dark) => dark ? Color.FromArgb(255, 0x15, 0x16, 0x18) : Color.FromArgb(255, 0xF2, 0xF2, 0xEF);
    private static Color TextColor(bool dark) => dark ? Color.FromArgb(255, 0xEC, 0xEC, 0xEC) : Color.FromArgb(255, 0x1D, 0x1D, 0x1F);
    private static Color MutedColor(bool dark) => dark ? Color.FromArgb(255, 0x9A, 0x9A, 0xA0) : Color.FromArgb(255, 0x6B, 0x6B, 0x70);
    private static Color BorderColor(bool dark) => dark ? Color.FromArgb(255, 0x36, 0x38, 0x3C) : Color.FromArgb(255, 0xE0, 0xE0, 0xDC);
    private static Color AccentColor(bool dark) => dark ? Color.FromArgb(255, 0x6B, 0x97, 0xFF) : Color.FromArgb(255, 0x2F, 0x6F, 0xED);
    private static Color AccentSoftColor(bool dark) => dark ? Color.FromArgb(255, 0x2A, 0x35, 0x50) : Color.FromArgb(255, 0xE6, 0xEE, 0xFE);
    private static Color DangerColor(bool dark) => dark ? Color.FromArgb(255, 0xFF, 0x6B, 0x5E) : Color.FromArgb(255, 0xD9, 0x30, 0x25);
}

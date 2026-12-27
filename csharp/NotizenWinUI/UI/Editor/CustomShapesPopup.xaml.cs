using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using NotizenWinUI.Models;
using Windows.Foundation;
using Windows.UI;

namespace NotizenWinUI.UI.Editor;

/// <summary>
/// NoteApp v1.6.4 Custom Shapes library popup (<c>#shapeMenu</c>):
/// 4-column scrollable grid of <see cref="CustomShapeTemplate"/> cards with crisp
/// Win2D Direct2D vector previews, selection state, and per-card delete (<c>✕</c>) button.
/// </summary>
public sealed partial class CustomShapesPopup : UserControl
{
    private const int PreviewSizeDip = 56;
    private const int Columns = 4;

    private static readonly CanvasStrokeStyle s_hlStyle = new()
    {
        StartCap = CanvasCapStyle.Flat,
        EndCap = CanvasCapStyle.Flat,
        LineJoin = CanvasLineJoin.Round
    };

    private static readonly CanvasStrokeStyle s_roundStyle = new()
    {
        StartCap = CanvasCapStyle.Round,
        EndCap = CanvasCapStyle.Round,
        LineJoin = CanvasLineJoin.Round
    };

    private static readonly CanvasStrokeStyle s_dashStyle = new()
    {
        StartCap = CanvasCapStyle.Round,
        EndCap = CanvasCapStyle.Round,
        LineJoin = CanvasLineJoin.Round,
        CustomDashStyle = [3.0f, 2.2f]
    };

    private static readonly CanvasStrokeStyle s_dotStyle = new()
    {
        StartCap = CanvasCapStyle.Round,
        EndCap = CanvasCapStyle.Round,
        LineJoin = CanvasLineJoin.Round,
        CustomDashStyle = [0.05f, 2.2f]
    };

    private static readonly Dictionary<(string Id, bool Dark, int DpiPct, int SizeDip), WriteableBitmap> s_previewCache = new();

    private bool _updatingUi = true;
    private bool _darkMode;
    private string? _activeShapeKey;
    private IReadOnlyList<CustomShapeTemplate> _shapes = Array.Empty<CustomShapeTemplate>();

    /// <summary>Raised when the user clicks a custom shape card to activate it.</summary>
    public event Action<CustomShapeTemplate>? ShapeSelected;

    /// <summary>Raised when the user clicks the <c>✕</c> delete button on a custom shape card.</summary>
    public event Action<CustomShapeTemplate>? ShapeDeleted;

    public CustomShapesPopup()
    {
        _updatingUi = true;
        InitializeComponent();
        _updatingUi = false;

        ApplyTheme(false);
        RebuildGrid();
    }

    /// <summary>
    /// Updates the displayed list of custom shapes, active selection highlight, and theme.
    /// </summary>
    public void SetShapes(IReadOnlyList<CustomShapeTemplate> shapes, string? activeShapeKey, bool darkMode)
    {
        _shapes = shapes ?? Array.Empty<CustomShapeTemplate>();
        _activeShapeKey = activeShapeKey;
        _darkMode = darkMode;

        _updatingUi = true;
        try
        {
            ApplyThemeInternal(darkMode);
            UpdateHintText();
            RebuildGrid();
        }
        finally
        {
            _updatingUi = false;
        }
    }

    /// <summary>
    /// Applies Light or Dark chrome colors matching NoteApp v1.6.4 tokens and refreshes thumbnails.
    /// </summary>
    public void ApplyTheme(bool darkMode)
    {
        _darkMode = darkMode;
        _updatingUi = true;
        try
        {
            ApplyThemeInternal(darkMode);
            RebuildGrid();
        }
        finally
        {
            _updatingUi = false;
        }
    }

    /// <summary>
    /// Evicts cached Win2D preview bitmaps (all, or for a specific template ID).
    /// </summary>
    public void InvalidatePreviewCache(string? shapeId = null) => ClearPreviewCache(shapeId);

    /// <summary>
    /// Static helper to evict cached Win2D preview bitmaps across all popup instances.
    /// </summary>
    public static void ClearPreviewCache(string? shapeId = null)
    {
        if (string.IsNullOrEmpty(shapeId))
        {
            s_previewCache.Clear();
            return;
        }

        var keys = new List<(string, bool, int, int)>();
        foreach (var k in s_previewCache.Keys)
        {
            if (string.Equals(k.Id, shapeId, StringComparison.Ordinal))
                keys.Add(k);
        }
        for (int i = 0; i < keys.Count; i++)
            s_previewCache.Remove(keys[i]);
    }

    private void ApplyThemeInternal(bool dark)
    {
        RootBorder.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        RootBorder.Background = new SolidColorBrush(PanelColor(dark));
        RootBorder.BorderBrush = new SolidColorBrush(BorderColor(dark));
        TxtHeader.Foreground = new SolidColorBrush(MutedColor(dark));
        FooterDivider.Background = new SolidColorBrush(BorderColor(dark));
        TxtHint.Foreground = new SolidColorBrush(MutedColor(dark));
    }

    private void UpdateHintText()
    {
        bool isCustomActive = !string.IsNullOrEmpty(_activeShapeKey)
            && _activeShapeKey.StartsWith("custom:", StringComparison.Ordinal);

        TxtHint.Text = isCustomActive
            ? "Tippen: in Originalgröße platzieren · Ziehen: Größe wählen"
            : "Ziehen zum Zeichnen · Umschalt: gerade/quadratisch";
    }

    private void RebuildGrid()
    {
        CardsHost.Children.Clear();
        CardsHost.RowDefinitions.Clear();
        CardsHost.ColumnDefinitions.Clear();

        if (_shapes.Count == 0)
        {
            CardsHost.Children.Add(BuildEmptyState(_darkMode));
            return;
        }

        float dpiScale = GetRasterizationScale();

        var grid = new Grid
        {
            ColumnSpacing = 4,
            RowSpacing = 4
        };

        for (int c = 0; c < Columns; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        int rows = (_shapes.Count + Columns - 1) / Columns;
        for (int r = 0; r < rows; r++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (int i = 0; i < _shapes.Count; i++)
        {
            CustomShapeTemplate tpl = _shapes[i];
            bool selected = string.Equals(_activeShapeKey, tpl.ShapeSelectionKey, StringComparison.Ordinal);
            FrameworkElement card = BuildShapeCard(tpl, selected, dpiScale, _darkMode);
            Grid.SetRow(card, i / Columns);
            Grid.SetColumn(card, i % Columns);
            grid.Children.Add(card);
        }

        CardsHost.Children.Add(grid);
    }

    private FrameworkElement BuildShapeCard(CustomShapeTemplate template, bool isSelected, float dpiScale, bool dark)
    {
        var cell = new Grid();

        // Preview frame (60x60 rounded box with paper background & border/accent ring)
        var previewImage = new Image
        {
            Width = PreviewSizeDip,
            Height = PreviewSizeDip,
            Stretch = Stretch.Uniform,
            Source = RenderPreviewBitmap(template, PreviewSizeDip, dpiScale, dark)
        };

        var thumbFrame = new Border
        {
            Width = 60,
            Height = 60,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(1),
            Background = new SolidColorBrush(AppPalette.PaperColor(dark)),
            BorderBrush = new SolidColorBrush(isSelected ? AccentColor(dark) : BorderColor(dark)),
            BorderThickness = new Thickness(isSelected ? 2 : 1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = previewImage
        };

        var nameText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(template.Name) ? "Form" : template.Name,
            FontSize = 12.5,
            FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = new SolidColorBrush(isSelected ? AccentColor(dark) : TextColor(dark)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            TextAlignment = Microsoft.UI.Xaml.TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var stack = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        stack.Children.Add(thumbFrame);
        stack.Children.Add(nameText);

        var pickBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(6, 9, 6, 8),
            CornerRadius = new CornerRadius(11),
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(isSelected ? AccentSoftColor(dark) : Color.FromArgb(0, 0, 0, 0)),
            Content = stack
        };
        ToolTipService.SetToolTip(pickBtn, template.Name);
        pickBtn.PointerEntered += (_, _) =>
        {
            if (!isSelected)
            {
                pickBtn.Background = new SolidColorBrush(HoverColor(dark));
                thumbFrame.BorderBrush = new SolidColorBrush(AccentColor(dark));
            }
        };
        pickBtn.PointerExited += (_, _) =>
        {
            if (!isSelected)
            {
                pickBtn.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
                thumbFrame.BorderBrush = new SolidColorBrush(BorderColor(dark));
            }
        };
        pickBtn.Click += (_, _) =>
        {
            if (_updatingUi) return;
            ShapeSelected?.Invoke(template);
        };

        // Top-right ✕ delete button (isolated hit-testing so clicks/taps never leak to pickBtn)
        var delIcon = CreateCrossIcon(MutedColor(dark));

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
            Margin = new Thickness(0, 2, 4, 0),
            Background = new SolidColorBrush(PanelColor(dark)),
            BorderBrush = new SolidColorBrush(BorderColor(dark)),
            BorderThickness = new Thickness(1),
            Opacity = 0.88,
            Content = delIcon
        };
        ToolTipService.SetToolTip(delBtn, "Form löschen");
        delBtn.PointerEntered += (_, _) =>
        {
            delBtn.Opacity = 1.0;
            delBtn.BorderBrush = new SolidColorBrush(DangerColor(dark));
            delIcon.Stroke = new SolidColorBrush(DangerColor(dark));
        };
        delBtn.PointerExited += (_, _) =>
        {
            delBtn.Opacity = 0.88;
            delBtn.BorderBrush = new SolidColorBrush(BorderColor(dark));
            delIcon.Stroke = new SolidColorBrush(MutedColor(dark));
        };
        delBtn.PointerPressed += (_, args) => args.Handled = true;
        delBtn.Tapped += (_, args) => args.Handled = true;
        delBtn.Click += (_, _) =>
        {
            if (_updatingUi) return;
            ShapeDeleted?.Invoke(template);
        };

        cell.Children.Add(pickBtn);
        cell.Children.Add(delBtn);
        return cell;
    }

    private FrameworkElement BuildEmptyState(bool dark)
    {
        var outer = new Grid
        {
            Margin = new Thickness(2, 0, 2, 0)
        };

        var dashBorder = new Rectangle
        {
            RadiusX = 12,
            RadiusY = 12,
            Stroke = new SolidColorBrush(DashColor(dark)),
            StrokeThickness = 1.5,
            StrokeDashArray = new DoubleCollection { 4, 3 },
            Fill = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            IsHitTestVisible = false
        };

        var contentGrid = new Grid
        {
            Padding = new Thickness(14, 12, 14, 12),
            ColumnSpacing = 12
        };
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Circular lasso icon badge
        var iconCircle = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(17),
            Background = new SolidColorBrush(AccentSoftColor(dark)),
            VerticalAlignment = VerticalAlignment.Center
        };

        var lassoCanvas = new Canvas { Width = 20, Height = 20 };
        var lassoEllipse = new Ellipse
        {
            Width = 15,
            Height = 10,
            Stroke = new SolidColorBrush(AccentColor(dark)),
            StrokeThickness = 1.7,
            StrokeDashArray = new DoubleCollection { 2.2, 2.0 }
        };
        Canvas.SetLeft(lassoEllipse, 2.5);
        Canvas.SetTop(lassoEllipse, 3.0);
        var lassoTail = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = CreateLassoTailGeometry(),
            Stroke = new SolidColorBrush(AccentColor(dark)),
            StrokeThickness = 1.7,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        lassoCanvas.Children.Add(lassoEllipse);
        lassoCanvas.Children.Add(lassoTail);
        iconCircle.Child = lassoCanvas;

        var desc = new TextBlock
        {
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(MutedColor(dark)),
            VerticalAlignment = VerticalAlignment.Center
        };
        desc.Inlines.Add(new Run { Text = "Etwas zeichnen, mit dem Lasso markieren und „" });
        desc.Inlines.Add(new Run
        {
            Text = "Als Form speichern",
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(TextColor(dark))
        });
        desc.Inlines.Add(new Run { Text = "“ tippen." });

        Grid.SetColumn(iconCircle, 0);
        Grid.SetColumn(desc, 1);
        contentGrid.Children.Add(iconCircle);
        contentGrid.Children.Add(desc);

        outer.Children.Add(dashBorder);
        outer.Children.Add(contentGrid);
        return outer;
    }

    private static Microsoft.UI.Xaml.Shapes.Path CreateCrossIcon(Color color)
    {
        var geom = new PathGeometry();
        var fig1 = new PathFigure { StartPoint = new Point(3, 3), IsClosed = false };
        fig1.Segments.Add(new LineSegment { Point = new Point(11, 11) });
        var fig2 = new PathFigure { StartPoint = new Point(11, 3), IsClosed = false };
        fig2.Segments.Add(new LineSegment { Point = new Point(3, 11) });
        geom.Figures.Add(fig1);
        geom.Figures.Add(fig2);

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

    private static PathGeometry CreateLassoTailGeometry()
    {
        var geom = new PathGeometry();
        var fig = new PathFigure { StartPoint = new Point(6.2, 12.0), IsClosed = false };
        fig.Segments.Add(new BezierSegment
        {
            Point1 = new Point(5.2, 13.4),
            Point2 = new Point(5.7, 15.2),
            Point3 = new Point(7.5, 16.0)
        });
        geom.Figures.Add(fig);
        return geom;
    }

    private float GetRasterizationScale()
    {
        try
        {
            if (XamlRoot != null && XamlRoot.RasterizationScale > 0.1)
                return (float)XamlRoot.RasterizationScale;
        }
        catch
        {
            // Fall back to 1.0 if not yet attached to XamlRoot
        }
        return 1.0f;
    }

    // =========================================================================
    // Win2D Direct2D Vector Preview Renderer (reusable by toolbar button too!)
    // =========================================================================

    /// <summary>
    /// Renders a crisp DPI-aware Win2D Direct2D vector preview of <paramref name="template"/>
    /// into a cached <see cref="WriteableBitmap"/> (exact <c>customThumb</c> parity with <c>app.js</c>).
    /// </summary>
    public static WriteableBitmap? RenderPreviewBitmap(
        CustomShapeTemplate template,
        int sizeDip,
        float dpiScale,
        bool darkMode)
    {
        if (template == null || sizeDip <= 0)
            return null;

        float safeScale = Math.Clamp(dpiScale, 1f, 4f);
        int dpiPct = (int)MathF.Round(safeScale * 100f);
        var cacheKey = (template.Id, darkMode, dpiPct, sizeDip);

        if (s_previewCache.TryGetValue(cacheKey, out WriteableBitmap? cached))
            return cached;

        try
        {
            CanvasDevice device = CanvasDevice.GetSharedDevice();
            float dpi = 96f * safeScale;
            using var rt = new CanvasRenderTarget(device, sizeDip, sizeDip, dpi);

            using (var ds = rt.CreateDrawingSession())
            {
                ds.Clear(Color.FromArgb(0, 0, 0, 0));
                ds.Antialiasing = CanvasAntialiasing.Antialiased;
                DrawCustomTemplate(ds, device, template, sizeDip, darkMode);
            }

            int pxW = (int)rt.SizeInPixels.Width;
            int pxH = (int)rt.SizeInPixels.Height;
            if (pxW <= 0 || pxH <= 0)
                return null;

            byte[] bytes = rt.GetPixelBytes();
            var wb = new WriteableBitmap(pxW, pxH);
            using (Stream stream = wb.PixelBuffer.AsStream())
            {
                stream.Write(bytes, 0, bytes.Length);
            }
            wb.Invalidate();

            if (s_previewCache.Count > 256)
                s_previewCache.Clear();
            s_previewCache[cacheKey] = wb;
            return wb;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Draws a <see cref="CustomShapeTemplate"/> centered and uniformly scaled inside a square
    /// of side <paramref name="sizeDip"/> onto any Win2D <see cref="CanvasDrawingSession"/>.
    /// </summary>
    public static void DrawCustomTemplate(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        CustomShapeTemplate template,
        float sizeDip,
        bool darkMode)
    {
        if (template.Strokes.Count == 0 || sizeDip <= 4f)
            return;

        float w = template.Width;
        float h = template.Height;
        if (w <= 0f && h <= 0f)
        {
            var box = WorldRect.Empty;
            for (int i = 0; i < template.Strokes.Count; i++)
                box = box.Union(template.Strokes[i].ComputeGeometryBounds());
            w = box.Width;
            h = box.Height;
        }

        float room = MathF.Max(8f, sizeDip - 10f);
        float maxStrokeW = 0f;
        for (int i = 0; i < template.Strokes.Count; i++)
        {
            if (template.Strokes[i].Width > maxStrokeW)
                maxStrokeW = template.Strokes[i].Width;
        }

        float marginW = maxStrokeW * 0.8f;
        float k = MathF.Min(
            MathF.Min(room / MathF.Max(1f, w + 2f * marginW), room / MathF.Max(1f, h + 2f * marginW)),
            6f);
        if (!float.IsFinite(k) || k <= 0f)
            k = 1f;

        Matrix3x2 saved = ds.Transform;
        ds.Transform =
            Matrix3x2.CreateScale(k) *
            Matrix3x2.CreateTranslation(sizeDip * 0.5f - w * 0.5f * k, sizeDip * 0.5f - h * 0.5f * k) *
            saved;

        for (int i = 0; i < template.Strokes.Count; i++)
        {
            DrawCustomStroke(ds, creator, template.Strokes[i], k, darkMode);
        }

        ds.Transform = saved;
    }

    private static void DrawCustomStroke(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        CustomShapeStroke st,
        float previewScale,
        bool darkMode)
    {
        if (st.Points.Count == 0)
            return;

        float minVisibleW = (st.IsHighlighter ? 3f : 1.3f) / MathF.Max(previewScale, 0.01f);
        float drawW = MathF.Max(st.Width, minVisibleW);

        Color baseCol = AppPalette.ResolveColor(st.ColorKey, darkMode);
        float alpha;
        if (st.IsHighlighter)
        {
            float baseHl = AppPalette.HighlighterAlpha(darkMode);
            alpha = st.CustomOpacity.HasValue
                ? MathF.Min(1f, st.CustomOpacity.Value * baseHl / AppPalette.HighlighterAlphaLight)
                : baseHl;
        }
        else
        {
            alpha = st.CustomOpacity is > 0f and < 1f ? st.CustomOpacity.Value : 1f;
        }

        Color col = WithAlpha(baseCol, alpha);

        // 1. Optional interior fill (Solid / Hachure / Cross) for closed shape strokes
        if (st.FillStyle != ShapeFillStyle.None && !st.IsHighlighter && st.Points.Count >= 3)
        {
            DrawShapeFill(ds, creator, st.Points, st.FillStyle, baseCol, alpha, drawW);
        }

        // 2. Highlighter centerline path
        if (st.IsHighlighter)
        {
            using var hlGeo = BuildOpenPolyline(creator, st.Points, drawW, smoothQuadratic: true);
            if (hlGeo != null)
                ds.DrawGeometry(hlGeo, col, drawW, s_hlStyle);
            return;
        }

        // 3. Dashed / dotted contours
        if (st.DashStyle != StrokeDashStyle.Solid)
        {
            using var lineGeo = BuildOpenPolyline(creator, st.Points, drawW, smoothQuadratic: false);
            if (lineGeo != null)
            {
                CanvasStrokeStyle style = st.DashStyle == StrokeDashStyle.Dot ? s_dotStyle : s_dashStyle;
                ds.DrawGeometry(lineGeo, col, drawW, style);
            }
        }
        else
        {
            // Variable-width solid pen stroke
            using var penGeo = BuildVariableWidthPath(creator, st.Points, drawW);
            if (penGeo != null)
                ds.FillGeometry(penGeo, col);
        }

        // 4. Optional filled sub-ranges (e.g., spearhead arrowheads)
        if (st.FilledRanges is { Count: > 0 })
        {
            for (int r = 0; r < st.FilledRanges.Count; r++)
            {
                PointRange range = st.FilledRanges[r];
                if (!range.IsValid(st.Points.Count))
                    continue;

                using var pb = new CanvasPathBuilder(creator);
                pb.BeginFigure(st.Points[range.Start].X, st.Points[range.Start].Y);
                for (int idx = range.Start + 1; idx <= range.End; idx++)
                    pb.AddLine(st.Points[idx].X, st.Points[idx].Y);
                pb.EndFigure(CanvasFigureLoop.Closed);
                using var fillGeo = CanvasGeometry.CreatePath(pb);
                ds.FillGeometry(fillGeo, col);
            }
        }
    }

    private static void DrawShapeFill(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        IReadOnlyList<StrokePoint> pts,
        ShapeFillStyle fillStyle,
        Color baseColor,
        float strokeAlpha,
        float strokeW)
    {
        using var pb = new CanvasPathBuilder(creator);
        pb.BeginFigure(pts[0].X, pts[0].Y);
        for (int i = 1; i < pts.Count; i++)
            pb.AddLine(pts[i].X, pts[i].Y);
        pb.EndFigure(CanvasFigureLoop.Closed);

        using var clipGeo = CanvasGeometry.CreatePath(pb);

        if (fillStyle == ShapeFillStyle.Solid)
        {
            ds.FillGeometry(clipGeo, WithAlpha(baseColor, strokeAlpha * AppPalette.ShapeSolidFillAlpha));
            return;
        }

        // Hachure or Cross-hatch clipped to interior polygon
        float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
        for (int i = 0; i < pts.Count; i++)
        {
            if (pts[i].X < minX) minX = pts[i].X;
            if (pts[i].Y < minY) minY = pts[i].Y;
            if (pts[i].X > maxX) maxX = pts[i].X;
            if (pts[i].Y > maxY) maxY = pts[i].Y;
        }

        float gap = MathF.Max(8f, strokeW * 3.5f);
        float hatchW = MathF.Max(0.75f, strokeW * 0.55f);
        float diag = (maxY - minY) + (maxX - minX);
        Color hatchCol = WithAlpha(baseColor, strokeAlpha * 0.72f);

        using (ds.CreateLayer(1f, clipGeo))
        {
            for (float d = -diag; d <= diag; d += gap)
            {
                ds.DrawLine(minX + d, maxY, minX + d + (maxY - minY), minY, hatchCol, hatchW, s_roundStyle);
            }

            if (fillStyle == ShapeFillStyle.Cross)
            {
                for (float d = -diag; d <= diag; d += gap)
                {
                    ds.DrawLine(minX + d, minY, minX + d + (maxY - minY), maxY, hatchCol, hatchW, s_roundStyle);
                }
            }
        }
    }

    private static CanvasGeometry? BuildOpenPolyline(
        ICanvasResourceCreator creator,
        IReadOnlyList<StrokePoint> pts,
        float width,
        bool smoothQuadratic)
    {
        if (pts.Count == 0) return null;

        using var pb = new CanvasPathBuilder(creator);
        if (pts.Count == 1)
        {
            float half = MathF.Max(width * 0.5f, 0.5f);
            pb.BeginFigure(pts[0].X - half, pts[0].Y, CanvasFigureFill.DoesNotAffectFills);
            pb.AddLine(pts[0].X + half, pts[0].Y);
            pb.EndFigure(CanvasFigureLoop.Open);
            return CanvasGeometry.CreatePath(pb);
        }

        pb.BeginFigure(pts[0].X, pts[0].Y, CanvasFigureFill.DoesNotAffectFills);
        if (smoothQuadratic && pts.Count >= 3)
        {
            for (int i = 1; i < pts.Count - 1; i++)
            {
                float mx = (pts[i].X + pts[i + 1].X) * 0.5f;
                float my = (pts[i].Y + pts[i + 1].Y) * 0.5f;
                pb.AddQuadraticBezier(new Vector2(pts[i].X, pts[i].Y), new Vector2(mx, my));
            }
            pb.AddLine(pts[^1].X, pts[^1].Y);
        }
        else
        {
            for (int i = 1; i < pts.Count; i++)
                pb.AddLine(pts[i].X, pts[i].Y);
        }

        pb.EndFigure(CanvasFigureLoop.Open);
        return CanvasGeometry.CreatePath(pb);
    }

    private static CanvasGeometry? BuildVariableWidthPath(
        ICanvasResourceCreator creator,
        IReadOnlyList<StrokePoint> pts,
        float width)
    {
        if (pts.Count == 0) return null;

        static float Radius(float p, float w) => MathF.Max(0.15f, w * 0.5f * (0.45f + Math.Clamp(p, 0.05f, 1f) * 1.1f));

        if (pts.Count == 1)
            return CanvasGeometry.CreateCircle(creator, pts[0].X, pts[0].Y, Radius(pts[0].Pressure, width));

        using var pb = new CanvasPathBuilder(creator);
        pb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);

        for (int i = 1; i < pts.Count; i++)
        {
            StrokePoint p0 = pts[i - 1];
            StrokePoint p1 = pts[i];
            float dx = p1.X - p0.X;
            float dy = p1.Y - p0.Y;
            float len = MathF.Sqrt(dx * dx + dy * dy);
            if (len <= 0.01f) continue;

            float nx = -dy / len;
            float ny = dx / len;
            float r0 = Radius(p0.Pressure, width);
            float r1 = Radius(p1.Pressure, width);

            pb.BeginFigure(p0.X + nx * r0, p0.Y + ny * r0);
            pb.AddLine(p0.X - nx * r0, p0.Y - ny * r0);
            pb.AddLine(p1.X - nx * r1, p1.Y - ny * r1);
            pb.AddLine(p1.X + nx * r1, p1.Y + ny * r1);
            pb.EndFigure(CanvasFigureLoop.Closed);

            AddCircle(pb, p0.X, p0.Y, r0);
        }

        StrokePoint last = pts[^1];
        AddCircle(pb, last.X, last.Y, Radius(last.Pressure, width));
        return CanvasGeometry.CreatePath(pb);
    }

    private static void AddCircle(CanvasPathBuilder pb, float cx, float cy, float r)
    {
        pb.BeginFigure(cx + r, cy);
        pb.AddArc(new Vector2(cx - r, cy), r, r, 0f, CanvasSweepDirection.Clockwise, CanvasArcSize.Small);
        pb.AddArc(new Vector2(cx + r, cy), r, r, 0f, CanvasSweepDirection.Clockwise, CanvasArcSize.Small);
        pb.EndFigure(CanvasFigureLoop.Closed);
    }

    private static Color WithAlpha(Color color, float alpha)
    {
        byte a = (byte)Math.Clamp((int)MathF.Round(color.A * Math.Clamp(alpha, 0f, 1f)), 0, 255);
        return Color.FromArgb(a, color.R, color.G, color.B);
    }

    // Theme tokens matching NoteApp v1.6.4 (app.src.html :root / html.dark)
    private static Color PanelColor(bool dark) => dark ? Color.FromArgb(255, 0x23, 0x24, 0x27) : Color.FromArgb(255, 0xFF, 0xFF, 0xFF);
    private static Color TextColor(bool dark) => dark ? Color.FromArgb(255, 0xEC, 0xEC, 0xEC) : Color.FromArgb(255, 0x1D, 0x1D, 0x1F);
    private static Color MutedColor(bool dark) => dark ? Color.FromArgb(255, 0x9A, 0x9A, 0xA0) : Color.FromArgb(255, 0x6B, 0x6B, 0x70);
    private static Color BorderColor(bool dark) => dark ? Color.FromArgb(255, 0x36, 0x38, 0x3C) : Color.FromArgb(255, 0xE0, 0xE0, 0xDC);
    private static Color DashColor(bool dark) => dark ? Color.FromArgb(255, 0x44, 0x46, 0x4C) : Color.FromArgb(255, 0xCF, 0xCF, 0xC8);
    private static Color AccentColor(bool dark) => dark ? Color.FromArgb(255, 0x6B, 0x97, 0xFF) : Color.FromArgb(255, 0x2F, 0x6F, 0xED);
    private static Color AccentSoftColor(bool dark) => dark ? Color.FromArgb(255, 0x2A, 0x35, 0x50) : Color.FromArgb(255, 0xE6, 0xEE, 0xFE);
    private static Color HoverColor(bool dark) => dark ? Color.FromArgb(255, 0x2F, 0x31, 0x35) : Color.FromArgb(255, 0xEC, 0xEC, 0xEA);
    private static Color DangerColor(bool dark) => dark ? Color.FromArgb(255, 0xFF, 0x6B, 0x5E) : Color.FromArgb(255, 0xD9, 0x30, 0x25);
}

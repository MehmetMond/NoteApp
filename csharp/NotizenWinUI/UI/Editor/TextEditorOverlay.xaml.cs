using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using NotizenWinUI.Engine;
using NotizenWinUI.Models;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.ViewManagement;

namespace NotizenWinUI.UI.Editor;

/// <summary>
/// Inline rich-text editor overlay (<c>#txEd</c> + <c>#txBar</c> + <c>#txGrip</c> + <c>#txMove</c>)
/// positioned directly over the canvas matching <see cref="TextItem"/> world geometry.
/// Faithfully converts between <see cref="TextItem.Runs"/> and WinUI 3 <see cref="RichEditBox"/>.
/// </summary>
public sealed partial class TextEditorOverlay : UserControl
{
    private bool _updatingUi = true;
    private bool _darkMode;
    private bool _isOpen;
    private bool _isNew;
    private bool _wasModified;

    private TextItem? _workingItem;
    private ViewState _view = new();
    private DocumentState? _doc;

    // Resize grip (#txGrip) drag state
    private bool _draggingGrip;
    private uint _gripPointerId;
    private double _gripStartClientX;
    private float _gripStartWidth;

    // Move triangle (#txMove) drag state
    private bool _draggingMove;
    private uint _movePointerId;
    private double _moveStartClientX;
    private double _moveStartClientY;
    private float _moveStartWorldX;
    private float _moveStartWorldY;

    private Storyboard? _barStoryboard;

    /// <summary>
    /// Raised when editing finishes (Esc, ✓, Delete, or click outside).
    /// Second parameter is <c>true</c> if the text is empty or was explicitly deleted.
    /// </summary>
    public event Action<TextItem, bool>? TextCommitted;

    /// <summary>Raised when text content, style, width, or position changes during editing.</summary>
    public event Action<TextItem>? TextChangedLive;

    /// <summary>True while a <see cref="TextItem"/> is actively being edited.</summary>
    public bool IsOpen => _isOpen;

    /// <summary>ID of the item currently being edited (for hiding its canvas rendering while live).</summary>
    public string? EditingItemId => _isOpen ? _workingItem?.Id : null;

    /// <summary>Working copy of the item currently being edited.</summary>
    public TextItem? ActiveItem => _isOpen ? _workingItem : null;

    /// <summary>True if the user changed any text, formatting, width, or position since <see cref="Open"/>.</summary>
    public bool WasModified => _wasModified;

    /// <summary>True if the currently open text item is newly created (not yet committed to the page).</summary>
    public bool IsNewItem => _isNew;

    /// <summary>Top toolbar clearance in DIPs so <c>#txBar</c> never overlaps the main toolbar.</summary>
    public double TopSafeInset { get; set; } = 66.0;

    public TextEditorOverlay()
    {
        _updatingUi = true;
        InitializeComponent();
        PopulateFonts();
        PopulateColorSwatches(false);
        ApplyThemeInternal(false);
        AttachToolbarHoverEffects();
        _updatingUi = false;
    }

    /// <summary>
    /// Opens the inline rich-text editor positioned directly over <paramref name="item"/>.
    /// Commits any previously open text edit first.
    /// </summary>
    public void Open(TextItem item, ViewState view, DocumentState doc, bool isNew)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(doc);

        if (_isOpen)
            CommitAndClose();

        _workingItem = (TextItem)item.DeepClone();
        _view = view.Clone();
        _doc = doc;
        _isNew = isNew;
        _wasModified = isNew;
        _darkMode = doc.DarkMode;
        _isOpen = true;

        _updatingUi = true;
        try
        {
            ApplyThemeInternal(_darkMode);
            PopulateColorSwatches(_darkMode);
            LoadRunsIntoRichEdit(_workingItem);
            SyncToolbarFromItem();
            ApplyEditorLayout();
            RootOverlay.Visibility = Visibility.Visible;
        }
        finally
        {
            _updatingUi = false;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isOpen) return;
            PlaceChrome();
            PlayFormatBarPopIn();
            EditorBox.Focus(FocusState.Programmatic);
            // Place caret at the end of the text
            EditorBox.Document.GetText(TextGetOptions.None, out string raw);
            int end = Math.Max(0, raw.Length - 1);
            EditorBox.Document.Selection.SetRange(end, end);
            SyncSelectionFormattingButtons();
        });
    }

    /// <summary>
    /// Repositions and rescales the live editor, grips, and toolbar when the viewport zooms or pans.
    /// </summary>
    public void UpdateTransform(ViewState view)
    {
        ArgumentNullException.ThrowIfNull(view);
        _view = view.Clone();
        if (!_isOpen || _workingItem == null)
            return;

        _updatingUi = true;
        try
        {
            ApplyEditorLayout();
            ApplyTypographyToDocument(_workingItem);
        }
        finally
        {
            _updatingUi = false;
        }
    }

    /// <summary>
    /// Extracts all formatted runs, measures final DirectWrite height, closes the overlay,
    /// and raises <see cref="TextCommitted"/>.
    /// </summary>
    public void CommitAndClose()
    {
        if (!_isOpen || _workingItem == null)
            return;

        TextItem item = _workingItem;
        SyncModelFromEditor(item);

        bool isEmpty = item.IsEmpty;
        CloseInternal();
        TextCommitted?.Invoke(item, isEmpty);
    }

    /// <summary>
    /// Deletes the active text item, closes the overlay, and raises <see cref="TextCommitted"/>
    /// with <c>isEmptyOrDeleted = true</c>.
    /// </summary>
    public void DeleteAndClose()
    {
        if (!_isOpen || _workingItem == null)
            return;

        TextItem item = _workingItem;
        CloseInternal();
        TextCommitted?.Invoke(item, true);
    }

    /// <summary>Updates overlay chrome and text rendering colors for Dark or Light mode.</summary>
    public void ApplyTheme(bool darkMode)
    {
        _darkMode = darkMode;
        _updatingUi = true;
        try
        {
            ApplyThemeInternal(darkMode);
            PopulateColorSwatches(darkMode);
            if (_isOpen && _workingItem != null)
            {
                // Preserve exact current runs, then re-apply colors resolved for the new theme
                SyncModelFromEditor(_workingItem);
                LoadRunsIntoRichEdit(_workingItem);
                ApplyEditorLayout();
            }
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private void CloseInternal()
    {
        _isOpen = false;
        _draggingGrip = false;
        _draggingMove = false;
        _workingItem = null;
        ProtectedCursor = null;
        _barStoryboard?.Stop();
        _barStoryboard = null;
        ResizeGrip.Opacity = 0.55;
        MoveTriangle.Opacity = 0.72;
        MoveTriangleScale.ScaleX = 1.0;
        MoveTriangleScale.ScaleY = 1.0;

        _updatingUi = true;
        try
        {
            RootOverlay.Visibility = Visibility.Collapsed;
            EditorBox.Document.SetText(TextSetOptions.None, string.Empty);
        }
        finally
        {
            _updatingUi = false;
        }
    }

    // =========================================================================
    // Initialization & Theme Styling
    // =========================================================================

    private void PopulateFonts()
    {
        FontCombo.Items.Clear();
        foreach (TextFontDescriptor desc in AppPalette.TextFonts)
        {
            FontCombo.Items.Add(new ComboBoxItem
            {
                Content = desc.DisplayName,
                Tag = desc.Family,
                FontFamily = new FontFamily(desc.PrimaryFontName),
                FontSize = 14
            });
        }
        if (FontCombo.Items.Count > 0)
            FontCombo.SelectedIndex = 0;
    }

    private void PopulateColorSwatches(bool dark)
    {
        ColorsPanel.Children.Clear();
        Color panelCol = PanelColor(dark);
        Color borderCol = BorderColor(dark);

        foreach (string colorKey in AppPalette.Palette)
        {
            Color resolved = AppPalette.ResolveColor(colorKey, dark);
            string tip = string.Equals(colorKey, "ink", StringComparison.Ordinal) ? "Schwarz / Weiß" : colorKey;

            var swatch = new Button
            {
                Width = 24,
                Height = 24,
                MinWidth = 24,
                MinHeight = 24,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(resolved),
                BorderBrush = new SolidColorBrush(panelCol),
                BorderThickness = new Thickness(2),
                AllowFocusOnInteraction = false,
                Tag = colorKey
            };

            // Outer 1px ring matching #txBar .txc
            var ring = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(13),
                BorderBrush = new SolidColorBrush(borderCol),
                BorderThickness = new Thickness(1),
                Child = swatch
            };

            ToolTipService.SetToolTip(swatch, tip);
            string capturedKey = colorKey;
            swatch.Click += (_, _) => OnColorSwatchClicked(capturedKey);
            ColorsPanel.Children.Add(ring);
        }
    }

    private void ApplyThemeInternal(bool dark)
    {
        ElementTheme theme = dark ? ElementTheme.Dark : ElementTheme.Light;
        RootOverlay.RequestedTheme = theme;
        EditorBox.RequestedTheme = theme;
        FormatBar.RequestedTheme = theme;

        Color accent = AccentColor(dark);
        Color panel = PanelColor(dark);
        Color border = BorderColor(dark);
        Color text = TextColor(dark);

        OutlineRect.Stroke = new SolidColorBrush(accent);
        ResizeGrip.Background = new SolidColorBrush(accent);
        MoveTriangle.Fill = new SolidColorBrush(accent);
        EditorBox.SelectionHighlightColor = new SolidColorBrush(accent);

        FormatBar.Background = new SolidColorBrush(panel);
        FormatBar.BorderBrush = new SolidColorBrush(border);

        var sepBrush = new SolidColorBrush(border);
        Sep1.Background = sepBrush;
        Sep2.Background = sepBrush;
        Sep3.Background = sepBrush;
        Sep4.Background = sepBrush;

        var fgBrush = new SolidColorBrush(text);
        TxtSizeValue.Foreground = fgBrush;
        BtnSizeMinus.Foreground = fgBrush;
        BtnSizePlus.Foreground = fgBrush;
        BtnBold.Foreground = fgBrush;
        BtnItalic.Foreground = fgBrush;
        BtnUnderline.Foreground = fgBrush;
        BtnStrike.Foreground = fgBrush;
        BtnAlignLeft.Foreground = fgBrush;
        BtnAlignCenter.Foreground = fgBrush;
        BtnAlignRight.Foreground = fgBrush;
        BtnDelete.Foreground = fgBrush;
        BtnDone.Foreground = fgBrush;

        SyncSelectionFormattingButtons();
        SyncAlignmentButtons();
    }

    // =========================================================================
    // Layout & Positioning (#txEd, #txGrip, #txMove, #txBar)
    // =========================================================================

    private void ApplyEditorLayout()
    {
        if (_workingItem == null) return;

        float z = MathF.Max(_view.Zoom, ViewState.MinZoom);
        Vector2 screen = _view.WorldToScreen(_workingItem.X, _workingItem.Y);
        float screenW = MathF.Max(40f, _workingItem.Width * z);
        float screenFs = Math.Clamp(_workingItem.FontSize * z, 4f, 400f);

        Canvas.SetLeft(EditorFrame, screen.X);
        Canvas.SetTop(EditorFrame, screen.Y);
        EditorFrame.Width = screenW;
        EditorBox.Width = screenW;
        EditorBox.FontSize = screenFs;
        EditorBox.FontFamily = new FontFamily(TextEngine.ResolveFontFamilyName(_workingItem.FontFamily));
        Color baseColor = AppPalette.ResolveColor(_workingItem.ColorKey, _darkMode);
        var fgBrush = new SolidColorBrush(baseColor);
        EditorBox.Foreground = fgBrush;
        EditorBox.Resources["TextControlForeground"] = fgBrush;
        EditorBox.Resources["TextControlForegroundPointerOver"] = fgBrush;
        EditorBox.Resources["TextControlForegroundFocused"] = fgBrush;
        EditorBox.TextAlignment = ToXamlAlignment(_workingItem.Alignment);

        SchedulePlaceChrome();
    }

    private void SchedulePlaceChrome()
    {
        if (!_isOpen) return;
        PlaceChrome();
        DispatcherQueue.TryEnqueue(PlaceChrome);
    }

    private void PlaceChrome()
    {
        if (!_isOpen || _workingItem == null) return;

        double left = Canvas.GetLeft(EditorFrame);
        double top = Canvas.GetTop(EditorFrame);
        double edW = EditorFrame.ActualWidth > 1 ? EditorFrame.ActualWidth : EditorFrame.Width;
        double edH = EditorFrame.ActualHeight > 1
            ? EditorFrame.ActualHeight
            : Math.Max(20.0, _workingItem.FontSize * _view.Zoom * AppPalette.TextLineHeightMultiplier);

        double right = left + edW;
        double bottom = top + edH;

        // Right-edge width grip (#txGrip)
        Canvas.SetLeft(ResizeGrip, right + 4);
        Canvas.SetTop(ResizeGrip, top);
        ResizeGrip.Height = Math.Max(16.0, edH - 12.0);

        // Bottom-right move triangle (#txMove)
        Canvas.SetLeft(MoveHandle, right - 4);
        Canvas.SetTop(MoveHandle, bottom - 8);

        // Formatting bar (#txBar): prefer above editor; flip below if blocked by top toolbar
        double hostW = RootOverlay.ActualWidth > 0 ? RootOverlay.ActualWidth : 1200;
        double hostH = RootOverlay.ActualHeight > 0 ? RootOverlay.ActualHeight : 800;

        if (FormatBar.ActualWidth <= 0 || FormatBar.ActualHeight <= 0)
            FormatBar.Measure(new Size(Math.Max(200, hostW - 16), hostH));

        double barW = FormatBar.ActualWidth > 0 ? FormatBar.ActualWidth : FormatBar.DesiredSize.Width;
        double barH = FormatBar.ActualHeight > 0 ? FormatBar.ActualHeight : FormatBar.DesiredSize.Height;

        double barY = top - barH - 14.0;
        if (barY < TopSafeInset)
            barY = bottom + 14.0;
        if (barY + barH > hostH - 6.0)
            barY = Math.Max(TopSafeInset, hostH - 6.0 - barH);

        double barX = Math.Clamp(left, 8.0, Math.Max(8.0, hostW - barW - 8.0));
        Canvas.SetLeft(FormatBar, barX);
        Canvas.SetTop(FormatBar, barY);
    }

    // =========================================================================
    // RichEditBox <-> List<TextRun> Faithful Conversion
    // =========================================================================

    private void LoadRunsIntoRichEdit(TextItem item)
    {
        RichEditTextDocument doc = EditorBox.Document;
        float fontSizeDip = Math.Clamp(item.FontSize * MathF.Max(_view.Zoom, ViewState.MinZoom), 4f, 400f);
        float fontSizePt = fontSizeDip * 0.75f;
        string fontName = TextEngine.ResolveFontFamilyName(item.FontFamily);
        Color baseColor = AppPalette.ResolveColor(item.ColorKey, _darkMode);

        doc.SetText(TextSetOptions.None, string.Empty);

        // Configure defaults so typing into an empty editor immediately matches item style
        ITextCharacterFormat defChar = doc.GetDefaultCharacterFormat();
        defChar.Name = fontName;
        defChar.Size = fontSizePt;
        defChar.Bold = FormatEffect.Off;
        defChar.Italic = FormatEffect.Off;
        defChar.Underline = UnderlineType.None;
        defChar.Strikethrough = FormatEffect.Off;
        defChar.ForegroundColor = baseColor;
        doc.SetDefaultCharacterFormat(defChar);

        ITextParagraphFormat defPara = doc.GetDefaultParagraphFormat();
        defPara.Alignment = ToRichParagraphAlignment(item.Alignment);
        defPara.SetLineSpacing(LineSpacingRule.Exactly, MathF.Max(6f, fontSizePt * AppPalette.TextLineHeightMultiplier));
        defPara.SpaceBefore = 0f;
        defPara.SpaceAfter = 0f;
        doc.SetDefaultParagraphFormat(defPara);

        int pos = 0;
        for (int i = 0; i < item.Runs.Count; i++)
        {
            TextRun run = item.Runs[i];
            if (string.IsNullOrEmpty(run.Text))
                continue;

            string text = run.Text.Replace("\r\n", "\r").Replace("\n", "\r");
            ITextRange insertRange = doc.GetRange(pos, pos);
            insertRange.SetText(TextSetOptions.None, text);

            int endPos = pos + text.Length;
            ITextRange fmtRange = doc.GetRange(pos, endPos);
            ITextCharacterFormat cf = fmtRange.CharacterFormat;
            cf.Name = fontName;
            cf.Size = fontSizePt;
            cf.Bold = run.Bold ? FormatEffect.On : FormatEffect.Off;
            cf.Italic = run.Italic ? FormatEffect.On : FormatEffect.Off;
            cf.Underline = run.Underline ? UnderlineType.Single : UnderlineType.None;
            cf.Strikethrough = run.Strikethrough ? FormatEffect.On : FormatEffect.Off;
            cf.ForegroundColor = AppPalette.ResolveColor(run.ColorKey ?? item.ColorKey, _darkMode);

            pos = endPos;
        }

        // Ensure paragraph alignment & line spacing apply to every paragraph in the document
        ITextRange full = doc.GetRange(0, Math.Max(pos + 1, 1));
        ITextParagraphFormat pf = full.ParagraphFormat;
        pf.Alignment = ToRichParagraphAlignment(item.Alignment);
        pf.SetLineSpacing(LineSpacingRule.Exactly, MathF.Max(6f, fontSizePt * AppPalette.TextLineHeightMultiplier));
        pf.SpaceBefore = 0f;
        pf.SpaceAfter = 0f;
    }

    private void ApplyTypographyToDocument(TextItem item)
    {
        RichEditTextDocument doc = EditorBox.Document;
        float fontSizeDip = Math.Clamp(item.FontSize * MathF.Max(_view.Zoom, ViewState.MinZoom), 4f, 400f);
        float fontSizePt = fontSizeDip * 0.75f;
        string fontName = TextEngine.ResolveFontFamilyName(item.FontFamily);

        ITextCharacterFormat defChar = doc.GetDefaultCharacterFormat();
        defChar.Name = fontName;
        defChar.Size = fontSizePt;
        doc.SetDefaultCharacterFormat(defChar);

        ITextParagraphFormat defPara = doc.GetDefaultParagraphFormat();
        defPara.Alignment = ToRichParagraphAlignment(item.Alignment);
        defPara.SetLineSpacing(LineSpacingRule.Exactly, MathF.Max(6f, fontSizePt * AppPalette.TextLineHeightMultiplier));
        defPara.SpaceBefore = 0f;
        defPara.SpaceAfter = 0f;
        doc.SetDefaultParagraphFormat(defPara);

        doc.GetText(TextGetOptions.None, out string raw);
        int fullEnd = Math.Max(1, raw.Length);
        ITextRange all = doc.GetRange(0, fullEnd);
        all.CharacterFormat.Name = fontName;
        all.CharacterFormat.Size = fontSizePt;
        all.ParagraphFormat.Alignment = ToRichParagraphAlignment(item.Alignment);
        all.ParagraphFormat.SetLineSpacing(LineSpacingRule.Exactly, MathF.Max(6f, fontSizePt * AppPalette.TextLineHeightMultiplier));
        all.ParagraphFormat.SpaceBefore = 0f;
        all.ParagraphFormat.SpaceAfter = 0f;

        // Also update current caret typing format so newly typed text matches immediately even when empty
        ITextCharacterFormat selChar = doc.Selection.CharacterFormat;
        selChar.Name = fontName;
        selChar.Size = fontSizePt;
    }

    private List<TextRun> ExtractRunsFromRichEdit(TextItem item)
    {
        var runs = new List<TextRun>();
        RichEditTextDocument doc = EditorBox.Document;
        doc.GetText(TextGetOptions.None, out string raw);

        if (string.IsNullOrEmpty(raw))
            return runs;

        // RichEdit always appends one trailing '\r' paragraph mark
        int contentLen = raw.EndsWith('\r') ? raw.Length - 1 : raw.Length;
        if (contentLen <= 0)
            return runs;

        Color inkColor = AppPalette.ResolveColor("ink", _darkMode);
        Color baseColor = AppPalette.ResolveColor(item.ColorKey, _darkMode);

        int pos = 0;
        while (pos < contentLen)
        {
            ITextRange span = doc.GetRange(pos, pos + 1);
            try
            {
                span.Expand(TextRangeUnit.CharacterFormat);
            }
            catch
            {
                // Fallback to single character if TOM Expand throws
            }

            int start = Math.Max(pos, span.StartPosition);
            int end = Math.Min(contentLen, Math.Max(pos + 1, span.EndPosition));
            if (start > pos)
                start = pos;

            ITextRange segRange = doc.GetRange(start, end);
            segRange.GetText(TextGetOptions.None, out string segText);
            if (!string.IsNullOrEmpty(segText))
            {
                string normalized = segText.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\v', '\n');
                ITextCharacterFormat cf = segRange.CharacterFormat;

                bool bold = cf.Bold == FormatEffect.On;
                bool italic = cf.Italic == FormatEffect.On;
                bool underline = cf.Underline != UnderlineType.None && cf.Underline != UnderlineType.Undefined;
                bool strike = cf.Strikethrough == FormatEffect.On;

                Color fg = cf.ForegroundColor;
                string? colorKey = null;
                if (fg.A > 0 && !SameRgb(fg, baseColor))
                {
                    colorKey = SameRgb(fg, inkColor) ? "ink" : AppPalette.ToHex(fg);
                }

                var run = new TextRun
                {
                    Text = normalized,
                    Bold = bold,
                    Italic = italic,
                    Underline = underline,
                    Strikethrough = strike,
                    ColorKey = colorKey
                };

                if (runs.Count > 0 && runs[^1].HasSameFormatting(run))
                {
                    runs[^1].Text += run.Text;
                }
                else
                {
                    runs.Add(run);
                }
            }

            pos = end;
        }

        // Trim trailing empty lines (matching textRunsFrom in app.js)
        while (runs.Count > 0)
        {
            string trimmed = runs[^1].Text.TrimEnd('\n');
            if (trimmed.Length > 0)
            {
                runs[^1].Text = trimmed;
                break;
            }
            runs.RemoveAt(runs.Count - 1);
        }

        return runs;
    }

    private void SyncModelFromEditor(TextItem item)
    {
        item.Runs = ExtractRunsFromRichEdit(item);
        item.Height = MeasureWorldTextHeight(item);
    }

    private float MeasureWorldTextHeight(TextItem item)
    {
        float minHeight = item.FontSize * AppPalette.TextLineHeightMultiplier;
        string plain = item.PlainText;
        if (string.IsNullOrEmpty(plain))
            return minHeight;

        try
        {
            CanvasDevice device = CanvasDevice.GetSharedDevice();
            using CanvasTextLayout layout = TextEngine.CreateTextLayout(device, item, _darkMode);
            int lineCount = Math.Max(1, layout.LineMetrics?.Length ?? 1);
            float measured = lineCount * item.FontSize * AppPalette.TextLineHeightMultiplier;
            return MathF.Max(minHeight, MathF.Ceiling(measured));
        }
        catch
        {
            float z = MathF.Max(_view.Zoom, ViewState.MinZoom);
            float fallback = (float)(EditorBox.ActualHeight / z);
            return MathF.Max(minHeight, fallback);
        }
    }

    private void NotifyLiveChanged()
    {
        if (_updatingUi || !_isOpen || _workingItem == null)
            return;

        _wasModified = true;
        SyncModelFromEditor(_workingItem);
        TextChangedLive?.Invoke(_workingItem);
    }

    // =========================================================================
    // Formatting Bar Sync & Handlers
    // =========================================================================

    private void SyncToolbarFromItem()
    {
        if (_workingItem == null) return;

        for (int i = 0; i < FontCombo.Items.Count; i++)
        {
            if (FontCombo.Items[i] is ComboBoxItem cbi && cbi.Tag is TextFontFamily ff && ff == _workingItem.FontFamily)
            {
                FontCombo.SelectedIndex = i;
                break;
            }
        }

        TxtSizeValue.Text = AppPalette.FormatWidthGerman(MathF.Round(_workingItem.FontSize * 10f) / 10f);
        SyncAlignmentButtons();
        SyncSelectionFormattingButtons();
    }

    private void SyncSelectionFormattingButtons()
    {
        if (!_isOpen)
        {
            StyleToggleButton(BtnBold, false);
            StyleToggleButton(BtnItalic, false);
            StyleToggleButton(BtnUnderline, false);
            StyleToggleButton(BtnStrike, false);
            return;
        }

        ITextCharacterFormat cf = EditorBox.Document.Selection.CharacterFormat;
        StyleToggleButton(BtnBold, cf.Bold == FormatEffect.On);
        StyleToggleButton(BtnItalic, cf.Italic == FormatEffect.On);
        StyleToggleButton(BtnUnderline, cf.Underline != UnderlineType.None && cf.Underline != UnderlineType.Undefined);
        StyleToggleButton(BtnStrike, cf.Strikethrough == FormatEffect.On);
    }

    private void SyncAlignmentButtons()
    {
        Models.TextAlignment al = _workingItem?.Alignment ?? Models.TextAlignment.Left;
        StyleToggleButton(BtnAlignLeft, al == Models.TextAlignment.Left);
        StyleToggleButton(BtnAlignCenter, al == Models.TextAlignment.Center);
        StyleToggleButton(BtnAlignRight, al == Models.TextAlignment.Right);
    }

    private void StyleToggleButton(Button btn, bool active)
    {
        btn.Tag = active;
        btn.Background = new SolidColorBrush(active ? AccentSoftColor(_darkMode) : Color.FromArgb(0, 0, 0, 0));
        btn.BorderBrush = new SolidColorBrush(active ? AccentColor(_darkMode) : Color.FromArgb(0, 0, 0, 0));
        btn.Foreground = new SolidColorBrush(active ? AccentColor(_darkMode) : TextColor(_darkMode));
    }

    private void AttachToolbarHoverEffects()
    {
        Button[] actionBtns = [BtnSizeMinus, BtnSizePlus, BtnDone];
        foreach (Button b in actionBtns)
        {
            Button captured = b;
            captured.PointerEntered += (_, _) => captured.Background = new SolidColorBrush(HoverColor(_darkMode));
            captured.PointerExited += (_, _) => captured.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        }

        Button[] toggleBtns = [BtnBold, BtnItalic, BtnUnderline, BtnStrike, BtnAlignLeft, BtnAlignCenter, BtnAlignRight];
        foreach (Button b in toggleBtns)
        {
            Button captured = b;
            captured.PointerEntered += (_, _) =>
            {
                if (captured.Tag is not true)
                    captured.Background = new SolidColorBrush(HoverColor(_darkMode));
            };
            captured.PointerExited += (_, _) =>
            {
                if (captured.Tag is not true)
                    captured.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
            };
        }
    }

    private void PlayFormatBarPopIn()
    {
        _barStoryboard?.Stop();
        _barStoryboard = null;

        bool animate = true;
        try { animate = new UISettings().AnimationsEnabled; } catch { }

        if (!animate)
        {
            FormatBar.Opacity = 1.0;
            FormatBarTransform.ScaleX = 1.0;
            FormatBarTransform.ScaleY = 1.0;
            FormatBarTransform.TranslateY = 0.0;
            return;
        }

        FormatBar.Opacity = 0.0;
        FormatBarTransform.ScaleX = 0.90;
        FormatBarTransform.ScaleY = 0.90;
        FormatBarTransform.TranslateY = 4.0;

        var sb = new Storyboard();
        var scaleEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.22 };
        var fadeEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        var scaleDur = new Duration(TimeSpan.FromMilliseconds(200));
        var fadeDur = new Duration(TimeSpan.FromMilliseconds(140));

        var sx = new DoubleAnimation { From = 0.90, To = 1.0, Duration = scaleDur, EasingFunction = scaleEase };
        Storyboard.SetTarget(sx, FormatBarTransform);
        Storyboard.SetTargetProperty(sx, "ScaleX");

        var sy = new DoubleAnimation { From = 0.90, To = 1.0, Duration = scaleDur, EasingFunction = scaleEase };
        Storyboard.SetTarget(sy, FormatBarTransform);
        Storyboard.SetTargetProperty(sy, "ScaleY");

        var ty = new DoubleAnimation { From = 4.0, To = 0.0, Duration = scaleDur, EasingFunction = fadeEase };
        Storyboard.SetTarget(ty, FormatBarTransform);
        Storyboard.SetTargetProperty(ty, "TranslateY");

        var op = new DoubleAnimation { From = 0.0, To = 1.0, Duration = fadeDur, EasingFunction = fadeEase };
        Storyboard.SetTarget(op, FormatBar);
        Storyboard.SetTargetProperty(op, "Opacity");

        sb.Children.Add(sx);
        sb.Children.Add(sy);
        sb.Children.Add(ty);
        sb.Children.Add(op);
        _barStoryboard = sb;
        sb.Begin();
    }

    private void FontCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || !_isOpen || _workingItem == null) return;
        if (FontCombo.SelectedItem is not ComboBoxItem cbi || cbi.Tag is not TextFontFamily ff) return;

        _workingItem.FontFamily = ff;
        if (_doc != null)
            _doc.Settings.Text.FontFamily = ff;

        _updatingUi = true;
        try
        {
            ApplyEditorLayout();
            ApplyTypographyToDocument(_workingItem);
        }
        finally
        {
            _updatingUi = false;
        }

        NotifyLiveChanged();
        EditorBox.Focus(FocusState.Programmatic);
    }

    private void BtnSizeMinus_Click(object sender, RoutedEventArgs e) => StepFontSize(-1);
    private void BtnSizePlus_Click(object sender, RoutedEventArgs e) => StepFontSize(+1);

    private void StepFontSize(int dir)
    {
        if (_updatingUi || !_isOpen || _workingItem == null) return;

        float current = _workingItem.FontSize;
        float? next = null;
        if (dir > 0)
        {
            for (int i = 0; i < AppPalette.TextSizes.Length; i++)
            {
                if (AppPalette.TextSizes[i] > current + 0.01f)
                {
                    next = AppPalette.TextSizes[i];
                    break;
                }
            }
        }
        else
        {
            for (int i = AppPalette.TextSizes.Length - 1; i >= 0; i--)
            {
                if (AppPalette.TextSizes[i] < current - 0.01f)
                {
                    next = AppPalette.TextSizes[i];
                    break;
                }
            }
        }

        if (!next.HasValue) return;

        _workingItem.FontSize = next.Value;
        if (_doc != null)
            _doc.Settings.Text.FontSize = next.Value;

        TxtSizeValue.Text = AppPalette.FormatWidthGerman(next.Value);

        _updatingUi = true;
        try
        {
            ApplyEditorLayout();
            ApplyTypographyToDocument(_workingItem);
        }
        finally
        {
            _updatingUi = false;
        }

        NotifyLiveChanged();
    }

    private void BtnBold_Click(object sender, RoutedEventArgs e) => ToggleBold();
    private void BtnItalic_Click(object sender, RoutedEventArgs e) => ToggleItalic();
    private void BtnUnderline_Click(object sender, RoutedEventArgs e) => ToggleUnderline();
    private void BtnStrike_Click(object sender, RoutedEventArgs e) => ToggleStrikethrough();

    private void ToggleBold()
    {
        if (!_isOpen) return;
        ITextCharacterFormat cf = EditorBox.Document.Selection.CharacterFormat;
        cf.Bold = cf.Bold == FormatEffect.On ? FormatEffect.Off : FormatEffect.On;
        SyncSelectionFormattingButtons();
        NotifyLiveChanged();
    }

    private void ToggleItalic()
    {
        if (!_isOpen) return;
        ITextCharacterFormat cf = EditorBox.Document.Selection.CharacterFormat;
        cf.Italic = cf.Italic == FormatEffect.On ? FormatEffect.Off : FormatEffect.On;
        SyncSelectionFormattingButtons();
        NotifyLiveChanged();
    }

    private void ToggleUnderline()
    {
        if (!_isOpen) return;
        ITextCharacterFormat cf = EditorBox.Document.Selection.CharacterFormat;
        bool on = cf.Underline != UnderlineType.None && cf.Underline != UnderlineType.Undefined;
        cf.Underline = on ? UnderlineType.None : UnderlineType.Single;
        SyncSelectionFormattingButtons();
        NotifyLiveChanged();
    }

    private void ToggleStrikethrough()
    {
        if (!_isOpen) return;
        ITextCharacterFormat cf = EditorBox.Document.Selection.CharacterFormat;
        cf.Strikethrough = cf.Strikethrough == FormatEffect.On ? FormatEffect.Off : FormatEffect.On;
        SyncSelectionFormattingButtons();
        NotifyLiveChanged();
    }

    private void OnColorSwatchClicked(string colorKey)
    {
        if (_updatingUi || !_isOpen || _workingItem == null) return;

        Color resolved = AppPalette.ResolveColor(colorKey, _darkMode);
        ITextSelection sel = EditorBox.Document.Selection;
        sel.CharacterFormat.ForegroundColor = resolved;

        // If editor is currently empty, also adopt this color as the item's base ColorKey
        EditorBox.Document.GetText(TextGetOptions.None, out string raw);
        if (raw.Length <= 1)
        {
            _workingItem.ColorKey = colorKey;
            EditorBox.Foreground = new SolidColorBrush(resolved);
            ITextCharacterFormat defChar = EditorBox.Document.GetDefaultCharacterFormat();
            defChar.ForegroundColor = resolved;
            EditorBox.Document.SetDefaultCharacterFormat(defChar);
        }

        SyncSelectionFormattingButtons();
        NotifyLiveChanged();
    }

    private void BtnAlignLeft_Click(object sender, RoutedEventArgs e) => SetAlignment(Models.TextAlignment.Left);
    private void BtnAlignCenter_Click(object sender, RoutedEventArgs e) => SetAlignment(Models.TextAlignment.Center);
    private void BtnAlignRight_Click(object sender, RoutedEventArgs e) => SetAlignment(Models.TextAlignment.Right);

    private void SetAlignment(Models.TextAlignment alignment)
    {
        if (_updatingUi || !_isOpen || _workingItem == null) return;

        _workingItem.Alignment = alignment;
        if (_doc != null)
            _doc.Settings.Text.Alignment = alignment;

        _updatingUi = true;
        try
        {
            ApplyEditorLayout();
            ApplyTypographyToDocument(_workingItem);
            SyncAlignmentButtons();
        }
        finally
        {
            _updatingUi = false;
        }

        NotifyLiveChanged();
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e) => DeleteAndClose();
    private void BtnDone_Click(object sender, RoutedEventArgs e) => CommitAndClose();

    private void BtnDelete_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        BtnDelete.Background = new SolidColorBrush(HoverColor(_darkMode));
        BtnDelete.Foreground = new SolidColorBrush(DangerColor(_darkMode));
    }

    private void BtnDelete_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        BtnDelete.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        BtnDelete.Foreground = new SolidColorBrush(TextColor(_darkMode));
    }

    // =========================================================================
    // RichEditBox Keyboard, Paste & Text Events
    // =========================================================================

    private void EditorBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_isOpen) return;

        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            CommitAndClose();
            return;
        }

        if (e.Key == VirtualKey.Tab)
        {
            e.Handled = true;
            EditorBox.Document.Selection.TypeText("    ");
            return;
        }

        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(CoreVirtualKeyStates.Down);
        bool alt = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu)
            .HasFlag(CoreVirtualKeyStates.Down);

        if (ctrl && !alt)
        {
            switch (e.Key)
            {
                case VirtualKey.B:
                    e.Handled = true;
                    ToggleBold();
                    return;
                case VirtualKey.I:
                    e.Handled = true;
                    ToggleItalic();
                    return;
                case VirtualKey.U:
                    e.Handled = true;
                    ToggleUnderline();
                    return;
            }
        }
    }

    private async void EditorBox_Paste(object sender, TextControlPasteEventArgs e)
    {
        e.Handled = true;
        if (!_isOpen) return;

        try
        {
            DataPackageView content = Clipboard.GetContent();
            if (!content.Contains(StandardDataFormats.Text))
                return;

            string text = await content.GetTextAsync();
            if (string.IsNullOrEmpty(text) || !_isOpen)
                return;

            string plain = text.Replace("\r\n", "\r").Replace("\n", "\r");
            EditorBox.Document.Selection.SetText(TextSetOptions.None, plain);
            EditorBox.Document.Selection.Collapse(false);
            NotifyLiveChanged();
            SchedulePlaceChrome();
        }
        catch
        {
            // Ignore clipboard contention errors
        }
    }

    private void EditorBox_TextChanged(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || !_isOpen) return;
        NotifyLiveChanged();
        SchedulePlaceChrome();
    }

    private void EditorBox_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || !_isOpen) return;
        SyncSelectionFormattingButtons();
    }

    private void EditorBox_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isOpen)
            PlaceChrome();
    }

    private void FormatBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isOpen)
            PlaceChrome();
    }

    private void RootOverlay_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isOpen)
            PlaceChrome();
    }

    private void Backdrop_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_isOpen) return;
        e.Handled = true;
        CommitAndClose();
    }

    // =========================================================================
    // Right-Edge Width Grip (#txGrip) & Bottom-Right Move Handle (#txMove)
    // =========================================================================

    private void ResizeGrip_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        ResizeGrip.Opacity = 0.95;
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    }

    private void MoveHandle_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        MoveTriangle.Opacity = 1.0;
        MoveTriangleScale.ScaleX = 1.14;
        MoveTriangleScale.ScaleY = 1.14;
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
    }

    private void Handle_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingGrip)
            ResizeGrip.Opacity = 0.55;
        if (!_draggingMove)
        {
            MoveTriangle.Opacity = 0.72;
            MoveTriangleScale.ScaleX = 1.0;
            MoveTriangleScale.ScaleY = 1.0;
        }
        if (!_draggingGrip && !_draggingMove)
            ProtectedCursor = null;
    }

    private void ResizeGrip_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_isOpen || _workingItem == null) return;
        e.Handled = true;
        _draggingGrip = true;
        _gripPointerId = e.Pointer.PointerId;
        _gripStartClientX = e.GetCurrentPoint(OverlayCanvas).Position.X;
        _gripStartWidth = _workingItem.Width;
        ResizeGrip.CapturePointer(e.Pointer);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    }

    private void ResizeGrip_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingGrip || e.Pointer.PointerId != _gripPointerId || _workingItem == null)
            return;

        e.Handled = true;
        double x = e.GetCurrentPoint(OverlayCanvas).Position.X;
        float z = MathF.Max(_view.Zoom, ViewState.MinZoom);
        _workingItem.Width = MathF.Max(40f / z, _gripStartWidth + (float)(x - _gripStartClientX) / z);
        _wasModified = true;
        ApplyEditorLayout();
        NotifyLiveChanged();
    }

    private void ResizeGrip_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingGrip || e.Pointer.PointerId != _gripPointerId)
            return;

        _draggingGrip = false;
        ResizeGrip.Opacity = 0.55;
        ResizeGrip.ReleasePointerCapture(e.Pointer);
        ProtectedCursor = null;
    }

    private void MoveHandle_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_isOpen || _workingItem == null) return;
        e.Handled = true;
        _draggingMove = true;
        _movePointerId = e.Pointer.PointerId;
        Point pt = e.GetCurrentPoint(OverlayCanvas).Position;
        _moveStartClientX = pt.X;
        _moveStartClientY = pt.Y;
        _moveStartWorldX = _workingItem.X;
        _moveStartWorldY = _workingItem.Y;
        MoveHandle.CapturePointer(e.Pointer);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
    }

    private void MoveHandle_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingMove || e.Pointer.PointerId != _movePointerId || _workingItem == null)
            return;

        e.Handled = true;
        Point pt = e.GetCurrentPoint(OverlayCanvas).Position;
        float z = MathF.Max(_view.Zoom, ViewState.MinZoom);
        float wx = _moveStartWorldX + (float)(pt.X - _moveStartClientX) / z;
        float wy = _moveStartWorldY + (float)(pt.Y - _moveStartClientY) / z;

        if (_doc != null && _doc.SnapToGrid)
        {
            float step = PaperConfig.VisibleSnapStep(z, _doc.Paper.Pattern);
            if (step > 0.01f)
            {
                float ox = _doc.Paper.GridOrigin(0, wx);
                float oy = _doc.Paper.GridOrigin(1, wy);
                wx = ox + MathF.Round((wx - ox) / step) * step;
                wy = oy + MathF.Round((wy - oy) / step) * step;
            }
        }

        _workingItem.X = wx;
        _workingItem.Y = wy;
        _wasModified = true;
        ApplyEditorLayout();
        NotifyLiveChanged();
    }

    private void MoveHandle_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingMove || e.Pointer.PointerId != _movePointerId)
            return;

        _draggingMove = false;
        MoveTriangle.Opacity = 0.72;
        MoveTriangleScale.ScaleX = 1.0;
        MoveTriangleScale.ScaleY = 1.0;
        MoveHandle.ReleasePointerCapture(e.Pointer);
        ProtectedCursor = null;
    }

    // =========================================================================
    // Helpers & Theme Tokens
    // =========================================================================

    private static Microsoft.UI.Xaml.TextAlignment ToXamlAlignment(Models.TextAlignment al) => al switch
    {
        Models.TextAlignment.Center => Microsoft.UI.Xaml.TextAlignment.Center,
        Models.TextAlignment.Right => Microsoft.UI.Xaml.TextAlignment.Right,
        _ => Microsoft.UI.Xaml.TextAlignment.Left
    };

    private static ParagraphAlignment ToRichParagraphAlignment(Models.TextAlignment al) => al switch
    {
        Models.TextAlignment.Center => ParagraphAlignment.Center,
        Models.TextAlignment.Right => ParagraphAlignment.Right,
        _ => ParagraphAlignment.Left
    };

    private static bool SameRgb(Color a, Color b)
        => Math.Abs(a.R - b.R) <= 2 && Math.Abs(a.G - b.G) <= 2 && Math.Abs(a.B - b.B) <= 2;

    private static Color PanelColor(bool dark) => dark ? Color.FromArgb(255, 0x23, 0x24, 0x27) : Color.FromArgb(255, 0xFF, 0xFF, 0xFF);
    private static Color TextColor(bool dark) => dark ? Color.FromArgb(255, 0xEC, 0xEC, 0xEC) : Color.FromArgb(255, 0x1D, 0x1D, 0x1F);
    private static Color BorderColor(bool dark) => dark ? Color.FromArgb(255, 0x36, 0x38, 0x3C) : Color.FromArgb(255, 0xE0, 0xE0, 0xDC);
    private static Color AccentColor(bool dark) => dark ? Color.FromArgb(255, 0x6B, 0x97, 0xFF) : Color.FromArgb(255, 0x2F, 0x6F, 0xED);
    private static Color AccentSoftColor(bool dark) => dark ? Color.FromArgb(255, 0x2A, 0x35, 0x50) : Color.FromArgb(255, 0xE6, 0xEE, 0xFE);
    private static Color HoverColor(bool dark) => dark ? Color.FromArgb(255, 0x2F, 0x31, 0x35) : Color.FromArgb(255, 0xEC, 0xEC, 0xEA);
    private static Color DangerColor(bool dark) => dark ? Color.FromArgb(255, 0xFF, 0x6B, 0x5E) : Color.FromArgb(255, 0xD9, 0x30, 0x25);
}

using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NotizenWinUI.Models;
using NotizenWinUI.Storage;
using NotizenWinUI.UI;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace NotizenWinUI;

public sealed partial class MainWindow : Window
{
    private readonly LocalLibraryStore _store = new();
    private readonly BackupV3Service _backupService = new();
    private readonly ExportService _exportService = new();

    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _settingsSaveTimer;

    private AppWindow? _appWindow;
    private AppSettings _settings = new();
    private List<BookEntry> _books = new();
    private List<PageIndexEntry> _pages = new();
    private List<CustomShapeTemplate> _customShapes = new();

    private bool _isEditorOpen;
    private bool _isFullscreen;
    private bool _navBusy;
    private bool _isClosingConfirmed;
    private bool _disposed;

    public IntPtr WindowHandle { get; private set; }
    public bool IsFullscreen => _isFullscreen;

    public MainWindow()
    {
        InitializeComponent();

        ConfigureWindow();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2600) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            AnimationHelper.FadeOut(ShellToastBorder, slideY: 6f, durationMs: 140);
        };

        _settingsSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _settingsSaveTimer.Tick += async (_, _) =>
        {
            _settingsSaveTimer.Stop();
            await SaveSettingsSafeAsync();
        };

        _store.SaveFailed += ex =>
        {
            DispatcherQueue.TryEnqueue(() =>
                ShowToast($"Speicherfehler: {ex.Message}", 5000));
        };

        WireHomeEvents();
        WireEditorEvents();

        Closed += OnWindowClosed;

        _ = InitializeAppAsync();
    }

    private void ConfigureWindow()
    {
        try
        {
            WindowHandle = WindowNative.GetWindowHandle(this);
            WindowId winId = Win32Interop.GetWindowIdFromWindow(WindowHandle);
            _appWindow = AppWindow.GetFromWindowId(winId);
            _appWindow.Title = "Notizen";
            _appWindow.Resize(new Windows.Graphics.SizeInt32(1400, 900));
            if (_appWindow.Presenter is OverlappedPresenter op)
                op.Maximize();

            _appWindow.Closing += OnAppWindowClosing;
            ApplyTitleBarTheme(_settings.DarkMode);
        }
        catch
        {
            // Ignorieren, falls Fenster-Handle oder Presenter nicht verfügbar ist
        }
    }

    private async Task InitializeAppAsync()
    {
        try
        {
            LibrarySnapshot snapshot = await _store.InitializeAsync(createDefaultBookIfEmpty: true);
            _settings = snapshot.Settings;
            _settings.Sanitize();
            _books = snapshot.Books;
            _pages = snapshot.Pages;
            _customShapes = snapshot.CustomShapes;
            PopulateThumbnailPaths(_pages);

            EditorViewControl.InitializeServices(
                _store,
                _exportService,
                _settings,
                _customShapes,
                WindowHandle);

            ApplyTheme(_settings.DarkMode);
            HomeViewControl.BindLibrary(_books, _pages, _settings);
        }
        catch (Exception ex)
        {
            App.LogCrash("MainWindow.InitializeAppAsync", ex.Message, ex);
            ShowToast($"Bibliothek konnte nicht geladen werden: {ex.Message}", 6000);
        }
    }

    // ---------- HomeView Wiring ----------

    private void WireHomeEvents()
    {
        HomeViewControl.OpenPageRequested += page => _ = OpenPageInEditorAsync(page);
        HomeViewControl.CreateBookRequested += (name, colorKey) => _ = CreateBookAsync(name, colorKey);
        HomeViewControl.UpdateBookRequested += book => _ = UpdateBookAsync(book);
        HomeViewControl.DeleteBookRequested += book => _ = DeleteBookAsync(book);
        HomeViewControl.CreatePageRequested += (bookId, title, paper) => _ = CreateAndOpenPageAsync(bookId, title, paper);
        HomeViewControl.RenamePageRequested += (page, newTitle) => _ = RenamePageAsync(page, newTitle);
        HomeViewControl.MovePageRequested += (page, targetBookId) => _ = MovePageAsync(page, targetBookId);
        HomeViewControl.MovePageToNewBookRequested += (page, bookName, colorKey) => _ = MovePageToNewBookAsync(page, bookName, colorKey);
        HomeViewControl.DeletePageRequested += page => _ = DeletePageAsync(page);
        HomeViewControl.BackupRequested += () => _ = ExportBackupAsync();
        HomeViewControl.RestoreRequested += () => _ = ImportBackupAsync();
        HomeViewControl.ToggleDarkModeRequested += ToggleDarkMode;
    }

    // ---------- EditorView Wiring ----------

    private void WireEditorEvents()
    {
        EditorViewControl.BackRequested += () => _ = CloseEditorAndReturnHomeAsync();
        EditorViewControl.ToggleDarkModeRequested += _ => ToggleDarkMode();
        EditorViewControl.ToggleFullscreenRequested += ToggleFullscreen;
        EditorViewControl.SettingsChanged += () =>
        {
            _settings = EditorViewControl.Doc.Settings.Clone();
            ScheduleSettingsSave();
        };
        EditorViewControl.CustomShapesChanged += shapes =>
        {
            _customShapes = new List<CustomShapeTemplate>(shapes);
        };
    }

    // ---------- Navigation: Home <-> Editor ----------

    private async Task OpenPageInEditorAsync(PageIndexEntry meta)
    {
        if (_navBusy || _isEditorOpen) return;
        _navBusy = true;

        try
        {
            PageIndexEntry? fresh = await _store.GetPageIndexAsync(meta.Id);
            if (fresh == null)
            {
                ShowToast("Diese Seite gibt es nicht mehr");
                await RefreshHomeLibraryAsync();
                return;
            }

            List<CanvasItem> items = await _store.LoadPageItemsAsync(fresh.Id);
            List<ImageRecord> images = await _store.LoadImagesForPageAsync(fresh.Id, includeBytes: false);

            AnimationHelper.AnimatePageCrossfade(EditorViewControl, HomeViewControl, toEditor: true);
            _isEditorOpen = true;

            UpdateWindowTitle(fresh.Name);
            await EditorViewControl.OpenPageAsync(fresh, items, images, _settings, _customShapes);
        }
        catch (Exception ex)
        {
            App.LogCrash("OpenPageInEditorAsync", ex.Message, ex);
            _isEditorOpen = false;
            EditorViewControl.Visibility = Visibility.Collapsed;
            HomeViewControl.Visibility = Visibility.Visible;
            UpdateWindowTitle(null);
            ShowToast($"Notiz konnte nicht geöffnet werden: {ex.Message}", 5000);
        }
        finally
        {
            _navBusy = false;
        }
    }

    private async Task CloseEditorAndReturnHomeAsync()
    {
        if (_navBusy || !_isEditorOpen) return;
        if (EditorViewControl.IsBusyImporting)
        {
            ShowToast("Bitte warten, bis der Import fertig ist");
            return;
        }

        _navBusy = true;
        try
        {
            _settings = EditorViewControl.Doc.Settings.Clone();
            string? bookId = await EditorViewControl.CloseAndFlushPageAsync();
            await SaveSettingsSafeAsync();

            AnimationHelper.AnimatePageCrossfade(HomeViewControl, EditorViewControl, toEditor: false);
            _isEditorOpen = false;
            UpdateWindowTitle(null);

            await RefreshHomeLibraryAsync();
            if (!string.IsNullOrEmpty(bookId) && _books.Exists(b => string.Equals(b.Id, bookId, StringComparison.Ordinal)))
                HomeViewControl.OpenBook(bookId, animate: false);
            else
                HomeViewControl.ShowShelf(animate: false);
        }
        catch (Exception ex)
        {
            App.LogCrash("CloseEditorAndReturnHomeAsync", ex.Message, ex);
            ShowToast($"Speichern fehlgeschlagen: {ex.Message}", 6000);
        }
        finally
        {
            _navBusy = false;
        }
    }

    // ---------- Library Actions ----------

    private async Task RefreshHomeLibraryAsync()
    {
        var (books, pages) = await _store.EnsureBooksAsync();
        _books = books;
        _pages = pages;
        _customShapes = await _store.GetCustomShapesAsync();
        PopulateThumbnailPaths(_pages);
        HomeViewControl.BindLibrary(_books, _pages, _settings);
    }

    private void PopulateThumbnailPaths(List<PageIndexEntry> pages)
    {
        for (int i = 0; i < pages.Count; i++)
        {
            string? path = _store.FindExistingThumbnailPath(pages[i].Id);
            if (!string.IsNullOrEmpty(path))
                pages[i].ThumbnailDataUrl = path;
        }
    }

    private async Task CreateBookAsync(string name, string colorKey)
    {
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var book = new BookEntry
            {
                Id = IdGenerator.NewId(),
                Name = string.IsNullOrWhiteSpace(name) ? BookCoverPalette.DefaultBookName : name.Trim(),
                ColorKey = BookCoverPalette.IsValidKey(colorKey) ? colorKey : BookCoverPalette.DefaultColorKey,
                Order = _books.Count,
                CreatedMs = now,
                UpdatedMs = now
            };
            await _store.SaveBookAsync(book);
            await RefreshHomeLibraryAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"Buch konnte nicht erstellt werden: {ex.Message}", 5000);
        }
    }

    private async Task UpdateBookAsync(BookEntry book)
    {
        try
        {
            book.UpdatedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await _store.SaveBookAsync(book);
            await RefreshHomeLibraryAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"Buch konnte nicht gespeichert werden: {ex.Message}", 5000);
        }
    }

    private async Task DeleteBookAsync(BookEntry book)
    {
        if (_navBusy) return;
        _navBusy = true;
        try
        {
            await _store.DeleteBookAsync(book.Id, deletePages: true);
            await RefreshHomeLibraryAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"Löschen fehlgeschlagen: {ex.Message}", 5000);
        }
        finally
        {
            _navBusy = false;
        }
    }

    private async Task CreateAndOpenPageAsync(string bookId, string title, PaperConfig paper)
    {
        if (_navBusy || _isEditorOpen) return;
        try
        {
            _settings.LastPaper = new LastPaperPreference
            {
                Format = paper.Format,
                Orientation = paper.Orientation,
                Template = paper.Template
            };
            await _store.SaveSettingsAsync(_settings);

            PageIndexEntry created = await _store.CreatePageAsync(bookId, title, paper);
            await RefreshHomeLibraryAsync();
            await OpenPageInEditorAsync(created);
        }
        catch (Exception ex)
        {
            ShowToast($"Seite konnte nicht erstellt werden: {ex.Message}", 5000);
        }
    }

    private async Task RenamePageAsync(PageIndexEntry page, string newTitle)
    {
        try
        {
            PageIndexEntry? fresh = await _store.GetPageIndexAsync(page.Id);
            if (fresh == null) return;
            fresh.Name = string.IsNullOrWhiteSpace(newTitle) ? "Ohne Titel" : newTitle.Trim();
            fresh.UpdatedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await _store.SavePageIndexAsync(fresh);
            await RefreshHomeLibraryAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"Umbenennen fehlgeschlagen: {ex.Message}", 5000);
        }
    }

    private async Task MovePageAsync(PageIndexEntry page, string targetBookId)
    {
        try
        {
            await _store.MovePageAsync(page.Id, targetBookId);
            string bookName = _books.Find(b => string.Equals(b.Id, targetBookId, StringComparison.Ordinal))?.Name ?? "Buch";
            ShowToast($"„{page.Name}“ ist jetzt im Buch „{bookName}“");
            await RefreshHomeLibraryAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"Verschieben fehlgeschlagen: {ex.Message}", 5000);
        }
    }

    private async Task MovePageToNewBookAsync(PageIndexEntry page, string newBookName, string colorKey)
    {
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var book = new BookEntry
            {
                Id = IdGenerator.NewId(),
                Name = string.IsNullOrWhiteSpace(newBookName) ? "Neues Buch" : newBookName.Trim(),
                ColorKey = BookCoverPalette.IsValidKey(colorKey) ? colorKey : BookCoverPalette.DefaultColorKey,
                Order = _books.Count,
                CreatedMs = now,
                UpdatedMs = now
            };
            await _store.SaveBookAsync(book);
            await _store.MovePageAsync(page.Id, book.Id);
            ShowToast($"„{page.Name}“ ist jetzt im Buch „{book.Name}“");
            await RefreshHomeLibraryAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"Verschieben fehlgeschlagen: {ex.Message}", 5000);
        }
    }

    private async Task DeletePageAsync(PageIndexEntry page)
    {
        try
        {
            await _store.DeletePageAsync(page.Id);
            await RefreshHomeLibraryAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"Löschen fehlgeschlagen: {ex.Message}", 5000);
        }
    }

    // ---------- Backup v3 Export & Restore ----------

    private async Task ExportBackupAsync()
    {
        if (_navBusy) return;
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = Path.GetFileNameWithoutExtension(BackupV3Service.GetDefaultBackupFileName())
            };
            picker.FileTypeChoices.Add("Notizen-Sicherung", [".notizen"]);
            InitializeWithWindow.Initialize(picker, WindowHandle);

            var file = await picker.PickSaveFileAsync();
            if (file == null) return;

            ShowToast("Sicherung wird erstellt …", 0);
            BackupExportResult result = await _backupService.ExportToFileAsync(_store, file.Path);
            ShowToast(result.FormatGermanSummary(), 3200);
        }
        catch (Exception ex)
        {
            ShowToast($"Sicherung fehlgeschlagen: {ex.Message}", 6000);
        }
    }

    private async Task ImportBackupAsync()
    {
        if (_navBusy) return;
        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary
            };
            picker.FileTypeFilter.Add(".notizen");
            picker.FileTypeFilter.Add(".json");
            InitializeWithWindow.Initialize(picker, WindowHandle);

            var file = await picker.PickSingleFileAsync();
            if (file == null) return;

            _navBusy = true;
            ShowToast("Sicherung wird geladen …", 0);
            BackupImportSummary summary = await _backupService.ImportFromFileAsync(_store, file.Path);
            await RefreshHomeLibraryAsync();
            EditorViewControl.UpdateCustomShapes(_customShapes);

            if (summary.BooksImported > 0)
                HomeViewControl.ShowShelf(animate: false);

            ShowToast(summary.FormatGermanSummary(), 4000);
        }
        catch (Exception ex)
        {
            ShowToast($"Datei konnte nicht geladen werden: {ex.Message}", 6000);
        }
        finally
        {
            _navBusy = false;
        }
    }

    // ---------- Theme, Settings & Fullscreen ----------

    private void ToggleDarkMode()
    {
        _settings.DarkMode = !_settings.DarkMode;
        ApplyTheme(_settings.DarkMode);
        ScheduleSettingsSave();
    }

    private void ApplyTheme(bool darkMode)
    {
        RootGrid.RequestedTheme = darkMode ? ElementTheme.Dark : ElementTheme.Light;
        RootGrid.Background = new SolidColorBrush(darkMode
            ? Color.FromArgb(255, 0x15, 0x16, 0x18)
            : Color.FromArgb(255, 0xF2, 0xF2, 0xEF));

        ApplyTitleBarTheme(darkMode);
        HomeViewControl.ApplyTheme(darkMode);
        EditorViewControl.ApplyTheme(darkMode);
    }

    private void ApplyTitleBarTheme(bool darkMode)
    {
        if (_appWindow == null || !AppWindowTitleBar.IsCustomizationSupported())
            return;

        try
        {
            AppWindowTitleBar tb = _appWindow.TitleBar;
            if (darkMode)
            {
                Color bg = Color.FromArgb(255, 0x18, 0x19, 0x1C);
                Color fg = Color.FromArgb(255, 0xEC, 0xEC, 0xEC);
                Color inactiveFg = Color.FromArgb(255, 0x9A, 0x9A, 0xA0);
                Color hoverBg = Color.FromArgb(255, 0x2A, 0x2B, 0x30);
                Color pressBg = Color.FromArgb(255, 0x35, 0x37, 0x3E);

                tb.BackgroundColor = bg;
                tb.ForegroundColor = fg;
                tb.InactiveBackgroundColor = bg;
                tb.InactiveForegroundColor = inactiveFg;
                tb.ButtonBackgroundColor = bg;
                tb.ButtonForegroundColor = fg;
                tb.ButtonInactiveBackgroundColor = bg;
                tb.ButtonInactiveForegroundColor = inactiveFg;
                tb.ButtonHoverBackgroundColor = hoverBg;
                tb.ButtonHoverForegroundColor = fg;
                tb.ButtonPressedBackgroundColor = pressBg;
                tb.ButtonPressedForegroundColor = fg;
            }
            else
            {
                Color bg = Color.FromArgb(255, 0xF4, 0xF4, 0xF1);
                Color fg = Color.FromArgb(255, 0x1F, 0x1F, 0x1F);
                Color inactiveFg = Color.FromArgb(255, 0x76, 0x76, 0x76);
                Color hoverBg = Color.FromArgb(255, 0xE6, 0xE6, 0xE2);
                Color pressBg = Color.FromArgb(255, 0xD8, 0xD8, 0xD3);

                tb.BackgroundColor = bg;
                tb.ForegroundColor = fg;
                tb.InactiveBackgroundColor = bg;
                tb.InactiveForegroundColor = inactiveFg;
                tb.ButtonBackgroundColor = bg;
                tb.ButtonForegroundColor = fg;
                tb.ButtonInactiveBackgroundColor = bg;
                tb.ButtonInactiveForegroundColor = inactiveFg;
                tb.ButtonHoverBackgroundColor = hoverBg;
                tb.ButtonHoverForegroundColor = fg;
                tb.ButtonPressedBackgroundColor = pressBg;
                tb.ButtonPressedForegroundColor = fg;
            }
        }
        catch
        {
            // TitleBar customization unavailable on older OS shells
        }
    }

    private void ScheduleSettingsSave()
    {
        _settingsSaveTimer.Stop();
        _settingsSaveTimer.Start();
    }

    private async Task SaveSettingsSafeAsync()
    {
        try
        {
            await _store.SaveSettingsAsync(_settings);
        }
        catch
        {
            // Debounced settings persistence error is non-fatal
        }
    }

    public void ToggleFullscreen()
    {
        if (_appWindow == null) return;
        try
        {
            if (_isFullscreen)
            {
                _appWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
                _isFullscreen = false;
            }
            else
            {
                _appWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
                _isFullscreen = true;
            }
            EditorViewControl.SetFullscreenState(_isFullscreen);
        }
        catch (Exception ex)
        {
            ShowToast($"Vollbild nicht verfügbar: {ex.Message}", 3500);
        }
    }

    private void UpdateWindowTitle(string? pageName)
    {
        string title = string.IsNullOrWhiteSpace(pageName) ? "Notizen" : $"{pageName.Trim()} – Notizen";
        Title = title;
        if (_appWindow != null)
            _appWindow.Title = title;
    }

    private void ShowToast(string message, int durationMs = 2600)
    {
        bool wasVisible = ShellToastBorder.Visibility == Visibility.Visible;
        TxtShellToast.Text = message;
        if (!wasVisible)
            AnimationHelper.FadeIn(ShellToastBorder, slideY: 8f, durationMs: 175);
        _toastTimer.Stop();
        if (durationMs > 0)
        {
            _toastTimer.Interval = TimeSpan.FromMilliseconds(durationMs);
            _toastTimer.Start();
        }
    }

    // ---------- Keyboard Shortcuts ----------

    private void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        if (_isEditorOpen)
        {
            if (EditorViewControl.HandleKeyDown(e))
            {
                e.Handled = true;
                return;
            }

            if (e.Key == VirtualKey.Escape && _isFullscreen && !EditorViewControl.HasActiveOverlayOrSelection)
            {
                ToggleFullscreen();
                e.Handled = true;
            }
        }
        else if (e.Key == VirtualKey.Escape)
        {
            if (!string.IsNullOrEmpty(HomeViewControl.ActiveBookId))
            {
                HomeViewControl.ShowShelf(animate: true);
                e.Handled = true;
            }
            else if (_isFullscreen)
            {
                ToggleFullscreen();
                e.Handled = true;
            }
        }
    }

    private void RootGrid_KeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (_isEditorOpen)
            EditorViewControl.HandleKeyUp(e);
    }

    // ---------- Flush-on-Close & Cleanup ----------

    private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_isClosingConfirmed)
            return;

        args.Cancel = true;
        _isClosingConfirmed = true;

        try
        {
            _settingsSaveTimer.Stop();
            if (_isEditorOpen)
            {
                _settings = EditorViewControl.Doc.Settings.Clone();
                await EditorViewControl.FlushBeforeCloseAsync();
            }
            await _store.SaveSettingsAsync(_settings);
            await _store.FlushAsync();
        }
        catch (Exception ex)
        {
            App.LogCrash("OnAppWindowClosing", ex.Message, ex);
        }
        finally
        {
            Close();
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (_disposed) return;
        _disposed = true;

        _toastTimer.Stop();
        _settingsSaveTimer.Stop();
        if (_appWindow != null)
            _appWindow.Closing -= OnAppWindowClosing;

        EditorViewControl.DisposeResources();
        _store.Dispose();
    }
}

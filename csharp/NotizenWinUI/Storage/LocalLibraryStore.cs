using System.Text;
using System.Text.Json;
using NotizenWinUI.Models;

namespace NotizenWinUI.Storage;

/// <summary>
/// Fast, atomic, crash-safe local storage under <c>%LOCALAPPDATA%\NotizenWinUI\</c>
/// (completely isolated from Electron NoteApp's <c>%APPDATA%\Notizen</c>).
/// Persists:
/// <list type="bullet">
///   <item><c>library.json</c> — books, page index, custom shapes, and <see cref="AppSettings"/></item>
///   <item><c>pages/{pageId}.json</c> — per-page ordered items with incremental/dirty debounced auto-save and <see cref="FlushAsync"/></item>
///   <item><c>images/{imgId}.bin</c> + <c>images/{imgId}.meta.json</c> (+ optional <c>.low.bin</c>)</item>
///   <item><c>thumbs/{pageId}.png</c> (or <c>.jpg</c> for imported Electron backup thumbnails)</item>
/// </list>
/// </summary>
public sealed class LocalLibraryStore : IDisposable
{
    private const int DebounceMs = 400;
    private const int MaxDirtyDelayMs = 2000;
    private const int MaxPenDownDeferMs = 8000;
    private const int PenDownRetryMs = 300;
    private const int ViewSaveDebounceMs = 1200;

    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly object _debounceLock = new();

    private LibrarySnapshot? _cachedLibrary;
    private Timer? _pageSaveTimer;
    private Timer? _viewSaveTimer;
    private long _firstDirtyTickMs;
    private PendingPageSave? _pendingPageSave;
    private PendingViewSave? _pendingViewSave;
    private Task _backgroundSaveChain = Task.CompletedTask;
    private bool _disposed;

    public string RootDirectory { get; }
    public string LibraryFilePath { get; }
    public string PagesDirectory { get; }
    public string ImagesDirectory { get; }
    public string ThumbnailsDirectory { get; }

    /// <summary>Raised when a background debounced save fails.</summary>
    public event Action<Exception>? SaveFailed;

    public static string GetDefaultRootDirectory()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NotizenWinUI");

    public LocalLibraryStore(string? rootDirectory = null)
    {
        RootDirectory = Path.GetFullPath(string.IsNullOrWhiteSpace(rootDirectory)
            ? GetDefaultRootDirectory()
            : rootDirectory);
        LibraryFilePath = Path.Combine(RootDirectory, "library.json");
        PagesDirectory = Path.Combine(RootDirectory, "pages");
        ImagesDirectory = Path.Combine(RootDirectory, "images");
        ThumbnailsDirectory = Path.Combine(RootDirectory, "thumbs");
    }

    private void EnsureDirectories()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(PagesDirectory);
        Directory.CreateDirectory(ImagesDirectory);
        Directory.CreateDirectory(ThumbnailsDirectory);
    }

    // ---------- Initialization & Migration ----------

    /// <summary>
    /// Loads the library, migrates legacy v0.1 <c>autosave.notizen.json</c> if present,
    /// adopts any orphan pages into "Meine Notizen", and optionally creates the default
    /// "Meine Notizen" book on brand-new first launch.
    /// </summary>
    public async Task<LibrarySnapshot> InitializeAsync(bool createDefaultBookIfEmpty = true, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureDirectories();
            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            bool modified = false;

            if (!File.Exists(LibraryFilePath))
            {
                if (await TryMigrateLegacyAutosaveCoreAsync(lib, ct).ConfigureAwait(false))
                    modified = true;
            }

            if (AdoptOrphanPagesCore(lib))
                modified = true;

            if (createDefaultBookIfEmpty && lib.Books.Count == 0 && lib.Pages.Count == 0)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                lib.Books.Add(new BookEntry
                {
                    Id = IdGenerator.NewId(),
                    Name = BookCoverPalette.DefaultBookName,
                    ColorKey = BookCoverPalette.DefaultColorKey,
                    Order = 0,
                    CreatedMs = now,
                    UpdatedMs = now
                });
                modified = true;
            }

            if (modified || !File.Exists(LibraryFilePath))
                await SaveLibraryCoreAsync(lib, ct).ConfigureAwait(false);

            return CloneSnapshot(lib);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>
    /// Loads the current library metadata snapshot (<c>library.json</c>).
    /// </summary>
    public async Task<LibrarySnapshot> LoadLibraryAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureDirectories();
            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            return CloneSnapshot(lib);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>
    /// Replaces and atomically persists the entire <c>library.json</c> snapshot.
    /// </summary>
    public async Task SaveLibraryAsync(LibrarySnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        LibrarySnapshot copy = CloneSnapshot(snapshot);
        copy.Settings.Sanitize();

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureDirectories();
            _cachedLibrary = copy;
            await SaveLibraryCoreAsync(copy, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>
    /// Ensures every page belongs to a valid book; any orphan pages are assigned to the oldest
    /// "Meine Notizen" book (creating it if needed). Matches <c>ensureBooks()</c> in <c>app.js</c>.
    /// </summary>
    public async Task<(List<BookEntry> Books, List<PageIndexEntry> Pages)> EnsureBooksAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureDirectories();
            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            if (AdoptOrphanPagesCore(lib))
                await SaveLibraryCoreAsync(lib, ct).ConfigureAwait(false);

            var books = lib.Books
                .OrderBy(b => b.CreatedMs)
                .ThenBy(b => b.Id, StringComparer.Ordinal)
                .Select(b => b.Clone())
                .ToList();
            var pages = lib.Pages
                .OrderBy(p => p.CreatedMs)
                .ThenBy(p => p.Id, StringComparer.Ordinal)
                .Select(p => p.Clone())
                .ToList();
            return (books, pages);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    // ---------- Settings CRUD ----------

    public async Task<AppSettings> LoadSettingsAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            return lib.Settings.Clone();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveSettingsAsync(AppSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        AppSettings copy = settings.Clone();
        copy.Sanitize();

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureDirectories();
            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            lib.Settings = copy;
            await SaveLibraryCoreAsync(lib, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    // ---------- Books CRUD ----------

    public async Task<List<BookEntry>> GetBooksAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            return lib.Books
                .OrderBy(b => b.CreatedMs)
                .ThenBy(b => b.Id, StringComparer.Ordinal)
                .Select(b => b.Clone())
                .ToList();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<BookEntry?> GetBookAsync(string bookId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(bookId)) return null;
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            BookEntry? found = lib.Books.Find(b => string.Equals(b.Id, bookId, StringComparison.Ordinal));
            return found?.Clone();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveBookAsync(BookEntry book, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(book);
        BookEntry copy = book.Clone();
        if (string.IsNullOrEmpty(copy.Id))
            copy.Id = IdGenerator.NewId();
        if (!BookCoverPalette.IsValidKey(copy.ColorKey))
            copy.ColorKey = BookCoverPalette.DefaultColorKey;

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureDirectories();
            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            int idx = lib.Books.FindIndex(b => string.Equals(b.Id, copy.Id, StringComparison.Ordinal));
            if (idx >= 0) lib.Books[idx] = copy;
            else lib.Books.Add(copy);
            await SaveLibraryCoreAsync(lib, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task DeleteBookAsync(string bookId, bool deletePages = true, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(bookId)) return;

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            List<string> pageIds = deletePages
                ? lib.Pages.Where(p => string.Equals(p.BookId, bookId, StringComparison.Ordinal)).Select(p => p.Id).ToList()
                : new List<string>();

            await DeletePagesAndBookCoreAsync(lib, pageIds, bookId, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    // ---------- Pages CRUD ----------

    public async Task<List<PageIndexEntry>> GetPagesAsync(string? bookId = null, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            IEnumerable<PageIndexEntry> query = lib.Pages;
            if (!string.IsNullOrEmpty(bookId))
                query = query.Where(p => string.Equals(p.BookId, bookId, StringComparison.Ordinal));

            return query
                .OrderBy(p => p.CreatedMs)
                .ThenBy(p => p.Id, StringComparer.Ordinal)
                .Select(p => p.Clone())
                .ToList();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<PageIndexEntry?> GetPageIndexAsync(string pageId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(pageId)) return null;
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            PageIndexEntry? found = lib.Pages.Find(p => string.Equals(p.Id, pageId, StringComparison.Ordinal));
            return found?.Clone();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SavePageIndexAsync(PageIndexEntry page, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(page);
        PageIndexEntry copy = page.Clone();

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureDirectories();
            if (!string.IsNullOrEmpty(copy.ThumbnailDataUrl))
            {
                await SaveThumbnailFromDataUrlCoreAsync(copy.Id, copy.ThumbnailDataUrl, ct).ConfigureAwait(false);
                copy.ThumbnailDataUrl = null;
            }

            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            UpsertPageIndexCore(lib, copy);
            await SaveLibraryCoreAsync(lib, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>
    /// Creates a new page in <paramref name="bookId"/> following NoteApp's rules:
    /// monotonic creation timestamp, inherited background from the book's last page when unspecified,
    /// and default name "Seite N".
    /// </summary>
    public async Task<PageIndexEntry> CreatePageAsync(
        string bookId,
        string? name = null,
        PaperConfig? paper = null,
        BgPattern? background = null,
        CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureDirectories();
            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);

            if (string.IsNullOrEmpty(bookId) || !lib.Books.Any(b => string.Equals(b.Id, bookId, StringComparison.Ordinal)))
            {
                BookEntry? def = lib.Books
                    .Where(b => string.Equals(b.Name, BookCoverPalette.DefaultBookName, StringComparison.Ordinal))
                    .OrderBy(b => b.CreatedMs)
                    .ThenBy(b => b.Id, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (def == null)
                {
                    long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    def = new BookEntry
                    {
                        Id = IdGenerator.NewId(),
                        Name = BookCoverPalette.DefaultBookName,
                        ColorKey = BookCoverPalette.DefaultColorKey,
                        CreatedMs = ts,
                        UpdatedMs = ts
                    };
                    lib.Books.Add(def);
                }
                bookId = def.Id;
            }

            List<PageIndexEntry> bookPages = lib.Pages
                .Where(p => string.Equals(p.BookId, bookId, StringComparison.Ordinal))
                .OrderBy(p => p.CreatedMs)
                .ThenBy(p => p.Id, StringComparer.Ordinal)
                .ToList();

            PageIndexEntry? prev = bookPages.Count > 0 ? bookPages[^1] : null;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long created = prev != null ? Math.Max(now, prev.CreatedMs + 1) : now;

            BgPattern bg = background ?? prev?.Background ?? BgPattern.Dots;
            PaperConfig cfg = paper?.Clone() ?? PaperConfig.CreateInfinite(bg);
            cfg.Pattern = bg;

            var page = new PageIndexEntry
            {
                Id = IdGenerator.NewId(),
                BookId = bookId,
                Name = string.IsNullOrWhiteSpace(name) ? $"Seite {bookPages.Count + 1}" : name.Trim(),
                CreatedMs = created,
                UpdatedMs = now,
                Background = bg,
                Paper = cfg,
                View = cfg.HasFixedPaper ? null : new ViewState()
            };

            UpsertPageIndexCore(lib, page);
            await SavePageItemsCoreAsync(page.Id, page.UpdatedMs, Array.Empty<CanvasItem>(), ct).ConfigureAwait(false);
            await SaveLibraryCoreAsync(lib, ct).ConfigureAwait(false);
            return page.Clone();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task MovePageAsync(string pageId, string targetBookId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(pageId) || string.IsNullOrEmpty(targetBookId))
            return;

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            PageIndexEntry? page = lib.Pages.Find(p => string.Equals(p.Id, pageId, StringComparison.Ordinal));
            if (page == null) return;

            page.BookId = targetBookId;
            await SaveLibraryCoreAsync(lib, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task DeletePageAsync(string pageId, CancellationToken ct = default)
        => await DeletePagesAsync([pageId], null, ct).ConfigureAwait(false);

    /// <summary>
    /// Deletes one or more pages (index entries, page item JSON, thumbnails, and owned images)
    /// and optionally their parent book in one synchronized operation.
    /// </summary>
    public async Task DeletePagesAsync(IEnumerable<string> pageIds, string? alsoDeleteBookId = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pageIds);
        List<string> ids = pageIds.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            await DeletePagesAndBookCoreAsync(lib, ids, alsoDeleteBookId, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    // ---------- Custom Shapes CRUD ----------

    public async Task<List<CustomShapeTemplate>> GetCustomShapesAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            return lib.CustomShapes
                .OrderBy(s => s.CreatedMs)
                .ThenBy(s => s.Id, StringComparer.Ordinal)
                .Select(s => s.Clone())
                .ToList();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<CustomShapeTemplate?> GetCustomShapeAsync(string shapeId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(shapeId)) return null;
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            CustomShapeTemplate? found = lib.CustomShapes.Find(s => string.Equals(s.Id, shapeId, StringComparison.Ordinal));
            return found?.Clone();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveCustomShapeAsync(CustomShapeTemplate shape, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(shape);
        CustomShapeTemplate copy = shape.Clone();
        if (string.IsNullOrEmpty(copy.Id))
            copy.Id = IdGenerator.NewId();
        copy.NormalizeOriginAndSize();

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureDirectories();
            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            int idx = lib.CustomShapes.FindIndex(s => string.Equals(s.Id, copy.Id, StringComparison.Ordinal));
            if (idx >= 0) lib.CustomShapes[idx] = copy;
            else lib.CustomShapes.Add(copy);
            await SaveLibraryCoreAsync(lib, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task DeleteCustomShapeAsync(string shapeId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(shapeId)) return;
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            int removed = lib.CustomShapes.RemoveAll(s => string.Equals(s.Id, shapeId, StringComparison.Ordinal));
            if (removed > 0)
                await SaveLibraryCoreAsync(lib, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    // ---------- Page Items CRUD & Incremental Dirty Save ----------

    public string GetPageFilePath(string pageId)
        => Path.Combine(PagesDirectory, SanitizeFileKey(pageId) + ".json");

    public async Task<List<CanvasItem>> LoadPageItemsAsync(string pageId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(pageId))
            return new List<CanvasItem>();

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string path = GetPageFilePath(pageId);
            if (!File.Exists(path))
                return new List<CanvasItem>();

            byte[] bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            if (bytes.Length == 0)
                return new List<CanvasItem>();

            using JsonDocument doc = JsonDocument.Parse(bytes, WireJsonCodec.LenientDocumentOptions);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("items", out JsonElement itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
                return new List<CanvasItem>();

            var items = new List<CanvasItem>(itemsEl.GetArrayLength());
            int idx = 0;
            foreach (JsonElement el in itemsEl.EnumerateArray())
            {
                CanvasItem? item = WireJsonCodec.TryParseCanvasItem(el, fallbackOrder: idx + 1);
                if (item != null)
                    items.Add(item);
                idx++;
            }

            items.Sort(static (a, b) => a.Order.CompareTo(b.Order));
            return items;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>
    /// Atomically saves both the page's item file (<c>pages/{pageId}.json</c>) and its
    /// index entry in <c>library.json</c>. Snapshots item payloads synchronously on the caller
    /// thread before performing async disk I/O so UI mutations cannot race.
    /// </summary>
    public Task SavePageAsync(PageIndexEntry page, IReadOnlyList<CanvasItem> items, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(items);

        PageIndexEntry pageCopy = page.Clone();
        byte[] pageJsonBytes = SerializePageItemsToBytes(pageCopy.Id, pageCopy.UpdatedMs, items);
        return SaveSerializedPageAsync(pageCopy, pageJsonBytes, ct);
    }

    /// <summary>
    /// Marks the active document dirty and schedules a debounced atomic background save
    /// (400 ms debounce, max 2 s ceiling; defers up to 8 s while <paramref name="isPenDown"/> is true).
    /// Matches <c>markDirty()</c> / <c>saveSoon()</c> in <c>app.js</c>.
    /// Call on the UI thread immediately after committing changes.
    /// </summary>
    public void MarkPageDirty(DocumentState doc, bool isPenDown = false)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (_disposed || doc.CurrentPage == null)
            return;

        PageIndexEntry pageSnapshot = CapturePageMeta(doc);
        byte[] itemsBytes = SerializePageItemsToBytes(pageSnapshot.Id, pageSnapshot.UpdatedMs, doc.Items);

        long nowMs = Environment.TickCount64;
        lock (_debounceLock)
        {
            if (_disposed) return;

            if (_firstDirtyTickMs == 0)
                _firstDirtyTickMs = nowMs;

            _pendingPageSave = new PendingPageSave(pageSnapshot, itemsBytes, isPenDown);
            _pendingViewSave = null; // Full page save already includes View.

            long elapsed = nowMs - _firstDirtyTickMs;
            int dueMs = isPenDown && elapsed < MaxPenDownDeferMs
                ? PenDownRetryMs
                : (int)Math.Clamp(Math.Min(DebounceMs, MaxDirtyDelayMs - elapsed), 0, DebounceMs);

            if (_pageSaveTimer == null)
                _pageSaveTimer = new Timer(OnPageSaveTimerElapsed, null, dueMs, Timeout.Infinite);
            else
                _pageSaveTimer.Change(dueMs, Timeout.Infinite);
        }
    }

    /// <summary>
    /// Schedules a 1200 ms debounced persistence of the page's current viewport (<c>viewChanged</c> in <c>app.js</c>).
    /// </summary>
    public void MarkViewChanged(DocumentState doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (_disposed || doc.CurrentPage == null)
            return;

        PageIndexEntry pageSnapshot = CapturePageMeta(doc);

        lock (_debounceLock)
        {
            if (_disposed) return;
            _pendingViewSave = new PendingViewSave(pageSnapshot);

            if (_viewSaveTimer == null)
                _viewSaveTimer = new Timer(OnViewSaveTimerElapsed, null, ViewSaveDebounceMs, Timeout.Infinite);
            else
                _viewSaveTimer.Change(ViewSaveDebounceMs, Timeout.Infinite);
        }
    }

    /// <summary>
    /// Immediately cancels pending debounce timers, persists any dirty state in
    /// <paramref name="activeDoc"/> (or queued background snapshots), and awaits all in-flight disk writes.
    /// Safe and recommended to call on window close, app suspend, and page switch.
    /// </summary>
    public async Task FlushAsync(DocumentState? activeDoc = null, CancellationToken ct = default)
    {
        PendingPageSave? pageJob;
        PendingViewSave? viewJob;
        Task inFlight;

        PageIndexEntry? docPageSnapshot = null;
        byte[]? docItemsBytes = null;
        if (activeDoc?.CurrentPage != null && activeDoc.IsDirty)
        {
            docPageSnapshot = CapturePageMeta(activeDoc);
            docItemsBytes = SerializePageItemsToBytes(docPageSnapshot.Id, docPageSnapshot.UpdatedMs, activeDoc.Items);
        }

        lock (_debounceLock)
        {
            _pageSaveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _viewSaveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _firstDirtyTickMs = 0;

            if (docPageSnapshot != null && docItemsBytes != null)
            {
                pageJob = new PendingPageSave(docPageSnapshot, docItemsBytes, IsPenDown: false);
                viewJob = null;
                _pendingPageSave = null;
                _pendingViewSave = null;
            }
            else
            {
                pageJob = _pendingPageSave;
                _pendingPageSave = null;
                viewJob = pageJob == null ? _pendingViewSave : null;
                _pendingViewSave = null;

                if (pageJob == null && viewJob == null && activeDoc?.CurrentPage != null)
                    viewJob = new PendingViewSave(CapturePageMeta(activeDoc));
            }

            inFlight = _backgroundSaveChain;
        }

        try
        {
            await inFlight.ConfigureAwait(false);
        }
        catch
        {
            // Previous background error was already reported via SaveFailed; proceed with explicit flush.
        }

        if (pageJob != null)
        {
            await SaveSerializedPageAsync(pageJob.Page, pageJob.ItemsJsonBytes, ct).ConfigureAwait(false);
            if (activeDoc?.CurrentPage != null && string.Equals(activeDoc.CurrentPage.Id, pageJob.Page.Id, StringComparison.Ordinal))
                activeDoc.IsDirty = false;
        }
        else if (viewJob != null)
        {
            await SavePageIndexAsync(viewJob.Page, ct).ConfigureAwait(false);
        }
    }

    private void OnPageSaveTimerElapsed(object? state)
    {
        PendingPageSave? job;
        lock (_debounceLock)
        {
            if (_disposed) return;
            job = _pendingPageSave;
            if (job == null)
            {
                _firstDirtyTickMs = 0;
                return;
            }

            long elapsed = Environment.TickCount64 - _firstDirtyTickMs;
            if (job.IsPenDown && elapsed < MaxPenDownDeferMs)
            {
                _pageSaveTimer?.Change(PenDownRetryMs, Timeout.Infinite);
                return;
            }

            _pendingPageSave = null;
            _firstDirtyTickMs = 0;

            _backgroundSaveChain = _backgroundSaveChain.ContinueWith(
                _ => ExecuteBackgroundPageSaveAsync(job),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
        }
    }

    private void OnViewSaveTimerElapsed(object? state)
    {
        PendingViewSave? job;
        lock (_debounceLock)
        {
            if (_disposed) return;
            job = _pendingViewSave;
            _pendingViewSave = null;
            if (job == null || _pendingPageSave != null) return;

            _backgroundSaveChain = _backgroundSaveChain.ContinueWith(
                _ => ExecuteBackgroundViewSaveAsync(job),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
        }
    }

    private async Task ExecuteBackgroundPageSaveAsync(PendingPageSave job)
    {
        try
        {
            await SaveSerializedPageAsync(job.Page, job.ItemsJsonBytes, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SaveFailed?.Invoke(ex);
        }
    }

    private async Task ExecuteBackgroundViewSaveAsync(PendingViewSave job)
    {
        try
        {
            await SavePageIndexAsync(job.Page, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SaveFailed?.Invoke(ex);
        }
    }

    private static PageIndexEntry CapturePageMeta(DocumentState doc)
    {
        PageIndexEntry meta = doc.CurrentPage!.Clone();
        meta.Background = doc.Paper.Pattern;
        meta.Paper = doc.Paper.Clone();
        meta.View = doc.View.Clone();
        return meta;
    }

    private async Task SaveSerializedPageAsync(PageIndexEntry pageCopy, byte[] itemsJsonBytes, CancellationToken ct)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureDirectories();
            if (!string.IsNullOrEmpty(pageCopy.ThumbnailDataUrl))
            {
                await SaveThumbnailFromDataUrlCoreAsync(pageCopy.Id, pageCopy.ThumbnailDataUrl, ct).ConfigureAwait(false);
                pageCopy.ThumbnailDataUrl = null;
            }

            await WriteFileAtomicAsync(GetPageFilePath(pageCopy.Id), itemsJsonBytes, ct).ConfigureAwait(false);

            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            UpsertPageIndexCore(lib, pageCopy);
            await SaveLibraryCoreAsync(lib, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    // ---------- Images CRUD (images/{imgId}.bin + .meta.json + optional .low.bin) ----------

    public string GetImageBinaryPath(string imageId)
        => Path.Combine(ImagesDirectory, SanitizeFileKey(imageId) + ".bin");

    public string GetImageMetaPath(string imageId)
        => Path.Combine(ImagesDirectory, SanitizeFileKey(imageId) + ".meta.json");

    public string GetImageLowResPath(string imageId)
        => Path.Combine(ImagesDirectory, SanitizeFileKey(imageId) + ".low.bin");

    public async Task SaveImageAsync(ImageRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (string.IsNullOrEmpty(record.Id))
            record.Id = IdGenerator.NewId();

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureDirectories();
            string binPath = GetImageBinaryPath(record.Id);
            string metaPath = GetImageMetaPath(record.Id);
            string lowPath = GetImageLowResPath(record.Id);

            if (record.FullBytes != null)
                await WriteFileAtomicAsync(binPath, record.FullBytes, ct).ConfigureAwait(false);

            if (record.LowResBytes != null)
                await WriteFileAtomicAsync(lowPath, record.LowResBytes, ct).ConfigureAwait(false);

            string mime = string.IsNullOrWhiteSpace(record.MimeType) && record.FullBytes != null
                ? WireJsonCodec.SniffImageMimeType(record.FullBytes)
                : (string.IsNullOrWhiteSpace(record.MimeType) ? "image/png" : record.MimeType);

            byte[] metaBytes = SerializeImageMeta(record.Id, record.PageId, mime, record.PixelWidth, record.PixelHeight);
            await WriteFileAtomicAsync(metaPath, metaBytes, ct).ConfigureAwait(false);
            record.LocalFilePath = binPath;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveLowResImageAsync(string imageId, byte[] lowResBytes, int pixelWidth, int pixelHeight, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(imageId)) return;
        ArgumentNullException.ThrowIfNull(lowResBytes);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureDirectories();
            await WriteFileAtomicAsync(GetImageLowResPath(imageId), lowResBytes, ct).ConfigureAwait(false);

            string metaPath = GetImageMetaPath(imageId);
            if (File.Exists(metaPath))
            {
                ImageRecord? meta = await ReadImageMetaCoreAsync(metaPath, ct).ConfigureAwait(false);
                if (meta != null && (meta.PixelWidth <= 0 || meta.PixelHeight <= 0) && pixelWidth > 0 && pixelHeight > 0)
                {
                    byte[] updated = SerializeImageMeta(meta.Id, meta.PageId, meta.MimeType, pixelWidth, pixelHeight);
                    await WriteFileAtomicAsync(metaPath, updated, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<ImageRecord?> LoadImageAsync(string imageId, bool includeBytes = true, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(imageId)) return null;

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await LoadImageCoreAsync(imageId, includeBytes, ct).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<List<ImageRecord>> LoadImagesForPageAsync(string pageId, bool includeBytes = true, CancellationToken ct = default)
    {
        var results = new List<ImageRecord>();
        if (string.IsNullOrEmpty(pageId)) return results;

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(ImagesDirectory))
                return results;

            foreach (string metaPath in Directory.EnumerateFiles(ImagesDirectory, "*.meta.json"))
            {
                ct.ThrowIfCancellationRequested();
                ImageRecord? meta = await ReadImageMetaCoreAsync(metaPath, ct).ConfigureAwait(false);
                if (meta == null || !string.Equals(meta.PageId, pageId, StringComparison.Ordinal))
                    continue;

                string binPath = GetImageBinaryPath(meta.Id);
                meta.LocalFilePath = binPath;
                if (includeBytes && File.Exists(binPath))
                    meta.FullBytes = await File.ReadAllBytesAsync(binPath, ct).ConfigureAwait(false);

                string lowPath = GetImageLowResPath(meta.Id);
                if (includeBytes && File.Exists(lowPath))
                    meta.LowResBytes = await File.ReadAllBytesAsync(lowPath, ct).ConfigureAwait(false);

                results.Add(meta);
            }

            results.Sort(static (a, b) => string.CompareOrdinal(a.Id, b.Id));
            return results;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task DeleteImageAsync(string imageId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(imageId)) return;
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            TryDeleteFile(GetImageBinaryPath(imageId));
            TryDeleteFile(GetImageMetaPath(imageId));
            TryDeleteFile(GetImageLowResPath(imageId));
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>
    /// Removes image files belonging to <paramref name="pageId"/> that are no longer referenced
    /// by any <see cref="ImageItem"/> or <see cref="StrokeItem.Note"/> on that page.
    /// </summary>
    public async Task<int> PruneUnusedImagesForPageAsync(string pageId, IReadOnlyList<CanvasItem> items, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(pageId)) return 0;

        var referenced = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is ImageItem img && !string.IsNullOrEmpty(img.ImageId))
                referenced.Add(img.ImageId);
            else if (items[i] is StrokeItem st && st.Note != null)
            {
                for (int k = 0; k < st.Note.ImageIds.Count; k++)
                    referenced.Add(st.Note.ImageIds[k]);
            }
        }

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(ImagesDirectory)) return 0;
            int removed = 0;
            foreach (string metaPath in Directory.EnumerateFiles(ImagesDirectory, "*.meta.json").ToArray())
            {
                ct.ThrowIfCancellationRequested();
                ImageRecord? meta = await ReadImageMetaCoreAsync(metaPath, ct).ConfigureAwait(false);
                if (meta != null && string.Equals(meta.PageId, pageId, StringComparison.Ordinal) && !referenced.Contains(meta.Id))
                {
                    TryDeleteFile(GetImageBinaryPath(meta.Id));
                    TryDeleteFile(metaPath);
                    TryDeleteFile(GetImageLowResPath(meta.Id));
                    removed++;
                }
            }
            return removed;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    // ---------- Thumbnails (thumbs/{pageId}.png) ----------

    public string GetThumbnailPath(string pageId)
        => Path.Combine(ThumbnailsDirectory, SanitizeFileKey(pageId) + ".png");

    private string GetJpegThumbnailPath(string pageId)
        => Path.Combine(ThumbnailsDirectory, SanitizeFileKey(pageId) + ".jpg");

    /// <summary>
    /// Returns the existing thumbnail path on disk (<c>.png</c> preferred, <c>.jpg</c> fallback for imported Electron backups),
    /// or <c>null</c> if no thumbnail file exists yet.
    /// </summary>
    public string? FindExistingThumbnailPath(string pageId)
    {
        if (string.IsNullOrEmpty(pageId)) return null;
        string png = GetThumbnailPath(pageId);
        if (File.Exists(png)) return png;
        string jpg = GetJpegThumbnailPath(pageId);
        if (File.Exists(jpg)) return jpg;
        return null;
    }

    public async Task SaveThumbnailPngAsync(string pageId, byte[] pngBytes, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(pageId)) return;
        ArgumentNullException.ThrowIfNull(pngBytes);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureDirectories();
            await WriteFileAtomicAsync(GetThumbnailPath(pageId), pngBytes, ct).ConfigureAwait(false);
            TryDeleteFile(GetJpegThumbnailPath(pageId));
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<byte[]?> LoadThumbnailPngAsync(string pageId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(pageId)) return null;
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string png = GetThumbnailPath(pageId);
            if (File.Exists(png))
                return await File.ReadAllBytesAsync(png, ct).ConfigureAwait(false);
            return null;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<string?> LoadThumbnailDataUrlAsync(string pageId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(pageId)) return null;
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string png = GetThumbnailPath(pageId);
            if (File.Exists(png))
            {
                byte[] bytes = await File.ReadAllBytesAsync(png, ct).ConfigureAwait(false);
                return WireJsonCodec.EncodeDataUrl(bytes, "image/png");
            }

            string jpg = GetJpegThumbnailPath(pageId);
            if (File.Exists(jpg))
            {
                byte[] bytes = await File.ReadAllBytesAsync(jpg, ct).ConfigureAwait(false);
                return WireJsonCodec.EncodeDataUrl(bytes, "image/jpeg");
            }

            LibrarySnapshot lib = await LoadLibraryCoreAsync(ct).ConfigureAwait(false);
            return lib.Pages.Find(p => string.Equals(p.Id, pageId, StringComparison.Ordinal))?.ThumbnailDataUrl;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public void DeleteThumbnail(string pageId)
    {
        if (string.IsNullOrEmpty(pageId)) return;
        TryDeleteFile(GetThumbnailPath(pageId));
        TryDeleteFile(GetJpegThumbnailPath(pageId));
    }

    // ---------- Internal Core Operations (must be called under _ioLock) ----------

    private async Task<LibrarySnapshot> LoadLibraryCoreAsync(CancellationToken ct)
    {
        if (_cachedLibrary != null)
            return _cachedLibrary;

        var lib = new LibrarySnapshot();
        if (File.Exists(LibraryFilePath))
        {
            byte[] bytes = await File.ReadAllBytesAsync(LibraryFilePath, ct).ConfigureAwait(false);
            if (bytes.Length > 0)
            {
                using JsonDocument doc = JsonDocument.Parse(bytes, WireJsonCodec.LenientDocumentOptions);
                JsonElement root = doc.RootElement;

                if (root.TryGetProperty("books", out JsonElement booksEl) && booksEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement bEl in booksEl.EnumerateArray())
                        if (WireJsonCodec.TryParseBook(bEl, out BookEntry b))
                            lib.Books.Add(b);
                }

                if (root.TryGetProperty("pages", out JsonElement pagesEl) && pagesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement pEl in pagesEl.EnumerateArray())
                        if (WireJsonCodec.TryParsePageIndex(pEl, out PageIndexEntry p, out _))
                            lib.Pages.Add(p);
                }

                if (root.TryGetProperty("shapes", out JsonElement shapesEl) && shapesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement sEl in shapesEl.EnumerateArray())
                    {
                        CustomShapeTemplate? tmpl = WireJsonCodec.TryParseCustomShape(sEl);
                        if (tmpl != null)
                            lib.CustomShapes.Add(tmpl);
                    }
                }

                if (root.TryGetProperty("settings", out JsonElement settingsEl))
                    lib.Settings = WireJsonCodec.ParseAppSettings(settingsEl);
            }
        }

        lib.Settings.Sanitize();
        _cachedLibrary = lib;
        return lib;
    }

    private async Task SaveLibraryCoreAsync(LibrarySnapshot lib, CancellationToken ct)
    {
        using var ms = new MemoryStream(16384);
        using (var w = new Utf8JsonWriter(ms, WireJsonCodec.CompactWriterOptions))
        {
            w.WriteStartObject();
            w.WriteNumber("version", 1);

            w.WritePropertyName("books");
            w.WriteStartArray();
            foreach (BookEntry book in lib.Books.OrderBy(b => b.CreatedMs).ThenBy(b => b.Id, StringComparer.Ordinal))
                WireJsonCodec.WriteBook(w, book, includeWireKind: false, includeLocalMeta: true);
            w.WriteEndArray();

            w.WritePropertyName("pages");
            w.WriteStartArray();
            foreach (PageIndexEntry page in lib.Pages.OrderBy(p => p.CreatedMs).ThenBy(p => p.Id, StringComparer.Ordinal))
                WireJsonCodec.WritePageIndex(w, page, includeWireKind: false, includeThumbField: false);
            w.WriteEndArray();

            w.WritePropertyName("shapes");
            w.WriteStartArray();
            foreach (CustomShapeTemplate shape in lib.CustomShapes.OrderBy(s => s.CreatedMs).ThenBy(s => s.Id, StringComparer.Ordinal))
                WireJsonCodec.WriteCustomShape(w, shape, includeWireKind: false, roundPoints: false);
            w.WriteEndArray();

            w.WritePropertyName("settings");
            WireJsonCodec.WriteAppSettings(w, lib.Settings);

            w.WriteEndObject();
        }

        await WriteFileAtomicAsync(LibraryFilePath, ms.ToArray(), ct).ConfigureAwait(false);
    }

    private static bool AdoptOrphanPagesCore(LibrarySnapshot lib)
    {
        var bookIds = new HashSet<string>(lib.Books.Select(b => b.Id), StringComparer.Ordinal);
        List<PageIndexEntry> orphans = lib.Pages.Where(p => string.IsNullOrEmpty(p.BookId) || !bookIds.Contains(p.BookId)).ToList();
        if (orphans.Count == 0)
            return false;

        BookEntry? def = lib.Books
            .Where(b => string.Equals(b.Name, BookCoverPalette.DefaultBookName, StringComparison.Ordinal))
            .OrderBy(b => b.CreatedMs)
            .ThenBy(b => b.Id, StringComparer.Ordinal)
            .FirstOrDefault();

        if (def == null)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            def = new BookEntry
            {
                Id = IdGenerator.NewId(),
                Name = BookCoverPalette.DefaultBookName,
                ColorKey = BookCoverPalette.DefaultColorKey,
                CreatedMs = now,
                UpdatedMs = now
            };
            lib.Books.Add(def);
        }

        for (int i = 0; i < orphans.Count; i++)
            orphans[i].BookId = def.Id;

        return true;
    }

    private static void UpsertPageIndexCore(LibrarySnapshot lib, PageIndexEntry page)
    {
        int idx = lib.Pages.FindIndex(p => string.Equals(p.Id, page.Id, StringComparison.Ordinal));
        if (idx >= 0) lib.Pages[idx] = page;
        else lib.Pages.Add(page);
    }

    private async Task DeletePagesAndBookCoreAsync(LibrarySnapshot lib, List<string> pageIds, string? bookId, CancellationToken ct)
    {
        var idSet = new HashSet<string>(pageIds, StringComparer.Ordinal);
        if (idSet.Count > 0)
            lib.Pages.RemoveAll(p => idSet.Contains(p.Id));
        if (!string.IsNullOrEmpty(bookId))
            lib.Books.RemoveAll(b => string.Equals(b.Id, bookId, StringComparison.Ordinal));

        await SaveLibraryCoreAsync(lib, ct).ConfigureAwait(false);

        for (int i = 0; i < pageIds.Count; i++)
        {
            string pid = pageIds[i];
            TryDeleteFile(GetPageFilePath(pid));
            TryDeleteFile(GetThumbnailPath(pid));
            TryDeleteFile(GetJpegThumbnailPath(pid));
        }

        if (idSet.Count > 0 && Directory.Exists(ImagesDirectory))
        {
            foreach (string metaPath in Directory.EnumerateFiles(ImagesDirectory, "*.meta.json").ToArray())
            {
                ct.ThrowIfCancellationRequested();
                ImageRecord? meta = await ReadImageMetaCoreAsync(metaPath, ct).ConfigureAwait(false);
                if (meta != null && idSet.Contains(meta.PageId))
                {
                    TryDeleteFile(GetImageBinaryPath(meta.Id));
                    TryDeleteFile(metaPath);
                    TryDeleteFile(GetImageLowResPath(meta.Id));
                }
            }
        }
    }

    private async Task SavePageItemsCoreAsync(string pageId, long updatedMs, IReadOnlyList<CanvasItem> items, CancellationToken ct)
    {
        byte[] bytes = SerializePageItemsToBytes(pageId, updatedMs, items);
        await WriteFileAtomicAsync(GetPageFilePath(pageId), bytes, ct).ConfigureAwait(false);
    }

    private static byte[] SerializePageItemsToBytes(string pageId, long updatedMs, IReadOnlyList<CanvasItem> items)
    {
        using var ms = new MemoryStream(Math.Max(1024, items.Count * 160));
        using (var w = new Utf8JsonWriter(ms, WireJsonCodec.CompactWriterOptions))
        {
            w.WriteStartObject();
            w.WriteNumber("version", 1);
            w.WriteString("pageId", pageId);
            w.WriteNumber("updated", updatedMs);
            w.WritePropertyName("items");
            w.WriteStartArray();
            for (int i = 0; i < items.Count; i++)
                WireJsonCodec.WriteCanvasItem(w, items[i], pageId: null, roundPoints: false);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    private async Task SaveThumbnailFromDataUrlCoreAsync(string pageId, string dataUrl, CancellationToken ct)
    {
        try
        {
            var (bytes, mime) = WireJsonCodec.DecodeDataUrl(dataUrl);
            if (bytes.Length == 0) return;

            if (string.Equals(mime, "image/jpeg", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mime, "image/jpg", StringComparison.OrdinalIgnoreCase))
            {
                await WriteFileAtomicAsync(GetJpegThumbnailPath(pageId), bytes, ct).ConfigureAwait(false);
                TryDeleteFile(GetThumbnailPath(pageId));
            }
            else
            {
                await WriteFileAtomicAsync(GetThumbnailPath(pageId), bytes, ct).ConfigureAwait(false);
                TryDeleteFile(GetJpegThumbnailPath(pageId));
            }
        }
        catch
        {
            // Malformed thumbnail data URL in a backup must never abort page persistence.
        }
    }

    private async Task<ImageRecord?> LoadImageCoreAsync(string imageId, bool includeBytes, CancellationToken ct)
    {
        string metaPath = GetImageMetaPath(imageId);
        string binPath = GetImageBinaryPath(imageId);
        if (!File.Exists(metaPath) && !File.Exists(binPath))
            return null;

        ImageRecord rec = File.Exists(metaPath)
            ? (await ReadImageMetaCoreAsync(metaPath, ct).ConfigureAwait(false) ?? new ImageRecord { Id = imageId })
            : new ImageRecord { Id = imageId };

        rec.LocalFilePath = binPath;
        if (includeBytes && File.Exists(binPath))
        {
            rec.FullBytes = await File.ReadAllBytesAsync(binPath, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(rec.MimeType) || string.Equals(rec.MimeType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
                rec.MimeType = WireJsonCodec.SniffImageMimeType(rec.FullBytes);
        }

        string lowPath = GetImageLowResPath(imageId);
        if (includeBytes && File.Exists(lowPath))
            rec.LowResBytes = await File.ReadAllBytesAsync(lowPath, ct).ConfigureAwait(false);

        return rec;
    }

    private static async Task<ImageRecord?> ReadImageMetaCoreAsync(string metaPath, CancellationToken ct)
    {
        try
        {
            byte[] bytes = await File.ReadAllBytesAsync(metaPath, ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(bytes, WireJsonCodec.LenientDocumentOptions);
            JsonElement root = doc.RootElement;
            string? id = WireJsonCodec.GetString(root, "id");
            if (string.IsNullOrEmpty(id)) return null;

            return new ImageRecord
            {
                Id = id,
                PageId = WireJsonCodec.GetString(root, "pageId") ?? string.Empty,
                MimeType = WireJsonCodec.GetString(root, "mimeType") ?? "image/png",
                PixelWidth = WireJsonCodec.GetInt32(root, "pixelWidth", 0),
                PixelHeight = WireJsonCodec.GetInt32(root, "pixelHeight", 0)
            };
        }
        catch
        {
            return null;
        }
    }

    private static byte[] SerializeImageMeta(string id, string pageId, string mimeType, int width, int height)
    {
        using var ms = new MemoryStream(256);
        using (var w = new Utf8JsonWriter(ms, WireJsonCodec.CompactWriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("id", id);
            w.WriteString("pageId", pageId ?? string.Empty);
            w.WriteString("mimeType", mimeType);
            w.WriteNumber("pixelWidth", Math.Max(0, width));
            w.WriteNumber("pixelHeight", Math.Max(0, height));
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>
    /// Migrates v0.1 prototype <c>autosave.notizen.json</c> (if present) into the structured library.
    /// </summary>
    private async Task<bool> TryMigrateLegacyAutosaveCoreAsync(LibrarySnapshot lib, CancellationToken ct)
    {
        string legacyPath = Path.Combine(RootDirectory, "autosave.notizen.json");
        if (!File.Exists(legacyPath))
            return false;

        try
        {
            byte[] raw = await File.ReadAllBytesAsync(legacyPath, ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(raw, WireJsonCodec.LenientDocumentOptions);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("strokes", out JsonElement strokesEl) || strokesEl.ValueKind != JsonValueKind.Array)
                return false;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var defaultBook = new BookEntry
            {
                Id = IdGenerator.NewId(),
                Name = BookCoverPalette.DefaultBookName,
                ColorKey = BookCoverPalette.DefaultColorKey,
                CreatedMs = now,
                UpdatedMs = now
            };

            BgPattern bg = BgPattern.Dots;
            PaperConfig paper = PaperConfig.CreateA4(PaperOrientation.Portrait, bg, 1);
            if (root.TryGetProperty("paper", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Object)
            {
                if (Enum.TryParse<BgPattern>(WireJsonCodec.GetString(pEl, "pattern"), ignoreCase: true, out BgPattern parsedBg))
                    bg = parsedBg;
                string? fmt = WireJsonCodec.GetString(pEl, "format");
                int sheets = Math.Max(1, WireJsonCodec.GetInt32(pEl, "sheetCount", 1));
                paper = string.Equals(fmt, "Infinite", StringComparison.OrdinalIgnoreCase)
                    ? PaperConfig.CreateInfinite(bg)
                    : PaperConfig.CreateA4(PaperOrientation.Portrait, bg, sheets);
            }

            ViewState view = new();
            if (root.TryGetProperty("view", out JsonElement vEl) && vEl.ValueKind == JsonValueKind.Object)
            {
                view.Tx = WireJsonCodec.GetFloat(vEl, "tx", 0f);
                view.Ty = WireJsonCodec.GetFloat(vEl, "ty", 0f);
                view.Zoom = Math.Clamp(WireJsonCodec.GetFloat(vEl, "z", 1f), ViewState.MinZoom, ViewState.MaxZoom);
            }

            lib.Settings.DarkMode = WireJsonCodec.GetBool(root, "darkMode", true);

            var items = new List<CanvasItem>(strokesEl.GetArrayLength());
            int order = 0;
            foreach (JsonElement sEl in strokesEl.EnumerateArray())
            {
                if (sEl.ValueKind != JsonValueKind.Object) continue;
                if (!sEl.TryGetProperty("points", out JsonElement ptsEl) || ptsEl.ValueKind != JsonValueKind.Array) continue;

                var pts = new List<StrokePoint>(ptsEl.GetArrayLength() / 3);
                int c = 0;
                float x = 0f, y = 0f;
                foreach (JsonElement n in ptsEl.EnumerateArray())
                {
                    float val = n.ValueKind == JsonValueKind.Number && n.TryGetDouble(out double d) && double.IsFinite(d) ? (float)d : 0f;
                    int rem = c % 3;
                    if (rem == 0) x = val;
                    else if (rem == 1) y = val;
                    else pts.Add(new StrokePoint(x, y, Math.Clamp(val, 0.01f, 1f)));
                    c++;
                }

                if (pts.Count == 0) continue;

                bool isHl = WireJsonCodec.GetBool(sEl, "isHighlighter", false);
                float op = WireJsonCodec.GetFloat(sEl, "opacity", isHl ? AppPalette.HighlighterAlphaLight : 1f);
                ShapeKind? shape = null;
                if (Enum.TryParse<ShapeKind>(WireJsonCodec.GetString(sEl, "shape"), ignoreCase: true, out ShapeKind parsedShape))
                    shape = parsedShape;

                var st = new StrokeItem
                {
                    Id = WireJsonCodec.GetNonEmptyString(sEl, "id") ?? IdGenerator.NewId(),
                    Points = pts,
                    ColorKey = WireJsonCodec.GetNonEmptyString(sEl, "colorKey") ?? "ink",
                    Width = Math.Clamp(WireJsonCodec.GetFloat(sEl, "width", 3.5f), 0.25f, 200f),
                    IsHighlighter = isHl,
                    Shape = shape,
                    Order = ++order
                };
                st.Opacity = op;
                st.RecomputeBounds();
                items.Add(st);
            }

            var page = new PageIndexEntry
            {
                Id = IdGenerator.NewId(),
                BookId = defaultBook.Id,
                Name = "Seite 1",
                CreatedMs = now,
                UpdatedMs = now,
                Background = bg,
                Paper = paper,
                View = view
            };

            lib.Books.Add(defaultBook);
            lib.Pages.Add(page);
            await SavePageItemsCoreAsync(page.Id, page.UpdatedMs, items, ct).ConfigureAwait(false);

            try
            {
                File.Move(legacyPath, legacyPath + ".migrated", overwrite: true);
            }
            catch
            {
                // Keep migrated data even if renaming the old file failed.
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static LibrarySnapshot CloneSnapshot(LibrarySnapshot src) => new()
    {
        Books = src.Books.Select(b => b.Clone()).ToList(),
        Pages = src.Pages.Select(p => p.Clone()).ToList(),
        CustomShapes = src.CustomShapes.Select(s => s.Clone()).ToList(),
        Settings = src.Settings.Clone()
    };

    /// <summary>
    /// Crash-safe atomic write: writes to a hidden sibling temp file, flushes to OS buffers,
    /// and atomically replaces <paramref name="targetPath"/> via <see cref="File.Move(string, string, bool)"/>.
    /// </summary>
    internal static async Task WriteFileAtomicAsync(string targetPath, byte[] bytes, CancellationToken ct)
    {
        string fullPath = Path.GetFullPath(targetPath);
        string dir = Path.GetDirectoryName(fullPath) ?? Path.GetTempPath();
        Directory.CreateDirectory(dir);

        string tempPath = Path.Combine(dir, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var fs = new FileStream(
                tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 65536,
                useAsync: true))
            {
                await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }

            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tempPath, fullPath, overwrite: true);
                    break;
                }
                catch (IOException) when (attempt < 3)
                {
                    await Task.Delay(15 * (attempt + 1), ct).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Bijective, path-traversal-proof filename sanitizer (keeps alphanumeric, '_', '-'; hex-escapes all else).
    /// </summary>
    internal static string SanitizeFileKey(string rawKey)
    {
        if (string.IsNullOrEmpty(rawKey))
            return "empty";

        bool clean = true;
        for (int i = 0; i < rawKey.Length; i++)
        {
            char c = rawKey[i];
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_'))
            {
                clean = false;
                break;
            }
        }

        if (clean) return rawKey;

        var sb = new StringBuilder(rawKey.Length + 16);
        for (int i = 0; i < rawKey.Length; i++)
        {
            char c = rawKey[i];
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-')
                sb.Append(c);
            else
                sb.Append('_').Append(((int)c).ToString("X4"));
        }
        return sb.ToString();
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore cleanup failure on best-effort delete.
        }
    }

    public void Dispose()
    {
        lock (_debounceLock)
        {
            if (_disposed) return;
            _disposed = true;
            _pageSaveTimer?.Dispose();
            _pageSaveTimer = null;
            _viewSaveTimer?.Dispose();
            _viewSaveTimer = null;
        }

        _ioLock.Dispose();
    }

    private sealed record PendingPageSave(PageIndexEntry Page, byte[] ItemsJsonBytes, bool IsPenDown);
    private sealed record PendingViewSave(PageIndexEntry Page);
}

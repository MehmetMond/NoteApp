using Windows.UI;

namespace NotizenWinUI.Models;

/// <summary>
/// Exact NoteApp book cover color pair (light top gradient stop and dark bottom gradient stop).
/// Matches <c>BOOK_COLORS</c> in <c>app.js</c>.
/// </summary>
public readonly record struct BookCoverColor(
    string Key,
    string DisplayName,
    string LightHex,
    string DarkHex)
{
    public Color LightColor => AppPalette.ParseHex(LightHex);
    public Color DarkColor => AppPalette.ParseHex(DarkHex);
}

/// <summary>
/// Exact 9-color NoteApp bookshelf cover palette (<c>BOOK_COLORS</c> in <c>app.js</c>).
/// </summary>
public static class BookCoverPalette
{
    public const string DefaultBookName = "Meine Notizen";
    public const string DefaultColorKey = "blue";

    public static readonly IReadOnlyList<BookCoverColor> All =
    [
        new("blue",     "Blau",    "#5b8ce2", "#2b53a6"),
        new("red",      "Rot",     "#dc5f55", "#a3302d"),
        new("green",    "Grün",    "#4fa072", "#276445"),
        new("orange",   "Orange",  "#ef9446", "#bf5d1d"),
        new("purple",   "Lila",    "#9270d3", "#5b3c98"),
        new("teal",     "Petrol",  "#3a98a0", "#1a5c66"),
        new("pink",     "Rosa",    "#ea8aac", "#b9547e"),
        new("graphite", "Graphit", "#6a7079", "#33373e"),
        new("mustard",  "Senf",    "#e2b445", "#a87b12")
    ];

    public static BookCoverColor Resolve(string? key)
    {
        if (!string.IsNullOrEmpty(key))
        {
            for (int i = 0; i < All.Count; i++)
            {
                if (string.Equals(All[i].Key, key, StringComparison.Ordinal))
                    return All[i];
            }
        }
        return All[0];
    }

    public static bool IsValidKey(string? key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        for (int i = 0; i < All.Count; i++)
        {
            if (string.Equals(All[i].Key, key, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Selects a cover color not yet used on the shelf, or cycles through the palette (<c>freeColor</c> in <c>app.js</c>).
    /// </summary>
    public static string PickNextFreeColorKey(IEnumerable<string> usedKeys)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        int count = 0;
        foreach (string key in usedKeys)
        {
            used.Add(key);
            count++;
        }

        for (int i = 0; i < All.Count; i++)
        {
            if (!used.Contains(All[i].Key))
                return All[i].Key;
        }

        return All[count % All.Count].Key;
    }

    /// <summary>Matches <c>byCreated</c> comparator in <c>app.js</c> (creation timestamp ascending, then ID ordinal).</summary>
    public static int CompareByCreated(long createdA, string idA, long createdB, string idB)
    {
        int cmp = createdA.CompareTo(createdB);
        return cmp != 0 ? cmp : string.CompareOrdinal(idA, idB);
    }
}

/// <summary>
/// A notebook on the Home bookshelf (<c>books</c> store / <c>{ k: 'book' }</c> in Backup v3).
/// </summary>
public sealed class BookEntry
{
    public string Id { get; set; } = IdGenerator.NewId();
    public string Name { get; set; } = BookCoverPalette.DefaultBookName;
    public string ColorKey { get; set; } = BookCoverPalette.DefaultColorKey;
    public int Order { get; set; }
    public long CreatedMs { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long UpdatedMs { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public BookCoverColor CoverColor => BookCoverPalette.Resolve(ColorKey);

    public BookEntry Clone() => new()
    {
        Id = Id,
        Name = Name,
        ColorKey = ColorKey,
        Order = Order,
        CreatedMs = CreatedMs,
        UpdatedMs = UpdatedMs
    };
}

/// <summary>
/// Index entry for a single page inside a book (<c>index</c> store / <c>{ k: 'note' }</c> in Backup v3).
/// </summary>
public sealed class PageIndexEntry
{
    public string Id { get; set; } = IdGenerator.NewId();
    public string BookId { get; set; } = string.Empty;
    public string Name { get; set; } = "Seite 1";
    public long CreatedMs { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long UpdatedMs { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public BgPattern Background { get; set; } = BgPattern.Dots;
    public PaperConfig Paper { get; set; } = PaperConfig.CreateInfinite();

    /// <summary>
    /// Last saved viewport, or <c>null</c> on a brand-new DIN page (triggers fit-to-first-sheet on open).
    /// </summary>
    public ViewState? View { get; set; }

    /// <summary>
    /// Optional JPEG/PNG data URL thumbnail (<c>thumb</c>) used by <c>.notizen</c> Backup v3.
    /// </summary>
    public string? ThumbnailDataUrl { get; set; }

    public PageIndexEntry Clone() => new()
    {
        Id = Id,
        BookId = BookId,
        Name = Name,
        CreatedMs = CreatedMs,
        UpdatedMs = UpdatedMs,
        Background = Background,
        Paper = Paper.Clone(),
        View = View?.Clone(),
        ThumbnailDataUrl = ThumbnailDataUrl
    };
}

/// <summary>
/// Binary image metadata and payload (<c>images</c> store / <c>{ k: 'img' }</c> in Backup v3).
/// </summary>
public sealed class ImageRecord
{
    public const int LowResMaxWidth = 640;

    public string Id { get; set; } = IdGenerator.NewId();

    /// <summary>Owning page ID (<c>n</c> in IndexedDB / Backup v3).</summary>
    public string PageId { get; set; } = string.Empty;

    public string MimeType { get; set; } = "image/png";
    public int PixelWidth { get; set; }
    public int PixelHeight { get; set; }

    /// <summary>Full-resolution encoded image bytes (populated during import/export or on demand).</summary>
    public byte[]? FullBytes { get; set; }

    /// <summary>Optional downscaled preview bytes (max 640 px wide) for fast initial tile rendering.</summary>
    public byte[]? LowResBytes { get; set; }

    /// <summary>Optional path to the locally persisted binary file under <c>%LOCALAPPDATA%\NotizenWinUI\images\</c>.</summary>
    public string? LocalFilePath { get; set; }
}

/// <summary>
/// Complete library metadata container persisted in <c>library.json</c>.
/// </summary>
public sealed class LibrarySnapshot
{
    public List<BookEntry> Books { get; set; } = new();
    public List<PageIndexEntry> Pages { get; set; } = new();
    public List<CustomShapeTemplate> CustomShapes { get; set; } = new();
    public AppSettings Settings { get; set; } = new();
}

/// <summary>
/// Summary returned after restoring a <c>.notizen</c> backup archive (v1, v2, or v3).
/// </summary>
public sealed record BackupImportSummary(
    int BooksImported,
    int PagesRestored,
    int PagesUnchanged,
    int ShapesImported,
    int ImagesImported)
{
    public string FormatGermanSummary()
    {
        static string PagesWord(int n) => n == 1 ? "1 Seite" : $"{n} Seiten";
        static string ShapesWord(int n) => n == 1 ? "1 eigene Form" : $"{n} eigene Formen";

        var extras = new List<string>(2);
        if (BooksImported > 0)
            extras.Add(BooksImported == 1 ? "1 neues Buch" : $"{BooksImported} neue Bücher");
        if (ShapesImported > 0)
            extras.Add(ShapesWord(ShapesImported));

        string main = PagesRestored > 0 || PagesUnchanged == 0
            ? $"{PagesWord(PagesRestored)} wiederhergestellt"
            : "Alles war schon da";

        if (extras.Count > 0)
            main += $" ({string.Join(", ", extras)})";
        if (PagesUnchanged > 0 && PagesRestored > 0)
            main += $", {PagesWord(PagesUnchanged)} unverändert";

        return main;
    }
}

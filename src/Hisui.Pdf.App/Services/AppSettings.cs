namespace Hisui.Pdf.App.Services;

public sealed class AppSettings
{
    public List<string> RecentFiles { get; set; } = [];

    /// <summary>Files pinned to the top of the recent list, in pin order. Never trimmed.</summary>
    public List<string> PinnedFiles { get; set; } = [];

    /// <summary>When each recent or pinned file was last opened (shown in the recent list).</summary>
    public Dictionary<string, DateTime> RecentOpened { get; set; } = [];

    /// <summary>Cap on the (unpinned) recent files; the list is paged, so it can be long.</summary>
    public int MaxRecentFiles { get; set; } = 30;
    public int PreviewDpi { get; set; } = 150;

    /// <summary>Measuring tools: the scale last set, as "page length, page unit, real length, real unit" in invariant
    /// culture (e.g. "1,Centimeter,2,Meter"). Null = real size.</summary>
    public string? MeasureScale { get; set; }

    /// <summary>UI language code (e.g. "it", "en"). Null = use the base language.</summary>
    public string? Language { get; set; }

    /// <summary>Check GitHub for a newer release at startup.</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>Release tag the user chose to skip; not offered again at startup.</summary>
    public string? SkippedUpdateTag { get; set; }

    /// <summary>UI theme code: "System" (follow the OS), "Light" or "Dark".</summary>
    public string Theme { get; set; } = "System";

    /// <summary>Page view: false = one page at a time (wheel flips pages), true = pages stacked in one scroll.</summary>
    public bool ContinuousScroll { get; set; }

    /// <summary>Two pages side by side (in single-page and continuous view alike).</summary>
    public bool TwoPageSpread { get; set; }

    /// <summary>In the two-page view the first page (the cover) stands alone, then (2,3), (4,5), ...</summary>
    public bool SpreadCoverAlone { get; set; } = true;

    /// <summary>Last zoom fit: "None" (a zoom of the user's own), "Width", "Height" or "Page". A first start fits the
    /// page to the width of the window, so a document doesn't open cut off at the side.</summary>
    public string FitMode { get; set; } = "Width";

    /// <summary>Page display colours: "Off", "Night", "Sepia" or "Custom". Display only; never changes the document.</summary>
    public string PageColors { get; set; } = "Off";

    /// <summary>Custom page colours as #RRGGBB.</summary>
    public string? CustomPaperColor { get; set; }
    public string? CustomInkColor { get; set; }

    /// <summary>The floating pages-and-zoom bar shows page navigation only.</summary>
    public bool ViewBarCollapsed { get; set; }

    /// <summary>Where the pages-and-zoom bar was dragged to: its centre as a fraction (0..1) of the page area's width
    /// and height. Null: the default place, bottom centre.</summary>
    public double? ViewBarX { get; set; }
    public double? ViewBarY { get; set; }

    /// <summary>Thumbnail size in the Pages panel, as a scale of the standard 96×130 box
    /// (<see cref="ViewModels.ThumbnailSizes"/>: 0.75 to 2). Shared by every tab and window.</summary>
    public double ThumbnailSize { get; set; } = 1;

    /// <summary>Closing the last tab asks before closing the application.</summary>
    public bool ConfirmCloseLastTab { get; set; } = true;

    /// <summary>Form field alignment follows the last selected field instead of the first.</summary>
    public bool AlignToLastSelected { get; set; }

    /// <summary>Minutes between crash-recovery copies of documents with unsaved changes; 0 = off.</summary>
    public int AutoSaveMinutes { get; set; } = 2;

    /// <summary>An AI assistant connected through the app's MCP server may see which documents are open, read their
    /// text, open files and move to pages in this window. It never saves or changes a document.</summary>
    public bool AllowAssistantControl { get; set; } = true;

    /// <summary>OCR languages joined with '+', e.g. "ita+eng" (Tesseract syntax).</summary>
    public string? OcrLanguages { get; set; } = "ita+eng";

    /// <summary>The scanner, source ("Flatbed" / "Feeder"), colour mode ("Color" / "Grayscale" / "BlackAndWhite") and
    /// resolution last scanned with; null or 0 = the defaults.</summary>
    public string? ScanDeviceId { get; set; }
    public string? ScanSource { get; set; }
    public string? ScanColor { get; set; }
    public int ScanDpi { get; set; }

    /// <summary>A start with no file reopens the tabs that were open when the app was last closed.</summary>
    public bool RestoreSession { get; set; } = true;

    /// <summary>The tabs open now (all windows, in order), kept current while the app runs so a crash loses little.
    /// Files only: never a password, and never a file that needed one to open. Empty while
    /// <see cref="RestoreSession"/> is off.</summary>
    public List<SessionTab> SessionTabs { get; set; } = [];

    /// <summary>Index in <see cref="SessionTabs"/> of the tab that was in front.</summary>
    public int SessionSelectedTab { get; set; }

    /// <summary>Where each recent or pinned file was left (page and zoom), by path.</summary>
    public Dictionary<string, ReadingPosition> RecentPositions { get; set; } = [];
}

/// <summary>Where a document was left: its page (0-based) and the zoom (1 = 100%).</summary>
public sealed record ReadingPosition(int Page, double Zoom);

/// <summary>A tab of the last session: the file it showed and where it was left.</summary>
public sealed record SessionTab(string Path, int Page, double Zoom);

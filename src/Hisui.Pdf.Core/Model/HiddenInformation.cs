namespace Hisui.Pdf.Core.Model;

/// <summary>A kind of information a PDF can carry that is not (or not obviously) visible on its pages.</summary>
public enum HiddenInfoCategory
{
    /// <summary>The document information dictionary (/Info), XMP metadata streams (/Metadata, anywhere), the metadata
    /// inside image data (JPEG EXIF / XMP / IPTC / comments, JPEG 2000 metadata boxes), the trailer's entries other than
    /// the file structure's (a checksum, a tracking string, a reference: removed with what they refer to) and the file
    /// identifier (/ID, replaced by a random one on removal). JPEG metadata is removed from images with no other filter.
    /// Found but kept, and reported "not checked" so a removal is never called complete: other images that carry some,
    /// every JPEG 2000 image (its tile-part headers and unknown boxes are not read), JPEG data that can't be parsed to its
    /// end or whose Adobe segment or ICC profile holds more than its format accounts for, content that draws an inline
    /// JPEG or JPEG 2000 image or can't be decoded to tell, and a trailer that can't be read.</summary>
    Metadata,
    /// <summary>JavaScript and actions: /OpenAction, /AA (document, page, annotation, field), /Names /JavaScript,
    /// annotation and field actions other than the navigation of links and bookmarks, chained /Next actions, 3D scripts
    /// (/OnInstantiate), scripts in an XFA form (found here, removed only with <see cref="FormFields"/>).</summary>
    JavaScriptAndActions,
    /// <summary>Embedded files: /Names /EmbeddedFiles, file specifications with /EF, associated files (/AF), file
    /// attachment annotations, portfolios (/Collection).</summary>
    EmbeddedFiles,
    /// <summary>Comments and other annotations: every annotation except form widgets and links.</summary>
    Annotations,
    /// <summary>Form fields: widget annotations, the /AcroForm dictionary, XFA, the catalog's /Perms (certification and
    /// usage-rights signatures) and /DSS (the signatures' long-term validation data: certificates, OCSP, CRLs).</summary>
    FormFields,
    /// <summary>Optional content (layers) hidden in the default view. Reported only: removing the content drawn in
    /// them means rewriting content streams, which this version does not do.</summary>
    HiddenLayers,
    /// <summary>Pages whose visible area (crop box) is smaller than the page (media box): what is drawn outside is in
    /// the file but not shown. Removal cuts each page down to its visible area, so no viewer can show it again; the
    /// drawing operators stay in the content stream, so the outcome is never more than
    /// <see cref="SanitizeOutcome.PartlyRemoved"/>.</summary>
    OutsideVisibleArea,
    /// <summary>Page thumbnail images (/Thumb).</summary>
    Thumbnails,
    /// <summary>Private application data (/PieceInfo).</summary>
    PrivateData,
    /// <summary>Bookmarks (the /Outlines tree).</summary>
    Bookmarks,
    /// <summary>Link annotations.</summary>
    Links,
    /// <summary>Objects nothing refers to (the catalog, the document information and the trailer's entries are what
    /// refers), and earlier revisions kept by incremental updates. A sanitized file is always rewritten in full from what
    /// is referenced, so none of these is written; an object only the trailer refers to is referenced, and goes with the
    /// trailer's entry when <see cref="Metadata"/> is removed.</summary>
    UnreferencedData,
}

/// <summary>Why a document can't be sanitized (nothing was written).</summary>
public enum SanitizeRefusal
{
    /// <summary>Encrypted with permission restrictions: not rewritten without the permissions password.</summary>
    Encrypted,
    /// <summary>The trailer's /Info is no dictionary (<see cref="HiddenInfoReport.InfoDamaged"/>).</summary>
    InfoDamaged,
    /// <summary>An entry PDFsharp reads while opening a file for changes has the wrong type.</summary>
    StructureDamaged,
    /// <summary>Flattening was chosen, and the form fields have entries of the wrong type: removing them works.</summary>
    FormsNotFlattenable,
}

/// <summary>A document that can't be sanitized, and why (<see cref="Reason"/>, for a message in the user's language;
/// <see cref="Exception.Message"/> is English, for the log).</summary>
public sealed class SanitizeRefusedException(SanitizeRefusal reason, string message, Exception? inner = null)
    : InvalidOperationException(message, inner)
{
    public SanitizeRefusal Reason { get; } = reason;
}

/// <summary>What an inspection found of one category. <see cref="Details"/> are short descriptions taken from the file
/// (names, keys), at most <see cref="HiddenInfoFinding.MaxDetails"/>.</summary>
public sealed record HiddenInfoFinding(HiddenInfoCategory Category, int Count, IReadOnlyList<string> Details)
{
    public const int MaxDetails = 20;

    /// <summary>The walk that counted this stopped early (a structure deeper than the limit): the count is a lower bound.</summary>
    public bool Incomplete { get; init; }

    /// <summary>False for a category this app can only report (<see cref="HiddenInfoCategory.HiddenLayers"/>).</summary>
    public bool CanRemove => Category != HiddenInfoCategory.HiddenLayers;
}

/// <summary>An inspection of a document: one finding per category, in <see cref="HiddenInfoCategory"/> order.</summary>
public sealed record HiddenInfoReport(IReadOnlyList<HiddenInfoFinding> Findings)
{
    /// <summary>The bytes inspected are still encrypted (a file with permissions only, opened without a password): they
    /// can be inspected but not rewritten without the owner password, which this app does not bypass.</summary>
    public bool IsEncrypted { get; init; }

    /// <summary>The XFA form has scripts (or can't be read to tell): they go only with the form fields.</summary>
    public bool XfaScript { get; init; }

    /// <summary>The trailer's /Info is no dictionary: inspected (what it holds counts as unreferenced data), but the PDF
    /// writer can't open the file for changes, so it can't be sanitized.</summary>
    public bool InfoDamaged { get; init; }

    public HiddenInfoFinding this[HiddenInfoCategory category] => Findings.First(f => f.Category == category);
}

/// <summary>How form fields go when <see cref="HiddenInfoCategory.FormFields"/> is removed.</summary>
public enum FormFieldRemoval
{
    /// <summary>Values drawn into the page, then the fields removed (signature fields are removed without drawing).</summary>
    Flatten,
    /// <summary>Fields and their values removed.</summary>
    Remove,
}

/// <summary>What to remove. <see cref="HiddenInfoCategory.UnreferencedData"/> goes whatever is chosen (the file is
/// always rewritten); <see cref="HiddenInfoCategory.HiddenLayers"/> can't be chosen.</summary>
public sealed record SanitizeOptions
{
    public IReadOnlySet<HiddenInfoCategory> Remove { get; init; } = new HashSet<HiddenInfoCategory>();
    public FormFieldRemoval Forms { get; init; } = FormFieldRemoval.Flatten;
}

/// <summary>What happened to one category.</summary>
public enum SanitizeOutcome
{
    /// <summary>Not chosen: left as it was.</summary>
    NotSelected,
    /// <summary>Chosen, but there was none.</summary>
    NothingFound,
    /// <summary>Chosen and gone: the output, inspected again, has none.</summary>
    Removed,
    /// <summary>Chosen, but the output, inspected again, still has some (see the remaining finding).</summary>
    PartlyRemoved,
    /// <summary>This app can't remove it (it can't be chosen); left in the file.</summary>
    NotSupported,
}

/// <summary>A sanitized document: its bytes, the inspection of the input and of the output, and the outcome per category
/// (decided from the output's inspection, never assumed).</summary>
public sealed record SanitizeResult(
    byte[] Pdf,
    HiddenInfoReport Before,
    HiddenInfoReport After,
    IReadOnlyDictionary<HiddenInfoCategory, SanitizeOutcome> Outcomes);

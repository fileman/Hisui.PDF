using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>One page in the thumbnail strip. Knows where it came from (for thumbnail caching) plus
/// its display number, rendered thumbnail and on-screen rotation.</summary>
public partial class PageItemViewModel : ObservableObject
{
    public PageItemViewModel(int sourceDocumentId, int sourcePageIndex)
    {
        SourceDocumentId = sourceDocumentId;
        SourcePageIndex = sourcePageIndex;
    }

    public int SourceDocumentId { get; }

    public int SourcePageIndex { get; }

    [ObservableProperty]
    private int _pageNumber;

    /// <summary>The page's label (its page label, e.g. "iii" or "A-2", or its number when the document has none).</summary>
    [ObservableProperty]
    private string _label = "";

    /// <summary>Where the page's crop lies on its render (normalized, before the on-screen rotation); null when the page
    /// is not cropped (or its geometry is not read yet). The viewer shades what the crop hides.</summary>
    [ObservableProperty]
    private Hisui.Pdf.Core.Model.PdfRect? _cropFraction;

    [ObservableProperty]
    private IImage? _thumbnail;

    /// <summary>Resolution <see cref="Thumbnail"/> was rendered at (the thumbnails are drawn again when the size the
    /// user chose needs more).</summary>
    internal int ThumbDpi { get; set; } = ThumbnailSizes.DpiFor(ThumbnailSizes.Default);

    // Thumbnail slot: the page's own proportions fitted into a 96×130 box (1px border included) times the size the
    // user chose (ThumbScale). The box follows the page's visual orientation; the image keeps its unrotated size and
    // is rotated inside it.
    private const double ThumbBorder = ThumbnailSizes.Border;
    private double _thumbScale = ThumbnailSizes.Default;

    private double ThumbSlotWidth => ThumbnailSizes.SlotWidth(_thumbScale);

    private double ThumbSlotHeight => ThumbnailSizes.SlotHeight(_thumbScale);

    /// <summary>The thumbnail size in force (<see cref="ThumbnailSizes"/>).</summary>
    public double ThumbScale
    {
        get => _thumbScale;
        set
        {
            if (_thumbScale == value) return;
            _thumbScale = value;
            LabelMaxWidth = ThumbnailSizes.ColumnWidth(value) - 2;
            UpdateThumbSlot();
        }
    }

    [ObservableProperty]
    private double _thumbWidth = ThumbnailSizes.SlotWidth(ThumbnailSizes.Default) + ThumbBorder;

    [ObservableProperty]
    private double _thumbHeight = ThumbnailSizes.SlotHeight(ThumbnailSizes.Default) + ThumbBorder;

    [ObservableProperty]
    private double _imageWidth = ThumbnailSizes.SlotWidth(ThumbnailSizes.Default);

    [ObservableProperty]
    private double _imageHeight = ThumbnailSizes.SlotHeight(ThumbnailSizes.Default);

    /// <summary>The room the label under the thumbnail gets before it is trimmed: its column's width.</summary>
    [ObservableProperty]
    private double _labelMaxWidth = ThumbnailSizes.ColumnWidth(ThumbnailSizes.Default) - 2;

    /// <summary>The source bytes this page's overlays (fields, annotations, links, words) were last loaded from.</summary>
    internal byte[]? OverlaySource { get; set; }

    /// <summary>Full-size render, loaded lazily while the page is near the viewport in continuous view.</summary>
    [ObservableProperty]
    private IImage? _preview;

    /// <summary>Unrotated on-screen size in continuous view (base size x zoom); rotation is a layout transform.</summary>
    [ObservableProperty]
    private double _displayWidth;

    [ObservableProperty]
    private double _displayHeight;

    private Avalonia.Size _baseSize;
    private double _zoom = 1;

    /// <summary>Unrotated, unzoomed size of the page's full render (known or estimated before it is rendered).</summary>
    public Avalonia.Size BaseSize => _baseSize;

    public void SetBaseSize(Avalonia.Size size) { _baseSize = size; ApplySize(); }

    public void SetZoom(double zoom) { _zoom = zoom; ApplySize(); }

    private void ApplySize()
    {
        DisplayWidth = _baseSize.Width * _zoom;
        DisplayHeight = _baseSize.Height * _zoom;
    }

    /// <summary>Form widgets on this page (loaded with its preview) for the fill/layout overlay.</summary>
    [ObservableProperty]
    private IReadOnlyList<Hisui.Pdf.Core.Model.PdfFormWidget> _fields = [];

    /// <summary>The source bytes <see cref="Fields"/> were read from (null: none read); an edit naming widgets by
    /// index is refused when the source is no longer these bytes.</summary>
    internal byte[]? FieldsReadFrom { get; set; }

    /// <summary>Annotations placed on this page (selectable, movable, resizable and editable from the Annotate panel).</summary>
    [ObservableProperty]
    private IReadOnlyList<Hisui.Pdf.Core.Model.PlacedAnnotation> _placed = [];

    /// <summary>Link annotations on this page (clickable in normal viewing).</summary>
    [ObservableProperty]
    private IReadOnlyList<Hisui.Pdf.Core.Model.PdfLink> _links = [];

    /// <summary>The source bytes <see cref="Links"/> were read from (null: none read); a link deleted by its index
    /// is refused when the source is no longer these bytes.</summary>
    internal byte[]? LinksReadFrom { get; set; }

    /// <summary>Text words of this page in reading order (for mouse selection and copy).</summary>
    [ObservableProperty]
    private IReadOnlyList<Hisui.Pdf.Core.Model.TextWord> _words = [];

    /// <summary>Search matches on this page (continuous and two-page views), normalized over the unturned render.</summary>
    [ObservableProperty]
    private IReadOnlyList<SearchMark> _searchMarks = [];

#pragma warning disable MVVMTK0034
    /// <summary>Raised (as a property name) by <see cref="SetFieldValues"/>.</summary>
    internal const string FieldValuesChanged = "FieldValues";

    /// <summary>Updates <see cref="Fields"/> without rebuilding the live editors (they already show what was typed): only
    /// the shown values of calculated fields are refreshed (<see cref="FieldValuesChanged"/>).</summary>
    internal void SetFieldValues(IReadOnlyList<Hisui.Pdf.Core.Model.PdfFormWidget> fields)
    {
        _fields = fields;
        OnPropertyChanged(FieldValuesChanged);
    }
#pragma warning restore MVVMTK0034

    /// <summary>On-screen rotation in degrees (0/90/180/270). Baked into the PDF only on save.</summary>
    [ObservableProperty]
    private double _rotationAngle;

    partial void OnThumbnailChanged(IImage? value) => UpdateThumbSlot();

    partial void OnRotationAngleChanged(double value) => UpdateThumbSlot();

    private void UpdateThumbSlot()
    {
        if (Thumbnail is not { } image || image.Size.Width <= 0 || image.Size.Height <= 0)
        {
            ThumbWidth = ThumbSlotWidth + ThumbBorder;
            ThumbHeight = ThumbSlotHeight + ThumbBorder;
            ImageWidth = ThumbSlotWidth;
            ImageHeight = ThumbSlotHeight;
            return;
        }

        var (w, h) = (image.Size.Width, image.Size.Height);
        var rotated = RotationAngle % 180 != 0;
        // Visual size after rotation decides the fit; the image itself is laid out unrotated.
        var (visualW, visualH) = rotated ? (h, w) : (w, h);
        var scale = Math.Min(ThumbSlotWidth / visualW, ThumbSlotHeight / visualH);
        var (imgW, imgH) = (Math.Round(w * scale), Math.Round(h * scale));
        var (boxW, boxH) = rotated ? (imgH, imgW) : (imgW, imgH);

        ImageWidth = imgW;
        ImageHeight = imgH;
        ThumbWidth = boxW + ThumbBorder;
        ThumbHeight = boxH + ThumbBorder;
    }
}

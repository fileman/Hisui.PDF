using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>A choice of a comments filter: <paramref name="Value"/> null = no filter ("all").</summary>
public sealed record CommentFilterOption(string? Value, string Label)
{
    public override string ToString() => Label;
}

// Comments panel: filters (author, type, pages), order and the summary export of what is shown.
public partial class MainViewModel
{
    /// <summary>PDF subtypes with a name of their own in the dictionaries (<c>Comments.Type.*</c>); any other is
    /// shown as written in the file.</summary>
    private static readonly HashSet<string> NamedCommentTypes =
    [
        "Text", "FreeText", "Highlight", "Underline", "StrikeOut", "Squiggly", "Square", "Circle", "Line", "Ink",
        "Stamp", "Polygon", "PolyLine", "Caret", "FileAttachment",
    ];

    /// <summary>The comments the panel lists: <see cref="CommentList"/> through the filters, in the chosen order.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCommentsCommand))]
    private IReadOnlyList<CommentItem> _visibleComments = [];

    [ObservableProperty] private IReadOnlyList<CommentFilterOption> _commentAuthorOptions = [];
    [ObservableProperty] private IReadOnlyList<CommentFilterOption> _commentTypeOptions = [];

    /// <summary>Null (as the "all" option) = every author.</summary>
    [ObservableProperty] private CommentFilterOption? _selectedCommentAuthor;

    /// <summary>Null (as the "all" option) = every type.</summary>
    [ObservableProperty] private CommentFilterOption? _selectedCommentType;

    /// <summary>Pages to show, as typed ("1-3, 7"); empty = all.</summary>
    [ObservableProperty] private string _commentPageFilter = "";

    /// <summary>The page filter is not a range of this document's pages: it is not applied.</summary>
    [ObservableProperty] private bool _isCommentPageFilterInvalid;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CommentSortIndex))]
    private CommentSort _commentSort;

    /// <summary><see cref="CommentSort"/> for a list's SelectedIndex.</summary>
    public int CommentSortIndex
    {
        get => (int)CommentSort;
        set { if (Enum.IsDefined((CommentSort)value)) CommentSort = (CommentSort)value; } // -1 while a list is rebuilt
    }

    /// <summary>"3 of 12 comments".</summary>
    public string CommentCountText => _loc.Format("Comments.Count", VisibleComments.Count, CommentList.Count);

    /// <summary>The document has comments, and the filters hide them all.</summary>
    public bool IsCommentFilterResultEmpty => CommentList.Count > 0 && VisibleComments.Count == 0;

    public bool HasCommentFilters =>
        SelectedCommentAuthor?.Value is not null || SelectedCommentType?.Value is not null || !string.IsNullOrWhiteSpace(CommentPageFilter);

    private bool _updatingCommentView;

    partial void OnSelectedCommentAuthorChanged(CommentFilterOption? value) => OnCommentFilterChanged();
    partial void OnSelectedCommentTypeChanged(CommentFilterOption? value) => OnCommentFilterChanged();
    partial void OnCommentPageFilterChanged(string value) => OnCommentFilterChanged();
    partial void OnCommentSortChanged(CommentSort value) => OnCommentFilterChanged();

    private void OnCommentFilterChanged()
    {
        if (_updatingCommentView) return;
        ApplyCommentView(SelectedComment);
    }

    [RelayCommand(CanExecute = nameof(HasCommentFilters))]
    private void ClearCommentFilters()
    {
        var keep = SelectedComment;
        _updatingCommentView = true;
        try
        {
            SelectedCommentAuthor = CommentAuthorOptions.FirstOrDefault();
            SelectedCommentType = CommentTypeOptions.FirstOrDefault();
            CommentPageFilter = "";
        }
        finally { _updatingCommentView = false; }
        ApplyCommentView(keep);
    }

    /// <summary>The name shown for a comment's PDF subtype.</summary>
    internal string CommentTypeName(string subtype) =>
        NamedCommentTypes.Contains(subtype) ? _loc["Comments.Type." + subtype] : subtype;

    /// <summary>
    /// The filter choices for the comments now in the document (a chosen one that is no longer there falls back to
    /// "all"), then the list. Also after a language change: the choices' names are translated.
    /// </summary>
    private void RebuildCommentFilters(CommentItem? keep)
    {
        var author = SelectedCommentAuthor?.Value;
        var type = SelectedCommentType?.Value;
        var authors = new List<CommentFilterOption> { new(null, _loc["Comments.Filter.AllAuthors"]) };
        authors.AddRange(CommentList.Select(c => c.Comment.Author ?? "").Distinct()
            .OrderBy(a => a.Length == 0).ThenBy(a => a, StringComparer.CurrentCultureIgnoreCase)
            .Select(a => new CommentFilterOption(a, a.Length == 0 ? _loc["Comments.Filter.NoAuthor"] : a)));
        var types = new List<CommentFilterOption> { new(null, _loc["Comments.Filter.AllTypes"]) };
        types.AddRange(CommentList.Select(c => c.Comment.Subtype).Distinct()
            .Select(s => new CommentFilterOption(s, CommentTypeName(s)))
            .OrderBy(o => o.Label, StringComparer.CurrentCultureIgnoreCase));

        _updatingCommentView = true;
        try
        {
            // A list bound to the choices drops its selection when they are replaced: the selection is set after them.
            CommentAuthorOptions = authors;
            SelectedCommentAuthor = authors.FirstOrDefault(o => o.Value == author) ?? authors[0];
            CommentTypeOptions = types;
            SelectedCommentType = types.FirstOrDefault(o => o.Value == type) ?? types[0];
        }
        finally { _updatingCommentView = false; }
        ApplyCommentView(keep);
    }

    /// <summary>Filters and orders <see cref="CommentList"/> into <see cref="VisibleComments"/>. <paramref name="keep"/>
    /// stays selected when it is still listed (a list bound to the comments drops its selection when they change).</summary>
    private void ApplyCommentView(CommentItem? keep)
    {
        IsCommentPageFilterInvalid = !CommentQuery.TryParsePages(CommentPageFilter, Pages.Count, out var pages);
        var filter = new CommentFilter(SelectedCommentAuthor?.Value, SelectedCommentType?.Value, pages);
        VisibleComments = CommentQuery.Apply(CommentList, c => c.Page.PageNumber, c => c.Comment, filter, CommentSort);
        SelectedComment = keep is null ? null
            : VisibleComments.FirstOrDefault(c => ReferenceEquals(c.Page, keep.Page) && c.Comment.AnnotIndex == keep.Comment.AnnotIndex);
        OnPropertyChanged(nameof(CommentCountText));
        OnPropertyChanged(nameof(IsCommentFilterResultEmpty));
        OnPropertyChanged(nameof(HasCommentFilters));
        ClearCommentFiltersCommand.NotifyCanExecuteChanged();
    }

    private bool CanExportComments => VisibleComments.Count > 0;

    /// <summary>Writes a summary of the comments shown (page, type, author, date, text) to a CSV or text file.</summary>
    [RelayCommand(CanExecute = nameof(CanExportComments))]
    private async Task ExportCommentsAsync()
    {
        if (VisibleComments.Count == 0 || ChooseAsync is null) return;
        var rows = VisibleComments
            .Select(c => new CommentSummaryRow(c.Page.PageNumber, CommentTypeName(c.Comment.Subtype), c.Comment.Author, c.Comment.Modified, c.Comment.Text))
            .ToList();
        var count = CommentCountText;

        var choice = await ChooseAsync(_loc["Comments.Export.Format"], ["CSV", _loc["Comments.Export.Text"]]);
        if (choice < 0) return;
        var csv = choice == 0;
        var ext = csv ? ".csv" : ".txt";
        var document = _currentPath is null ? null : Path.GetFileName(_currentPath);
        var baseName = _loc.Format("Comments.Export.FileName", document is null ? "pdf" : Path.GetFileNameWithoutExtension(document));
        var path = await _dialogs.SaveFileAsync(baseName + ext, ext, _loc[csv ? "Picker.CsvType" : "Picker.TextType"]);
        if (path is null) return;

        var labels = new CommentSummaryLabels(_loc["Comments.Column.Page"], _loc["Comments.Column.Type"],
            _loc["Comments.Column.Author"], _loc["Comments.Column.Date"], _loc["Comments.Column.Text"]);
        var content = csv
            ? CommentQuery.ToCsv(rows, labels, _loc.Culture.TextInfo.ListSeparator)
            : CommentQuery.ToText(rows, labels, document is null ? _loc["Comments.Section"] : _loc.Format("Comments.Export.Title", document), count);
        // With a byte-order mark: a spreadsheet reads the accented letters of a CSV as UTF-8 only then.
        var data = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(content)).ToArray();
        try
        {
            var outcome = await WriteOutputAsync(path, MostRestrictiveSourceZone(), DocumentOutputPassword(), OutputKind.NotPdf, data, CancellationToken.None);
            StatusMessage = OutputProtections.Notice(_loc, _loc.Format("Status.Saved", Path.GetFileName(path)), outcome);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = _loc.Format("Status.Error", ex.Message);
        }
    }
}

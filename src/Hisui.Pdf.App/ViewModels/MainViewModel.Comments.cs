using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>One row of the comments panel.</summary>
public sealed record CommentItem(PdfComment Comment, PageItemViewModel Page, bool IsReply)
{
    public string Header => $"{Page.PageNumber} · {Comment.Author ?? "—"}{(Comment.Modified is { } m ? " · " + m.ToString("g") : "")}";
    public string Text => Comment.Text.Length > 0 ? Comment.Text : "(" + Comment.Subtype + ")";
    public Avalonia.Thickness Indent => new(IsReply ? 16 : 0, 0, 0, 0);

    /// <summary>The source bytes the comment was listed from; an edit of it on other bytes is refused as stale
    /// (its index may name another annotation there).</summary>
    internal byte[]? ListedFrom { get; init; }
}

public partial class MainViewModel
{
    /// <summary>Real PDF comments of the document (Comments panel), threads in page order with replies under their parent.</summary>
    [ObservableProperty] private IReadOnlyList<CommentItem> _commentList = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReplyToCommentCommand), nameof(EditCommentCommand), nameof(DeleteCommentCommand))]
    private CommentItem? _selectedComment;

    public bool IsCommentsPanel => IsToolPanelOpen && RibbonTab == RibbonTab.Comments;

    /// <summary>Set by the view: asks for a text (title, initial text, multi-line); null = cancelled.</summary>
    public Func<string, string, bool, Task<string?>>? PromptTextAsync { get; set; }

    private static string CommentAuthor => Environment.UserName;
    private long _commentsVersion = -1;
    private object? _commentsSession; // the session the list was read from: another document may be at the same version
    private int _commentsRead; // counts the reads started: only the last one started may fill the list

    partial void OnSelectedCommentChanged(CommentItem? value)
    {
        if (value is not null && !ReferenceEquals(SelectedPage, value.Page)) SelectedPage = value.Page;
    }

    /// <summary>Re-reads the comments when the document changed since the last read. Read with the panel closed too:
    /// the page's comment icons are clickable then (they open the panel on the comment), so their places are needed.</summary>
    private async Task RefreshCommentsAsync(bool force = false)
    {
        if (_session is null) { _commentsRead++; CommentList = []; _commentsSession = null; RebuildCommentFilters(null); return; }
        if (!force && ReferenceEquals(_commentsSession, _session) && _commentsVersion == _session.Version) return;
        _commentsSession = _session;
        _commentsVersion = _session.Version;
        var read = ++_commentsRead;
        try
        {
            var keep = SelectedComment; // read first: a list bound to the comments drops its selection when they change
            var items = new List<CommentItem>();
            foreach (var id in _session.Pages.Select(p => p.SourceDocumentId).Distinct().ToList())
            {
                var bytes = _session.GetSource(id);
                var comments = await _commentService.ReadCommentsAsync(bytes);
                foreach (var page in Pages.Where(p => p.SourceDocumentId == id))
                {
                    var onPage = comments.Where(c => c.PageIndex == page.SourcePageIndex).ToList();
                    void Add(PdfComment c, bool reply)
                    {
                        items.Add(new CommentItem(c, page, reply) { ListedFrom = bytes });
                        foreach (var r in onPage.Where(x => x.InReplyTo == c.AnnotIndex)) Add(r, true);
                    }
                    foreach (var c in onPage.Where(c => c.InReplyTo is null)) Add(c, false);
                }
            }
            // A read started after this one (the document changed again, or was closed) is the one to show: two
            // edits in a row start two reads, and this older one may end last and would put the old comments back.
            if (read != _commentsRead) return;
            CommentList = items.OrderBy(i => i.Page.PageNumber).ToList(); // stable: threads stay together
            RebuildCommentFilters(keep);
        }
        catch (Exception ex)
        {
            StatusMessage = _loc.Format("Status.Error", ex.Message);
        }
    }

    /// <summary>A comment's icon was clicked on the page: the Comments panel opens (if closed) with it selected, so its
    /// text shows.</summary>
    public void ShowComment(CommentItem item)
    {
        if (!IsCommentsPanel)
        {
            RibbonTab = RibbonTab.Comments;
            IsToolPanelOpen = true;
        }
        if (!VisibleComments.Contains(item)) ClearCommentFilters(); // hidden by a filter: the panel could not show it
        SelectedComment = item;
    }

    public Task AddCommentAsync(PageItemViewModel page, PdfRect at, string text) =>
        EditCommentsAsync(page, src => _commentService.AddCommentAsync(src, page.SourcePageIndex, at, text, CommentAuthor), byIndex: false);

    /// <summary>Comments can be added now: a document is open and the tab is not busy.</summary>
    public bool CanAddComment => _session is not null && !IsBusy;

    /// <summary>
    /// Asks for a comment's text and adds it on <paramref name="page"/> at <paramref name="at"/> (#85: on selected text
    /// or a captured area). <paramref name="quote"/>, the text commented on, is shown in the prompt and not stored.
    /// True when a comment was added.
    /// </summary>
    public async Task<bool> AddCommentWithPromptAsync(PageItemViewModel page, PdfRect at, string? quote = null)
    {
        if (PromptTextAsync is null || !CanAddComment) return false;
        var title = string.IsNullOrWhiteSpace(quote) ? _loc["Comments.Add"]
            : _loc.Format("Comments.AddOn", Shorten(quote.ReplaceLineEndings(" "), 60));
        var text = await PromptTextAsync(title, "", true);
        if (string.IsNullOrWhiteSpace(text)) return false;
        await AddCommentAsync(page, at, text);
        return true;

        static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";
    }

    public Task MoveCommentAsync(CommentItem item, double dx, double dy) =>
        EditCommentsAsync(item.Page, src => _commentService.MoveAsync(src, item.Page.SourcePageIndex, item.Comment.AnnotIndex, dx, dy), item.ListedFrom);

    [RelayCommand(CanExecute = nameof(HasSelectedComment))]
    private async Task ReplyToCommentAsync()
    {
        if (SelectedComment is not { } item || PromptTextAsync is null) return;
        var text = await PromptTextAsync(_loc["Comments.Reply"], "", true);
        if (string.IsNullOrWhiteSpace(text)) return;
        var parent = item.Comment.InReplyTo ?? item.Comment.AnnotIndex; // replies thread under the top comment
        await EditCommentsAsync(item.Page, src => _commentService.ReplyAsync(src, item.Page.SourcePageIndex, parent, text, CommentAuthor), item.ListedFrom);
    }

    [RelayCommand(CanExecute = nameof(HasSelectedComment))]
    private async Task EditCommentAsync()
    {
        if (SelectedComment is not { } item || PromptTextAsync is null) return;
        var text = await PromptTextAsync(_loc["Comments.Edit"], item.Comment.Text, true);
        if (text is null || text == item.Comment.Text) return;
        await EditCommentsAsync(item.Page, src => _commentService.SetTextAsync(src, item.Page.SourcePageIndex, item.Comment.AnnotIndex, text), item.ListedFrom);
    }

    [RelayCommand(CanExecute = nameof(HasSelectedComment))]
    private async Task DeleteCommentAsync()
    {
        if (SelectedComment is not { } item) return;
        SelectedComment = null;
        await EditCommentsAsync(item.Page, src => _commentService.DeleteAsync(src, item.Page.SourcePageIndex, item.Comment.AnnotIndex), item.ListedFrom);
    }

    private bool HasSelectedComment => SelectedComment is not null;

    /// <param name="listed">For an edit of a listed comment (by its index), the bytes it was listed from; when
    /// the source is other bytes now nothing is done (<c>Status.EditStale</c>) and the list is read again.</param>
    private async Task EditCommentsAsync(PageItemViewModel page, Func<byte[], Task<byte[]>> edit, byte[]? listed = null, bool byIndex = true)
    {
        if (_session is not { } session) return;
        await _fieldGate.WaitAsync(); // same ordering as field edits: both rewrite the source in place
        try
        {
            var id = page.SourceDocumentId;
            var source = session.GetSource(id);
            if (byIndex && !ReferenceEquals(listed, source))
            {
                StatusMessage = _loc["Status.EditStale"];
                await RefreshCommentsAsync(force: true);
                return;
            }
            var updated = await edit(source);
            // A busy edit (a redaction) replaced the source meanwhile: this one would undo it.
            if (!IsCurrentSource(session, id, source)) { StatusMessage = _loc["Status.EditStale"]; return; }
            session.UpdateSource(id, updated);
            RefreshSourceRenders(id);
            await RenderThumbnailsAsync();
            await UpdatePreviewAsync(SelectedPage);
            if (!ReferenceEquals(page, SelectedPage)) EnsurePagePreview(page);
            RaiseCanExecute();
            await RefreshCommentsAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = EditErrorText(ex);
        }
        finally
        {
            _fieldGate.Release();
        }
    }
}

namespace Hisui.Pdf.App.ViewModels;

/// <summary>What an AI assistant (through the app's MCP server, see MainWindow.Assistant.cs) may do with this tab:
/// look and navigate. Nothing here edits or saves the document.</summary>
public partial class MainViewModel
{
    /// <summary>Shows the page with this 1-based number. False when the document has no such page.</summary>
    public bool GoToPageNumber(int oneBased)
    {
        if (oneBased < 1 || oneBased > Pages.Count) return false;
        GoToPage(oneBased - 1);
        return true;
    }

    /// <summary>A search run for the assistant: zero-based pages with matches, and the page of the match shown.</summary>
    public sealed record AssistantFind(int Matches, IReadOnlyList<int> Pages, int? ShownPage);

    /// <summary>Searches as the find bar does (bar opened, matches highlighted, first match shown). Null when the
    /// search did not run: no document, or another operation is in flight.</summary>
    public async Task<AssistantFind?> FindForAssistantAsync(string query, bool matchCase, bool wholeWord)
    {
        if (!HasDocument || IsBusy) return null;
        SearchMatchCase = matchCase;
        SearchWholeWord = wholeWord;
        SearchQuery = query;
        IsFindVisible = true;
        _lastSearchSignature = null; // a fresh search, not "next match" of the same query
        await SearchCommand.ExecuteAsync(null);
        if (_lastSearchSignature is null) return null; // refused, cancelled or failed: the status bar says why

        return new AssistantFind(_results.Count,
            [.. _results.Select(r => r.PageIndex).Distinct().Order()],
            _currentMatch >= 0 && _currentMatch < _results.Count ? _results[_currentMatch].PageIndex : null);
    }

    /// <summary>
    /// The text of the pages at <paramref name="indices"/> of the document as it is now (unsaved edits included), in
    /// that order, stopping once more than <paramref name="maxChars"/> characters are read. Null when it did not run.
    /// </summary>
    public async Task<IReadOnlyList<(int Index, string Text)>?> ReadTextForAssistantAsync(IReadOnlyList<int> indices, int maxChars)
    {
        if (!HasDocument || IsBusy) return null;
        var read = new List<(int, string)>();
        var ran = await RunBusyAsync(_loc["Status.ReadingPages"], async ct =>
        {
            var current = await _pageService.BuildFromSessionAsync(_session!, ct);
            var total = 0;
            foreach (var index in indices)
            {
                if (total > maxChars) break;
                var text = await _textExtractor.ExtractTextAsync(current, index, ct);
                read.Add((index, text));
                total += text.Length;
            }
        });
        return ran ? read : null;
    }
}

namespace Hisui.Pdf.Core.Model;

/// <summary>
/// A match with a little of the text around it, for a list of search results: <see cref="Before"/> and
/// <see cref="After"/> are cut at word boundaries and start/end with an ellipsis where the text goes on.
/// </summary>
public sealed record TextSnippet(string Before, string Match, string After)
{
    public const string Ellipsis = "…";

    /// <summary>Characters of context kept before a match: short, so the match stays in view in a narrow list.</summary>
    public const int DefaultBefore = 28;

    /// <summary>Characters of context kept after a match.</summary>
    public const int DefaultAfter = 60;

    /// <summary>
    /// The snippet of <paramref name="text"/> around the range [<paramref name="start"/>, <paramref name="end"/>):
    /// at most <paramref name="before"/> characters ahead of it and <paramref name="after"/> behind it. A word the
    /// limit cuts through is left out whole, unless it is the only context there is.
    /// </summary>
    public static TextSnippet Around(string text, int start, int end, int before = DefaultBefore, int after = DefaultAfter)
    {
        ArgumentNullException.ThrowIfNull(text);
        start = Math.Clamp(start, 0, text.Length);
        end = Math.Clamp(end, start, text.Length);
        return new TextSnippet(Leading(text, start, Math.Max(0, before)), text[start..end], Trailing(text, end, Math.Max(0, after)));
    }

    private static string Leading(string text, int start, int max)
    {
        var from = Math.Max(0, start - max);
        if (from == 0) return text[..start];
        // Cut mid-word: start at the next word instead (keeping the cut word only when nothing else is left).
        if (!char.IsWhiteSpace(text[from - 1]) && !char.IsWhiteSpace(text[from]))
        {
            var space = text.IndexOf(' ', from, start - from);
            if (space >= 0 && space + 1 < start) from = space + 1;
        }
        while (from < start && char.IsWhiteSpace(text[from])) from++;
        return Ellipsis + text[from..start];
    }

    private static string Trailing(string text, int end, int max)
    {
        var to = Math.Min(text.Length, end + max);
        if (to == text.Length) return text[end..];
        if (!char.IsWhiteSpace(text[to - 1]) && !char.IsWhiteSpace(text[to]))
        {
            var space = to - end > 0 ? text.LastIndexOf(' ', to - 1, to - end) : -1;
            if (space > end) to = space;
        }
        while (to > end && char.IsWhiteSpace(text[to - 1])) to--;
        return text[end..to] + Ellipsis;
    }
}

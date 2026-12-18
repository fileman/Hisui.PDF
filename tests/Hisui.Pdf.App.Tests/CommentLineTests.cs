using Hisui.Pdf.App.Views;
using Hisui.Pdf.Core.Model;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>A comment on selected text is placed beside the whole line the selection starts on, not at the selection's
/// own end (where it covered the rest of the line), and not across a column gutter.</summary>
public class CommentLineTests
{
    private static TextWord W(string text, double left, double right, double top = 0.10, double bottom = 0.115) =>
        new() { Text = text, BoundingBox = new PdfRect(left, top, right, bottom) };

    [Fact]
    public void TheLine_RunsToTheLastWordOfTheColumn_BothWays()
    {
        // Left column "uno due tre quattro", right column "colonna destra" past a wide gutter; then the next line.
        IReadOnlyList<TextWord> words =
        [
            W("uno", 0.10, 0.14), W("due", 0.15, 0.19), W("tre", 0.20, 0.24), W("quattro", 0.25, 0.33),
            W("colonna", 0.55, 0.65), W("destra", 0.66, 0.74),
            W("sotto", 0.10, 0.16, 0.12, 0.135),
        ];

        var line = TextSelectionLayer.LineOf(words, 1, Math.Sqrt(2)); // "due" selected

        Assert.Equal(0.10, line.Left, 6);  // back to the line's start
        Assert.Equal(0.33, line.Right, 6); // on to its end, not to the other column
        Assert.Equal(0.10, line.Top, 6);
        Assert.Equal(0.115, line.Bottom, 6); // not the line below
    }
}

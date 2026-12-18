using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Core.Services;
using Hisui.Pdf.Core.Tests.Fixtures;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>#83: "find and redact" searches only the page text; the places it does not search are read for the same
/// patterns so the confirmation can say what is found there (and not redacted).</summary>
public class PatternsOutsidePageTextTests
{
    private const string Email = "ada@example.com";
    private static readonly IReadOnlyList<System.Text.RegularExpressions.Regex> Patterns = [RedactionPatterns.Builtin["Email"]];

    private static byte[] Doc(string pageAnnots, string catalogExtra = "", params (int Id, string Body)[] objects)
    {
        var raw = new RawPdf().Obj(1, $"<< /Type /Catalog /Pages 2 0 R {catalogExtra} >>")
            .Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [0 0 300 300] >>")
            .Obj(3, $"<< /Type /Page /Parent 2 0 R /Annots [{pageAnnots}] >>");
        foreach (var (id, body) in objects) raw.Obj(id, body);
        return raw.BuildClassic(1);
    }

    [Fact]
    public void Nothing_WhenThePlacesHoldNoMatch()
    {
        var pdf = Doc("10 0 R", "", (10, "<< /Type /Annot /Subtype /Text /Rect [0 0 10 10] /Contents (nothing here) >>"));
        Assert.Equal(OutsideTextMatches.None, PatternsOutsidePageText.Find(pdf, Patterns));
    }

    [Fact]
    public void A_comment_counts_once_even_with_the_address_in_its_text_and_rich_text()
    {
        var pdf = Doc("10 0 R", "", (10, $"<< /Type /Annot /Subtype /Text /Rect [0 0 10 10] /Contents (write to {Email}) /RC (<body>{Email}</body>) >>"));
        Assert.Equal(new OutsideTextMatches(1, 0, 0, 0), PatternsOutsidePageText.Find(pdf, Patterns));
    }

    [Fact]
    public void A_field_value_and_a_choice_option_are_found_through_the_field_tree()
    {
        var pdf = Doc("11 0 R", "/AcroForm << /Fields [10 0 R 12 0 R] >>",
            (10, "<< /T (Parent) /Kids [11 0 R] >>"),
            (11, $"<< /Type /Annot /Subtype /Widget /Parent 10 0 R /FT /Tx /T (Mail) /V ({Email}) /Rect [0 0 10 10] >>"),
            (12, $"<< /FT /Ch /T (Pick) /Opt [(one) [(x) ({Email})]] >>"));
        Assert.Equal(new OutsideTextMatches(0, 2, 0, 0), PatternsOutsidePageText.Find(pdf, Patterns));
    }

    [Fact]
    public void A_link_address_is_found_also_in_a_next_action()
    {
        var pdf = Doc("10 0 R", "",
            (10, "<< /Type /Annot /Subtype /Link /Rect [0 0 10 10] /A << /S /GoTo /D [3 0 R /Fit] /Next 11 0 R >> >>"),
            (11, $"<< /S /URI /URI (mailto:{Email}) >>"));
        Assert.Equal(new OutsideTextMatches(0, 0, 1, 0), PatternsOutsidePageText.Find(pdf, Patterns));
    }

    [Fact]
    public void An_attached_files_description_is_found_but_not_its_content()
    {
        var pdf = Doc("", "/Names << /EmbeddedFiles << /Names [(a.txt) 10 0 R (b.txt) 11 0 R] >> >>",
            (10, $"<< /Type /Filespec /F (a.txt) /Desc (sent by {Email}) >>"),
            (11, "<< /Type /Filespec /F (b.txt) >>"));
        Assert.Equal(new OutsideTextMatches(0, 0, 0, 1), PatternsOutsidePageText.Find(pdf, Patterns));
    }

    [Fact]
    public void A_cyclic_field_tree_ends()
    {
        var pdf = Doc("", "/AcroForm << /Fields [10 0 R] >>",
            (10, $"<< /T (A) /Kids [11 0 R] /V ({Email}) >>"),
            (11, "<< /T (B) /Kids [10 0 R] >>"));
        Assert.Equal(new OutsideTextMatches(0, 1, 0, 0), PatternsOutsidePageText.Find(pdf, Patterns));
    }

    [Fact]
    public void Cancellation_is_honoured()
    {
        var pdf = Doc("", "/AcroForm << /Fields [10 0 R] >>", (10, $"<< /T (A) /V ({Email}) >>"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => PatternsOutsidePageText.Find(pdf, Patterns, cts.Token));
    }
}

using Hisui.Pdf.App.Services;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>The command line of the Explorer menu contract (CommandLineActions): an action switch applies to every file
/// after it until the next switch; files before any switch open; an unknown switch or value is ignored, never taken
/// for a file.</summary>
public class CommandLineActionsTests
{
    private List<string> Ignored = [];

    private IReadOnlyList<LaunchAction> Parse(params string[] args)
    {
        Ignored = [];
        return CommandLineActions.Parse(args, Ignored.Add);
    }

    private static void AssertAction(LaunchAction action, LaunchActionKind kind, string? format, params string[] files)
    {
        Assert.Equal(kind, action.Kind);
        Assert.Equal(format, action.Format);
        Assert.Equal(files, action.Files);
    }

    [Fact]
    public void FilesWithoutASwitch_AreOpened_InOrder()
    {
        var actions = Parse(@"C:\a.pdf", @"C:\b.pdf");
        AssertAction(Assert.Single(actions), LaunchActionKind.Open, null, @"C:\a.pdf", @"C:\b.pdf");
        Assert.Empty(Ignored);
    }

    [Theory]
    [InlineData("--merge", LaunchActionKind.Merge)]
    [InlineData("--compress", LaunchActionKind.Compress)]
    [InlineData("--ocr", LaunchActionKind.Ocr)]
    [InlineData("--pdfa", LaunchActionKind.PdfA)]
    [InlineData("--print", LaunchActionKind.Print)]
    [InlineData("--batch", LaunchActionKind.Batch)]
    [InlineData("--MERGE", LaunchActionKind.Merge)]
    public void ASwitch_TakesEveryFileAfterIt(string option, LaunchActionKind kind)
    {
        var actions = Parse(option, "a.pdf", "b.pdf", "c.pdf");
        AssertAction(Assert.Single(actions), kind, null, "a.pdf", "b.pdf", "c.pdf");
    }

    [Theory]
    [InlineData("docx")]
    [InlineData("txt")]
    [InlineData("png")]
    [InlineData("xlsx")]
    [InlineData("pptx")]
    public void Convert_TakesEveryContractFormat(string format)
    {
        AssertAction(Assert.Single(Parse("--convert", format, "a.pdf")), LaunchActionKind.Convert, format, "a.pdf");
        AssertAction(Assert.Single(Parse("--convert", format.ToUpperInvariant(), "a.pdf")), LaunchActionKind.Convert, format, "a.pdf");
    }

    [Fact]
    public void ASwitch_LastsUntilTheNext_AndFilesBeforeAnyOpen()
    {
        var actions = Parse("x.pdf", "--merge", "a.pdf", "b.pdf", "--convert", "xlsx", "c.pdf", "--compress", "d.pdf");
        Assert.Equal(4, actions.Count);
        AssertAction(actions[0], LaunchActionKind.Open, null, "x.pdf");
        AssertAction(actions[1], LaunchActionKind.Merge, null, "a.pdf", "b.pdf");
        AssertAction(actions[2], LaunchActionKind.Convert, "xlsx", "c.pdf");
        AssertAction(actions[3], LaunchActionKind.Compress, null, "d.pdf");
    }

    [Fact]
    public void ConvertWithAnUnknownFormat_IsIgnored_ItsValueIsNoFile_AndTheFilesAfterOpen()
    {
        var actions = Parse("--convert", "exe", "a.pdf");
        AssertAction(Assert.Single(actions), LaunchActionKind.Open, null, "a.pdf");
        Assert.Equal(["--convert exe"], Ignored);
    }

    [Fact]
    public void ConvertWithNoFormat_IsIgnored_AndTheNextSwitchStillCounts()
    {
        var actions = Parse("--convert", "--merge", "a.pdf", "b.pdf");
        AssertAction(Assert.Single(actions), LaunchActionKind.Merge, null, "a.pdf", "b.pdf");
        Assert.Equal(["--convert"], Ignored);

        Assert.Empty(Parse("--convert"));
        Assert.Equal(["--convert"], Ignored);
    }

    [Fact]
    public void AnUnknownSwitch_IsIgnored_NotAFile_AndDoesNotKeepThePreviousAction()
    {
        var actions = Parse("--compress", "a.pdf", "--delete", "b.pdf");
        Assert.Equal(2, actions.Count);
        AssertAction(actions[0], LaunchActionKind.Compress, null, "a.pdf");
        AssertAction(actions[1], LaunchActionKind.Open, null, "b.pdf"); // not compressed: the mistyped switch ended --compress
        Assert.Equal(["--delete"], Ignored);
    }

    [Fact]
    public void ASwitchWithNoFile_YieldsNothing_AndBlankArgumentsAreSkipped()
    {
        Assert.Empty(Parse("--merge"));
        Assert.Empty(Parse("--print", "", "  "));
        Assert.Empty(Parse());
    }

    [Theory]
    [InlineData(true, "a.pdf")]
    [InlineData(true, "--convert", "docx", "a.pdf")]
    [InlineData(true, "--print", "a.pdf")]
    [InlineData(false, "--merge", "a.pdf", "b.pdf")]
    [InlineData(false, "--compress", "a.pdf")]
    [InlineData(false, "--ocr", "a.pdf")]
    [InlineData(false, "--pdfa", "a.pdf")]
    [InlineData(false, "--batch", "a.pdf")]
    [InlineData(false, "--print")]
    public void OpensPage_OnlyForActionsThatOpenATab(bool expected, params string[] args) =>
        Assert.Equal(expected, CommandLineActions.OpensPage(Parse(args)));

    [Theory]
    [InlineData(null)]
    [InlineData("--merge")]
    [InlineData("--compress")]
    [InlineData("--ocr")]
    [InlineData("--pdfa")]
    [InlineData("--print")]
    [InlineData("--batch")]
    [InlineData("--convert docx")]
    public void FilesThatAreNotPdfs_AreIgnored_ForEverySwitchAndForOpen(string? option)
    {
        // Explorer's classic menu launches a verb once per selected item, whatever its type.
        var args = (option?.Split(' ') ?? []).Concat([@"C:\notes.docx", @"C:\a.pdf", @"C:\photo.png", @"C:\B.PDF", @"C:\pdf", @"C:\x.pdf.exe"]).ToArray();
        var action = Assert.Single(Parse(args));
        Assert.Equal([@"C:\a.pdf", @"C:\B.PDF"], action.Files);
        Assert.Equal([@"C:\notes.docx", @"C:\photo.png", @"C:\pdf", @"C:\x.pdf.exe"], Ignored);
    }

    [Fact]
    public void OnlyNonPdfFiles_YieldNoAction()
    {
        Assert.Empty(Parse("--compress", @"C:\notes.docx"));
        Assert.Empty(Parse(@"C:\photo.jpg"));
        Assert.Equal([@"C:\photo.jpg"], Ignored);
    }

    [Fact]
    public void AMergeOfOnePdfAndOtherFiles_IsAOneFileMerge_ThatTheCoalescerOpens()
    {
        var actions = Parse("--merge", @"C:\a.pdf", @"C:\notes.docx");
        var ran = new List<LaunchAction>();
        Action? due = null;
        var coalescer = new LaunchCoalescer((_, callback) => { due = callback; return new Cancel(); }, ran.Add);
        foreach (var action in actions) coalescer.Add(action);
        due!();
        var open = Assert.Single(ran);
        Assert.Equal(LaunchActionKind.Open, open.Kind);
        Assert.Equal([@"C:\a.pdf"], open.Files);
    }

    private sealed class Cancel : IDisposable { public void Dispose() { } }

    [Fact]
    public void DoubleDash_EndsTheSwitches_FilesNamedLikeSwitchesAreFiles()
    {
        // A shell glob can pass a file literally named like a switch.
        var actions = Parse("--compress", "a.pdf", "--", "--merge.pdf", "--ocr", "--", @"C:\b.pdf");
        AssertAction(Assert.Single(actions), LaunchActionKind.Compress, null, "a.pdf", "--merge.pdf", @"C:\b.pdf");
        Assert.Equal(["--ocr", "--"], Ignored); // files now, and not PDFs: no switch, no second end of switches
    }

    [Fact]
    public void DoubleDash_AloneOrFirst_OpensWhatFollows()
    {
        AssertAction(Assert.Single(Parse("--", "--print.pdf")), LaunchActionKind.Open, null, "--print.pdf");
        Assert.Empty(Parse("--merge", "--"));
        AssertAction(Assert.Single(Parse("--convert", "--", "--x.pdf")), LaunchActionKind.Open, null, "--x.pdf");
        Assert.Equal(["--convert"], Ignored);
    }

    [Fact]
    public void IsSwitchValue_IsTheArgumentAfterConvert_NotASwitch()
    {
        string[] args = ["--convert", "docx", "a.pdf", "--convert", "--merge"];
        Assert.False(CommandLineActions.IsSwitchValue(args, 0));
        Assert.True(CommandLineActions.IsSwitchValue(args, 1));
        Assert.False(CommandLineActions.IsSwitchValue(args, 2));
        Assert.False(CommandLineActions.IsSwitchValue(args, 4));
        string[] afterEnd = ["--", "--convert", "docx"]; // "--convert" is a file name here, "docx" another
        Assert.False(CommandLineActions.IsSwitchValue(afterEnd, 2));
    }
}

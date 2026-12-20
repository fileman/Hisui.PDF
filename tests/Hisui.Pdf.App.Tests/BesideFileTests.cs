using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.Tests.Infrastructure;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>BesideFile: the results of --compress, --ocr and --pdfa go beside the source and never replace a file.</summary>
public class BesideFileTests
{
    [Fact]
    public void WritesTheNameAsked_WhenItIsFree()
    {
        using var temp = new TempFolder();
        var seen = (byte[]?)null;
        var path = BesideFile.Write(temp.Path, "doc (compressed)", ".pdf", [1, 2, 3], t => seen = File.ReadAllBytes(t));
        Assert.Equal(Path.Combine(temp.Path, "doc (compressed).pdf"), path);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(path));
        Assert.Equal([1, 2, 3], seen); // the hook saw the complete file before it took its name
        Assert.Single(Directory.GetFiles(temp.Path)); // no temporary file left
    }

    [Fact]
    public void NeverReplacesAFile_TakesTheNextFreeName()
    {
        using var temp = new TempFolder();
        var first = temp.Write("doc (compressed).pdf", [9]);
        var second = temp.Write("doc (compressed) (2).pdf", [8]);
        Directory.CreateDirectory(Path.Combine(temp.Path, "doc (compressed) (3).pdf")); // a folder of that name, too

        var path = BesideFile.Write(temp.Path, "doc (compressed)", ".pdf", [1]);

        Assert.Equal(Path.Combine(temp.Path, "doc (compressed) (4).pdf"), path);
        Assert.Equal([9], File.ReadAllBytes(first));
        Assert.Equal([8], File.ReadAllBytes(second));
        Assert.Equal([1], File.ReadAllBytes(path));
        Assert.Equal(3, Directory.GetFiles(temp.Path).Length);
    }

    [Fact]
    public void AFailingHook_LeavesNoFile()
    {
        using var temp = new TempFolder();
        Assert.Throws<InvalidOperationException>(() =>
            BesideFile.Write(temp.Path, "doc", ".pdf", [1], _ => throw new InvalidOperationException()));
        Assert.Empty(Directory.GetFiles(temp.Path));
    }
}

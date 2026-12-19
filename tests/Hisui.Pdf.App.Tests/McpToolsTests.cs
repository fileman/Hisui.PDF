using System.Text.Json;
using Hisui.Pdf.App.Tests.Infrastructure;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using Hisui.Pdf.Mcp;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>The MCP server's file tools, called as the protocol layer calls them, on the real PDF engine and files in
/// a temporary folder. No app window and no pipe: the app_* tools are covered by <see cref="AssistantBridgeTests"/>.</summary>
public class McpToolsTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly ServiceProvider _services;
    private readonly PdfReadTools _read;
    private readonly PdfWriteTools _write;

    public McpToolsTests()
    {
        var services = new ServiceCollection();
        services.AddHisuiPdfMcp(new McpHostOptions
        {
            AppPipeName = "HisuiPDF.Tests." + Guid.NewGuid().ToString("N"), // nobody listens
            BundledTessDataDir = Path.Combine(_temp.Path, "no-tessdata"),
            UserTessDataDir = Path.Combine(_temp.Path, "no-user-tessdata"),
        });
        _services = services.BuildServiceProvider();
        _read = ActivatorUtilities.CreateInstance<PdfReadTools>(_services);
        _write = ActivatorUtilities.CreateInstance<PdfWriteTools>(_services);
    }

    public void Dispose()
    {
        _services.Dispose();
        _temp.Dispose();
    }

    /// <summary>A PDF whose pages carry the given texts (stamped as a header by the engine, with its bundled font).</summary>
    private async Task<string> WriteTextPdfAsync(string name, params string[] pageTexts)
    {
        var stamps = pageTexts.Select((text, index) => new PageStamp { PageIndex = index, TopLeft = text, FontSize = 14, Margin = 60 }).ToList();
        var pdf = await _services.GetRequiredService<IPdfNavigationService>().StampAsync(TestPdf.Create(pageTexts.Length), stamps);
        return _temp.Write(name, pdf);
    }

    private string New(string name) => Path.Combine(_temp.Path, name);

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    [Fact]
    public async Task ReadText_GivesEachPageUnderItsHeading()
    {
        var path = await WriteTextPdfAsync("doc.pdf", "Invoice 42 for Ada", "Terms of payment");

        var all = await _read.ReadText(path);
        Assert.Contains("--- Page 1 of 2 ---", all);
        Assert.Contains("Invoice 42 for Ada", all);
        Assert.Contains("--- Page 2 of 2 ---", all);
        Assert.Contains("Terms of payment", all);

        var second = await _read.ReadText(path, pages: "2");
        Assert.DoesNotContain("Invoice 42", second);
        Assert.Contains("Terms of payment", second);
    }

    [Fact]
    public async Task ReadText_OfAPageWithoutText_SaysSo()
    {
        var text = await _read.ReadText(_temp.Write("shapes.pdf", TestPdf.Create(1)));
        Assert.Contains("No text on page(s) 1", text);
    }

    [Fact]
    public async Task PageText_IsCutAtTheLimit_AndNamesThePagesNotRead()
    {
        var text = await PdfReadTools.PageTextAsync(i => Task.FromResult(new string((char)('a' + i), 800)), [0, 1, 2], 3, maxChars: 1_000);
        Assert.Contains(new string('a', 800), text);
        Assert.DoesNotContain(new string('b', 800), text);
        Assert.Contains("Not read: pages 3.", text);
    }

    [Fact]
    public async Task Search_ReportsThePageOfEachMatch()
    {
        var path = await WriteTextPdfAsync("doc.pdf", "alpha", "beta gamma", "beta");
        var result = Json(await _read.Search(path, "BETA"));
        Assert.Equal(2, result.GetProperty("total").GetInt32());
        Assert.Equal([2, 3], result.GetProperty("matches").EnumerateArray().Select(m => m.GetProperty("page").GetInt32()));

        Assert.Equal(0, Json(await _read.Search(path, "BETA", match_case: true)).GetProperty("total").GetInt32());
        Assert.Equal(1, Json(await _read.Search(path, "g[a-z]+a", regex: true)).GetProperty("total").GetInt32());
        await Assert.ThrowsAsync<McpException>(() => _read.Search(path, "(", regex: true));
    }

    [Fact]
    public async Task GetInfo_SummarizesTheDocument()
    {
        var info = Json(await _read.GetInfo(await WriteTextPdfAsync("doc.pdf", "one", "two", "three")));
        Assert.Equal(3, info.GetProperty("pageCount").GetInt32());
        Assert.True(info.GetProperty("allPagesSameSize").GetBoolean());
        Assert.False(info.TryGetProperty("protection", out _));
    }

    [Fact]
    public async Task RenderPage_ReturnsAPng()
    {
        var block = await _read.RenderPage(_temp.Write("doc.pdf", TestPdf.Create(2)), page: 2, dpi: 50);
        var image = Assert.IsType<ImageContentBlock>(block);
        Assert.Equal("image/png", image.MimeType);
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, image.DecodedData.ToArray()[..4]);

        await Assert.ThrowsAsync<McpException>(() => _read.RenderPage(_temp.Write("doc2.pdf", TestPdf.Create(2)), page: 3));
    }

    [Fact]
    public async Task ExtractPages_WritesANewFile_AndLeavesTheInputAlone()
    {
        var source = TestPdf.Create(5);
        var path = _temp.Write("doc.pdf", source);

        var result = Json(await _write.ExtractPages(path, "4, 1-2", New("part.pdf")));

        Assert.Equal(3, result.GetProperty("pageCount").GetInt32());
        Assert.Equal(3, Json(await _read.GetInfo(New("part.pdf"))).GetProperty("pageCount").GetInt32());
        Assert.Equal(source, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task AnOutputThatExists_IsNeverReplaced()
    {
        var path = _temp.Write("doc.pdf", TestPdf.Create(3));
        var existing = _temp.Write("existing.pdf", [1, 2, 3]);

        var refused = await Assert.ThrowsAsync<McpException>(() => _write.ExtractPages(path, "1", existing));
        Assert.Contains("already exists", refused.Message);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(existing));

        // The input itself as the output is the same refusal.
        await Assert.ThrowsAsync<McpException>(() => _write.RotatePages(path, 90, path));
    }

    [Fact]
    public async Task Paths_MustBeAbsolute_AndFoldersMustExist()
    {
        var path = _temp.Write("doc.pdf", TestPdf.Create(1));
        await Assert.ThrowsAsync<McpException>(() => _read.ReadText("doc.pdf"));
        await Assert.ThrowsAsync<McpException>(() => _read.ReadText(New("missing.pdf")));
        await Assert.ThrowsAsync<McpException>(() => _write.ExtractPages(path, "1", "out.pdf"));
        await Assert.ThrowsAsync<McpException>(() => _write.ExtractPages(path, "1", Path.Combine(_temp.Path, "no-such-folder", "out.pdf")));
        await Assert.ThrowsAsync<McpException>(() => _write.ExtractPages(path, "1", New("out.docx")));
    }

    [Fact]
    public async Task APasswordProtectedFile_IsRefused()
    {
        var path = _temp.Write("locked.pdf", TestPdf.Create(1, openPassword: "secret"));
        var refused = await Assert.ThrowsAsync<McpException>(() => _read.ReadText(path));
        Assert.Contains("password", refused.Message);
        Assert.DoesNotContain("secret", refused.Message);
        await Assert.ThrowsAsync<McpException>(() => _write.Merge([path, path], New("merged.pdf")));
        Assert.False(File.Exists(New("merged.pdf")));
    }

    [Fact]
    public async Task AFileThatIsNotAPdf_IsRefused()
    {
        var refused = await Assert.ThrowsAsync<McpException>(() => _read.GetInfo(_temp.Write("notes.pdf", "just some text"u8.ToArray())));
        Assert.Contains("Not a PDF", refused.Message);
    }

    [Fact]
    public async Task Merge_And_Split_KeepThePages()
    {
        var a = _temp.Write("a.pdf", TestPdf.Create(2));
        var b = _temp.Write("b.pdf", TestPdf.Create(3));

        Assert.Equal(5, Json(await _write.Merge([a, b], New("merged.pdf"))).GetProperty("pageCount").GetInt32());

        var parts = Json(await _write.Split(New("merged.pdf"), 2, _temp.Path, "part")).GetProperty("files").EnumerateArray().Select(f => f.GetString()!).ToList();
        Assert.Equal([New("part_001.pdf"), New("part_002.pdf"), New("part_003.pdf")], parts);
        Assert.Equal(1, Json(await _read.GetInfo(parts[2])).GetProperty("pageCount").GetInt32());
    }

    [Fact]
    public async Task RotatePages_TurnsOnlyThePagesAsked()
    {
        var path = _temp.Write("doc.pdf", TestPdf.Create(2));
        await _write.RotatePages(path, 90, New("turned.pdf"), pages: "2");

        var sizes = await _services.GetRequiredService<IPdfRenderer>().GetPageSizesAsync(File.ReadAllBytes(New("turned.pdf")));
        Assert.True(sizes[0].Height > sizes[0].Width); // still portrait
        Assert.True(sizes[1].Width > sizes[1].Height); // now landscape

        await Assert.ThrowsAsync<McpException>(() => _write.RotatePages(path, 45, New("bad.pdf")));
    }

    [Fact]
    public async Task AddComment_IsReadBack_BesideItsAnchor()
    {
        var path = await WriteTextPdfAsync("doc.pdf", "first page", "the total is wrong");

        var added = Json(await _write.AddComment(path, 2, "Please check this sum", New("noted.pdf"), anchor_text: "total"));
        Assert.Equal("beside the anchor text", added.GetProperty("placed").GetString());

        var comment = Assert.Single(Json(await _read.ReadComments(New("noted.pdf"))).GetProperty("comments").EnumerateArray());
        Assert.Equal(2, comment.GetProperty("page").GetInt32());
        Assert.Equal("Please check this sum", comment.GetProperty("text").GetString());
        Assert.Equal("AI assistant", comment.GetProperty("author").GetString());

        await Assert.ThrowsAsync<McpException>(() => _write.AddComment(path, 1, "x", New("other.pdf"), anchor_text: "not on this page"));
        Assert.False(File.Exists(New("other.pdf")));
    }

    [Fact]
    public async Task SetMetadata_And_Convert()
    {
        var path = await WriteTextPdfAsync("doc.pdf", "Hello converted world");
        await _write.SetMetadata(path, New("titled.pdf"), title: "Quarterly report");
        Assert.Equal("Quarterly report", Json(await _read.GetInfo(New("titled.pdf"))).GetProperty("title").GetString());

        await _write.Convert(path, New("doc.txt"));
        Assert.Contains("Hello converted world", File.ReadAllText(New("doc.txt")));
        await _write.Convert(path, New("doc.html"));
        Assert.Contains("Hello converted world", File.ReadAllText(New("doc.html")));
    }

    [Fact]
    public async Task FillForm_RefusesADocumentWithoutFields_AndOcrWithoutScans()
    {
        var path = _temp.Write("doc.pdf", TestPdf.Create(1));
        await Assert.ThrowsAsync<McpException>(() => _write.FillForm(path, new() { ["Name"] = "Ada" }, New("filled.pdf")));
        await Assert.ThrowsAsync<McpException>(() => _write.Ocr(path, New("ocr.pdf")));
        Assert.False(File.Exists(New("filled.pdf")));
        Assert.False(File.Exists(New("ocr.pdf")));
    }

    [Fact]
    public async Task AppTools_SayWhenTheAppIsNotRunning()
    {
        var app = ActivatorUtilities.CreateInstance<AppTools>(_services);
        var refused = await Assert.ThrowsAsync<McpException>(() => app.GetState());
        Assert.Equal(AppLink.NotRunning, refused.Message);
        // No executable to start: opening a document says so instead of hanging.
        await Assert.ThrowsAsync<McpException>(() => app.OpenDocument(_temp.Write("doc.pdf", TestPdf.Create(1))));
    }
}

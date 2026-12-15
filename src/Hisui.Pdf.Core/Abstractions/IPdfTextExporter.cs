using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.Core.Abstractions;

/// <summary>Document text as simple HTML.</summary>
public interface IPdfTextExporter
{
    /// <summary>
    /// A UTF-8 HTML document with a section per page (heading per <see cref="HtmlExportOptions.PageHeading"/>) and the
    /// page's text in reading order as paragraphs. Text only: no layout, fonts, images or tables are reproduced. All text is
    /// HTML-escaped; no script, style from the PDF or external reference is written.
    /// </summary>
    Task<string> ExportHtmlAsync(byte[] pdf, HtmlExportOptions options, CancellationToken ct = default);
}

using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.Core.Abstractions;

/// <summary>
/// Finds and removes hidden information (Acrobat's "Remove hidden information" / "Sanitize"). The output is rewritten in
/// full (no incremental update), so what is removed is gone from the bytes, not just unlinked; and it is inspected again,
/// so a category is reported as removed only when the output has none of it left. Encrypted input must be decrypted
/// first (a file with permission restrictions can't be rewritten without its owner password).
/// </summary>
public interface IPdfSanitizer
{
    /// <summary>What <paramref name="pdf"/> carries, per category. Off the calling thread.</summary>
    Task<HiddenInfoReport> InspectAsync(byte[] pdf, CancellationToken ct = default);

    /// <summary>Removes the categories <paramref name="options"/> chooses, rewrites the file and inspects the result.
    /// Off the calling thread.</summary>
    Task<SanitizeResult> SanitizeAsync(byte[] pdf, SanitizeOptions options, CancellationToken ct = default);
}

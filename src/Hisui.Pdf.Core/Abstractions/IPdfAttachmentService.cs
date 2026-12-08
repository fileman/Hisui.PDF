using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.Core.Abstractions;

/// <summary>
/// Files embedded in a document (the catalog's /Names /EmbeddedFiles name tree). Reading never changes the document;
/// add and remove return new bytes (the caller records them as an edit). Every walk of the name tree is bounded (a
/// cyclic or shared /Kids tree ends).
/// </summary>
public interface IPdfAttachmentService
{
    /// <summary>Largest file added or extracted.</summary>
    const long MaxFileBytes = 512L * 1024 * 1024;

    /// <summary>The embedded files, in name-tree order. Sizes are the declared ones (/Params /Size) or the stored length;
    /// nothing is decoded.</summary>
    Task<IReadOnlyList<PdfAttachment>> ListAsync(byte[] pdf, CancellationToken ct = default);

    /// <summary>The document with <paramref name="content"/> embedded under <paramref name="fileName"/> (made unique among
    /// the existing keys). The name tree is rewritten as a single sorted leaf.</summary>
    Task<byte[]> AddAsync(byte[] pdf, string fileName, byte[] content, string? description = null, DateTimeOffset? modified = null,
        CancellationToken ct = default);

    /// <summary>The document without <paramref name="attachment"/> (matched by index and key; a list read from other bytes
    /// fails rather than remove another file). Also drops it from the catalog's /AF.</summary>
    Task<byte[]> RemoveAsync(byte[] pdf, PdfAttachment attachment, CancellationToken ct = default);

    /// <summary>Writes the decoded content of <paramref name="attachment"/> to <paramref name="destination"/> and returns the
    /// byte count. Decoding stops with an error past <see cref="MaxFileBytes"/> (a compressed stream can expand without
    /// bound). Nothing is opened or run.</summary>
    Task<long> ExtractAsync(byte[] pdf, PdfAttachment attachment, Stream destination, CancellationToken ct = default);
}

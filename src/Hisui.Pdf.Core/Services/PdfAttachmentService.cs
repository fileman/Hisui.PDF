using System.IO.Compression;
using Hisui.Pdf.Core.Abstractions;
using Hisui.Pdf.Core.Model;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace Hisui.Pdf.Core.Services;

/// <summary><see cref="IPdfAttachmentService"/> on PDFsharp, through <see cref="EmbeddedFileTree"/>.</summary>
internal sealed class PdfAttachmentService : IPdfAttachmentService
{
    public Task<IReadOnlyList<PdfAttachment>> ListAsync(byte[] pdf, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return Task.Run<IReadOnlyList<PdfAttachment>>(() =>
        {
            using var doc = OpenImport(pdf);
            var entries = EmbeddedFileTree.Entries(doc, ct);
            var result = new List<PdfAttachment>(entries.Count);
            for (var i = 0; i < entries.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (key, spec) = (entries[i].Key, entries[i].Spec);
                var file = EmbeddedFileTree.FileStream(spec);
                var (size, stored) = file is null ? (null, false) : EmbeddedFileTree.Size(file);
                result.Add(new PdfAttachment(i, key, EmbeddedFileTree.FileName(spec, key), EmbeddedFileTree.TextOf(spec.Elements["/Desc"]),
                    size, file is null ? null : EmbeddedFileTree.Modified(file), stored));
            }
            return result;
        }, ct);
    }

    public Task<byte[]> AddAsync(byte[] pdf, string fileName, byte[] content, string? description = null, DateTimeOffset? modified = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(content);
        if (content.LongLength > IPdfAttachmentService.MaxFileBytes)
            throw new ArgumentException($"The file is larger than {IPdfAttachmentService.MaxFileBytes / (1024 * 1024)} MB.", nameof(content));
        // The name is stored as given minus any folder part, so another reader that uses it as a path stays in its folder.
        var name = AttachmentNames.SafeFileName(fileName);
        return Task.Run(() =>
        {
            using var doc = UnreliableRead.OpenForEdit(pdf, ct); // as PDFium reads it
            var entries = EmbeddedFileTree.Entries(doc, ct);
            var key = EmbeddedFileTree.UniqueKey(name, new HashSet<string>(entries.Select(e => e.Key), StringComparer.Ordinal));

            var file = new PdfDictionary(doc);
            file.Elements.SetName("/Type", "/EmbeddedFile");
            var parms = new PdfDictionary(doc);
            parms.Elements.SetInteger("/Size", checked((int)content.Length));
            if (modified is { } when) parms.Elements.SetDateTime("/ModDate", when.LocalDateTime);
            file.Elements["/Params"] = parms;
            var packed = Deflate(content);
            if (packed.Length < content.Length)
            {
                file.Elements.SetName("/Filter", "/FlateDecode");
                file.CreateStream(packed);
            }
            else
            {
                file.CreateStream(content); // already compressed (zip, jpeg …): stored as it is
            }
            doc.Internals.AddObject(file);

            var spec = new PdfDictionary(doc);
            spec.Elements.SetName("/Type", "/Filespec");
            spec.Elements["/F"] = EmbeddedFileTree.TextString(new string(key.Select(c => c is >= ' ' and < (char)127 ? c : '_').ToArray()));
            spec.Elements["/UF"] = EmbeddedFileTree.TextString(key);
            if (!string.IsNullOrWhiteSpace(description)) spec.Elements["/Desc"] = EmbeddedFileTree.TextString(description.Trim());
            var ef = new PdfDictionary(doc);
            ef.Elements["/F"] = file.Reference;
            ef.Elements["/UF"] = file.Reference;
            spec.Elements["/EF"] = ef;
            doc.Internals.AddObject(spec);

            var all = entries.Select(e => (e.KeyItem, e.Key, e.Value)).ToList();
            all.Add((EmbeddedFileTree.TextString(key), key, spec.Reference!));
            EmbeddedFileTree.Write(doc, all);
            return Save(doc);
        }, ct);
    }

    public Task<byte[]> RemoveAsync(byte[] pdf, PdfAttachment attachment, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(attachment);
        return Task.Run(() =>
        {
            using var doc = UnreliableRead.OpenForEdit(pdf, ct); // as PDFium reads it
            var entries = EmbeddedFileTree.Entries(doc, ct);
            var target = Find(entries, attachment);
            EmbeddedFileTree.Write(doc, entries.Where(e => !ReferenceEquals(e, target)).Select(e => (e.KeyItem, e.Key, e.Value)));

            // A PDF/A-3 associated file is listed in the catalog's /AF as well.
            if (EmbeddedFileTree.Resolve(doc.Internals.Catalog.Elements["/AF"]) is PdfArray af)
            {
                for (var i = af.Elements.Count - 1; i >= 0; i--)
                    if (ReferenceEquals(EmbeddedFileTree.Resolve(af.Elements[i]), target.Spec)) af.Elements.RemoveAt(i);
                if (af.Elements.Count == 0) doc.Internals.Catalog.Elements.Remove("/AF");
            }
            return Save(doc);
        }, ct);
    }

    public Task<long> ExtractAsync(byte[] pdf, PdfAttachment attachment, Stream destination, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(attachment);
        ArgumentNullException.ThrowIfNull(destination);
        return Task.Run(() =>
        {
            using var doc = OpenImport(pdf);
            var target = Find(EmbeddedFileTree.Entries(doc, ct), attachment);
            var name = attachment.DisplayName; // messages reach the status line: never the raw name
            var file = EmbeddedFileTree.FileStream(target.Spec)
                ?? throw new AttachmentException(AttachmentError.NoContent, name, 0, $"\"{name}\" has no embedded content.");
            using var source = EmbeddedFileTree.OpenDecoded(file, name, IPdfAttachmentService.MaxFileBytes, ct);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = source.Read(buffer)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                total += read;
                if (total > IPdfAttachmentService.MaxFileBytes)
                    throw new AttachmentException(AttachmentError.TooLarge, name, IPdfAttachmentService.MaxFileBytes / (1024 * 1024),
                        $"\"{name}\" decodes to more than {IPdfAttachmentService.MaxFileBytes / (1024 * 1024)} MB.");
                destination.Write(buffer, 0, read);
            }
            destination.Flush();
            return total;
        }, ct);
    }

    /// <summary>The entry <paramref name="attachment"/> was listed from: same position, same key.</summary>
    private static EmbeddedFileTree.Entry Find(List<EmbeddedFileTree.Entry> entries, PdfAttachment attachment) =>
        attachment.Index >= 0 && attachment.Index < entries.Count && entries[attachment.Index].Key == attachment.Key
            ? entries[attachment.Index]
            : throw new InvalidOperationException($"\"{attachment.DisplayName}\" is no longer in the document.");

    /// <summary>A read-only open (no mode passed in, so no caller can make it a Modify open, which flattens the
    /// page tree as PDFsharp reads it; edits open through <see cref="UnreliableRead.OpenForEdit(byte[], CancellationToken)"/>).</summary>
    private static PdfDocument OpenImport(byte[] pdf) =>
        PdfReader.Open(new MemoryStream(pdf, writable: false), PdfDocumentOpenMode.Import);

    private static byte[] Save(PdfDocument doc)
    {
        using var output = new MemoryStream();
        doc.SaveStamped(output);
        return output.ToArray();
    }

    private static byte[] Deflate(byte[] data)
    {
        using var output = new MemoryStream();
        using (var z = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data);
        return output.ToArray();
    }
}

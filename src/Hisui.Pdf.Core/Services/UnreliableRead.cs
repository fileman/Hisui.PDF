using System.Runtime.CompilerServices;
using Hisui.Pdf.Core.Abstractions;
using Microsoft.Extensions.Logging;
using PdfSharp.Logging;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace Hisui.Pdf.Core.Services;

/// <summary>
/// A source PDFsharp may not have read as PDFium does. PDFsharp 6.2.4's lexer reads
/// '#' in a name and then always the next two bytes as hex digits, one that is none as 0 (a whitespace or delimiter
/// consumed), and goes on with the name; PDFium ends the name there. Past that, the two read other tokens (/X /a#4%/Dest
/// [3 0 R] hides /Dest from PDFium, a comment, and overrides it here), so no name rule can tell what PDFium reads
///. PDFsharp logs each such byte ("Illegal character {char} in hex string.", also for a hex string
/// with a byte that is no hex digit) through <see cref="PdfSharpLogHost.Logger"/>, a logger of <see cref="LogHost.Factory"/>.
/// <see cref="Open"/> opens with that factory wrapped and a scope of its own (an AsyncLocal: opens running at once on
/// other threads or flows never see it), and a document opened while it was logged is <see cref="IsFlagged"/>: what its
/// pages own is not told (<see cref="PageImport.SourceIndex.Incomplete"/>) and no bookmark of it is read when a page is
/// left out (<see cref="OutlineIO.Read"/>). PDFsharp reads every object while it opens (PdfReader: every object stream
/// and indirect object), so nothing is lexed later. A factory replaced while the document opened flags it too, and so
/// does a logger PDFsharp keeps (LogHost caches one) that is not the hook's.
/// The cross-reference level differs too, and logs nothing: PDFsharp keys objects by
/// number and generation (30 0 R is the older 30 0 obj when the newest section has 30 1 obj; PDFium takes the newest)
/// and keeps a classic entry an xref stream of a later update replaces by a packed object. <see cref="OpenAsPdfiumReads"/>
/// has PDFsharp read PDFium's own full save of the source instead (one cross-reference table, every object as PDFium
/// resolved it, generation 0, names written by PDFium), the lexer hook kept behind it.
/// </summary>
internal static class UnreliableRead
{
    /// <summary>The message PDFsharp 6.2.4 logs for a byte of a name escape or hex string that is no hex digit.</summary>
    internal const string IllegalHexCharacter = "Illegal character {char} in hex string.";

    private static readonly AsyncLocal<Scope?> Current = new();
    private static readonly ConditionalWeakTable<PdfDocument, object> Flagged = new();
    private static readonly object Mark = new();
    private static readonly Lock Gate = new();

    /// <summary>Times a logger PDFsharp kept that was not the hook's was dropped (under <see cref="Gate"/>): an open
    /// that saw it change may have logged through that one.</summary>
    private static int _repairs;

    /// <summary><see cref="Open"/> on PDFium's full save of <paramref name="pdf"/> (decrypted, as PDFium reads it), what
    /// PDFsharp then reads being the objects PDFium resolved. When PDFium can't open or write it, or PDFsharp can't read
    /// that copy, <paramref name="pdf"/> as it is, flagged (<see cref="IsFlagged"/>); a password PDFium asks for leaves it
    /// to PDFsharp as before (its open asks too).</summary>
    /// <remarks>Either way its page tree must read as PDFium reads it (<see cref="PageTreeCheck"/>), or
    /// <see cref="IrregularPageTreeException"/>; the document comes back flattened. PDFium's page count is
    /// checked on the fallback too when PDFium opened the file (only its save failed).</remarks>
    public static PdfDocument OpenAsPdfiumReads(byte[] pdf, PdfDocumentOpenMode mode, CancellationToken cancellationToken = default)
    {
        var saved = PdfiumSave(pdf);
        if (saved?.Copy is { } pdfiumCopy)
        {
            PdfDocument? copy = null;
            try
            {
                copy = Open(new MemoryStream(pdfiumCopy, writable: false), mode);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not IrregularPageTreeException)
            {
                // PDFsharp can't read PDFium's copy: read the file as it is, flagged below.
            }
            if (copy is not null) return PagesAsPdfiumReads(copy, saved.Value.PageCount, cancellationToken);
        }
        var doc = Open(new MemoryStream(pdf, writable: false), mode);
        Flagged.AddOrUpdate(doc, Mark);
        return PagesAsPdfiumReads(doc, saved?.PageCount, cancellationToken);
    }

    /// <summary>PDFium's full save of <paramref name="pdf"/> (as <see cref="OpenAsPdfiumReads"/> reads it) when
    /// PDFsharp reads that copy, unflagged, with PDFium's pages as they are, every page's own /Resources as it is; null
    /// otherwise. For an open that can't be checked itself: a Modify open flattens the page tree while it reads (PdfReader),
    /// so it is made on these bytes, checked here before anything flattened them.</summary>
    public static byte[]? CheckedPdfiumCopy(byte[] pdf, CancellationToken cancellationToken = default)
    {
        if (PdfiumSave(pdf) is not { Copy: { } copy } saved) return null;
        try
        {
            using var doc = Open(new MemoryStream(copy, writable: false), PdfDocumentOpenMode.Import);
            if (IsFlagged(doc)) return null;
            PageTreeCheck.RefuseUnlessAsPdfiumReads(doc, saved.PageCount, cancellationToken: cancellationToken);
            return copy;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            return null; // not read as PDFium reads it
        }
    }

    /// <summary>A Modify open of a session source for an edit whose save replaces it (annotations, comments,
    /// links, outline, forms, text and object edit, attachments). A Modify open flattens the page tree as PDFsharp reads it
    /// (PdfReader) and the save writes that reading back as each page's own entries, in a regular tree every later check
    /// passes; so the open is made on <see cref="CheckedPdfiumCopy"/> (the source as PDFium reads it, its tree checked),
    /// unflagged, holding as many pages as PDFsharp reads in <paramref name="pdf"/> (the count the session registered the
    /// source with: <see cref="PdfPageService.ReadPageCountAndLabelsAsync"/>, <see cref="PdfPageService.GetPageCountAsync"/>),
    /// with the header version of <paramref name="pdf"/> kept (PDFium writes 2.0 as 1.0). Else
    /// <see cref="IrregularPageTreeException"/>, nothing edited.</summary>
    public static PdfDocument OpenForEdit(byte[] pdf, CancellationToken cancellationToken = default) =>
        OpenForEdit(pdf, CheckedPdfiumCopy(pdf, cancellationToken), cancellationToken);

    /// <summary><see cref="OpenForEdit(byte[], CancellationToken)"/> for an edit that first looks at what it
    /// would edit, as <see cref="ForListing"/> reads it (<see cref="CheckedPdfiumCopy"/> of <paramref name="pdf"/> when
    /// there is one, else <paramref name="pdf"/>), PDFium's save made once. Null when <paramref name="worthEditing"/> of
    /// those bytes is false: nothing to edit, nothing refused. The copy is computed here, from
    /// <paramref name="pdf"/>, so no caller can pair a source with another source's copy.</summary>
    public static PdfDocument? OpenForEditIf(byte[] pdf, Func<byte[], bool> worthEditing, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(worthEditing);
        var copy = CheckedPdfiumCopy(pdf, cancellationToken);
        return worthEditing(copy ?? pdf) ? OpenForEdit(pdf, copy, cancellationToken) : null;
    }

    /// <summary><see cref="OpenForEdit(byte[], CancellationToken)"/> with <paramref name="checkedCopy"/> the result of
    /// <see cref="CheckedPdfiumCopy"/> for <paramref name="pdf"/>. Null: refused. Private (a copy of other bytes
    /// would be edited in their place); callers use <see cref="OpenForEditIf"/>.</summary>
    private static PdfDocument OpenForEdit(byte[] pdf, byte[]? checkedCopy, CancellationToken cancellationToken)
    {
        var copy = checkedCopy ?? throw new IrregularPageTreeException("PDFsharp can't edit it as PDFium reads it");
        int shown;
        using (var source = Open(new MemoryStream(pdf, writable: false), PdfDocumentOpenMode.Import)) shown = source.PageCount;
        var doc = Open(new MemoryStream(copy, writable: false), PdfDocumentOpenMode.Modify); // the bytes checked: flattens them alike
        try
        {
            // Redundant, defence in depth: CheckedPdfiumCopy already refused these bytes when an Import open of them was
            // flagged, and a Modify open lexes the same bytes alike (mutation r24: removing it turns no test red).
            if (IsFlagged(doc)) throw new IrregularPageTreeException("PDFsharp may not read PDFium's copy as PDFium does");
            if (doc.PageCount != shown)
                throw new IrregularPageTreeException($"PDFium reads {doc.PageCount} pages, PDFsharp {shown}");
            PdfSecurityService.KeepVersion(doc, PdfSecurityService.HeaderVersion(pdf));
            return doc;
        }
        catch
        {
            doc.Dispose();
            throw;
        }
    }

    /// <summary>The bytes a panel lists a source's comments, links, bookmarks and form fields from: what an edit
    /// of them opens (<see cref="CheckedPdfiumCopy"/>, the same function of the same bytes), so the index or name of an
    /// item listed is the item an edit by that index or name changes. When there is no such copy, every edit of the source
    /// is refused (<see cref="OpenForEdit(byte[], CancellationToken)"/>), and <paramref name="pdf"/> as it is is listed,
    /// read only.</summary>
    public static byte[] ForListing(byte[] pdf, CancellationToken cancellationToken = default) =>
        CheckedPdfiumCopy(pdf, cancellationToken) ?? pdf;

    /// <summary><see cref="PdfiumRenderer.SaveWithPageCount"/>; null when PDFium can't open the file or asks for a
    /// password.</summary>
    private static (byte[]? Copy, int PageCount)? PdfiumSave(byte[] pdf)
    {
        try
        {
            var saved = PdfiumRenderer.SaveWithPageCount(pdf);
            return PdfiumSaveFailsForTests.Value && saved is { } opened ? (null, opened.PageCount) : saved;
        }
        catch (InvalidOperationException)
        {
            return null; // PDFium can't open it: read as it is, flagged
        }
    }

    /// <summary>Test seam: <see cref="OpenAsPdfiumReads"/> in this flow takes PDFium's save as failed (after PDFium opened the file and counted its pages).</summary>
    internal static readonly AsyncLocal<bool> PdfiumSaveFailsForTests = new();

    /// <summary><paramref name="doc"/>, refused (disposed, <see cref="IrregularPageTreeException"/>) unless its pages are
    /// PDFium's, <paramref name="pdfiumPageCount"/> of them when known.</summary>
    private static PdfDocument PagesAsPdfiumReads(PdfDocument doc, int? pdfiumPageCount, CancellationToken cancellationToken)
    {
        try
        {
            PageTreeCheck.RefuseUnlessAsPdfiumReads(doc, pdfiumPageCount, fillOwnResources: true, cancellationToken);
            return doc;
        }
        catch
        {
            doc.Dispose();
            throw;
        }
    }

    /// <summary><see cref="PdfReader.Open(Stream, PdfDocumentOpenMode)"/>, the document flagged when PDFsharp's lexer
    /// read a byte of a name escape or hex string that is no hex digit while it opened.</summary>
    public static PdfDocument Open(Stream stream, PdfDocumentOpenMode mode)
    {
        var scope = new Scope();
        var outer = Current.Value;
        Current.Value = scope;
        PdfDocument doc;
        HookFactory hook;
        int repairs;
        try
        {
            (hook, repairs) = Install();
            doc = PdfReader.Open(stream, mode);
        }
        finally
        {
            Current.Value = outer;
        }
        if (scope.Hit || !Hooked(hook, repairs)) Flagged.AddOrUpdate(doc, Mark);
        try
        {
            // A /Kids cycle overflows the stack when flattened. An Import open has flattened nothing yet; a Modify
            // open already has (inside PdfReader.Open), so it is only made on bytes an Import open checked first
            // (CheckedPdfiumCopy: TryBuildInPlace, OpenForEdit) or PDFsharp wrote from such a document (text edit).
            PageTreeCheck.RefuseUnbounded(doc);
        }
        catch
        {
            doc.Dispose();
            throw;
        }
        return doc;
    }

    /// <summary>Whether <paramref name="doc"/> was opened by <see cref="Open"/> while PDFsharp's lexer read a byte that is
    /// no hex digit where it takes one.</summary>
    public static bool IsFlagged(PdfDocument doc) => Flagged.TryGetValue(doc, out _);

    /// <summary>The hook, installed if it is not, and <see cref="_repairs"/> then. PDFsharp logs through
    /// <see cref="LogHost.Logger"/>, which it creates once from the factory and keeps: one created from the factory before
    /// the hook (on another thread, while it was installed) can be stored after it, and is dropped here.</summary>
    private static (HookFactory Hook, int Repairs) Install()
    {
        lock (Gate)
        {
            if (LogHost.Factory is not HookFactory hook)
            {
                hook = new HookFactory(LogHost.Factory); // whatever was set stays, behind the hook
                LogHost.Factory = hook;
            }
            else if (LogHost.Logger is not HookLogger) Repair(hook);
            return (hook, _repairs);
        }
    }

    /// <summary>Whether PDFsharp still logs through <paramref name="hook"/> after an open, and did all along as far as can
    /// be told: the factory is the hook, the logger it keeps is the hook's, and none was dropped since
    /// <paramref name="repairs"/>. A logger that is not the hook's is dropped (for the opens after this one).</summary>
    private static bool Hooked(HookFactory hook, int repairs)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(LogHost.Factory, hook)) return false;
            if (LogHost.Logger is not HookLogger)
            {
                Repair(hook);
                return false;
            }
            return _repairs == repairs;
        }
    }

    /// <summary>Drops the logger LogHost keeps (its Factory setter does), so the next is created by the hook. Caller holds
    /// <see cref="Gate"/>.</summary>
    private static void Repair(HookFactory hook)
    {
        LogHost.Factory = hook;
        _repairs++;
    }

    private sealed class Scope
    {
        public volatile bool Hit;
    }

    private sealed class HookFactory(ILoggerFactory inner) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => new HookLogger(inner.CreateLogger(categoryName));

        public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

        public void Dispose()
        {
            // The inner factory is its owner's to dispose.
        }
    }

    private sealed class HookLogger(ILogger inner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error || inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (Current.Value is { } scope && state is IReadOnlyList<KeyValuePair<string, object?>> values)
                foreach (var (key, value) in values)
                    if (key == "{OriginalFormat}" && value as string == IllegalHexCharacter)
                    {
                        scope.Hit = true;
                        break;
                    }
            if (inner.IsEnabled(logLevel)) inner.Log(logLevel, eventId, state, exception, formatter);
        }
    }
}

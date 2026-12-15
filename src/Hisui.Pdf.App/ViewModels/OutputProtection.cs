using Hisui.Pdf.App.Localization;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.ViewModels;

/// <summary>What a file written from a document is, for the open password of the files its content came from
/// (<see cref="OutputPassword"/>).</summary>
internal enum OutputKind
{
    /// <summary>A PDF made from the content (pages extracted or split, a compressed, searchable or re-described copy, a
    /// comparison report): written with that password.</summary>
    Pdf,

    /// <summary>Not a PDF (an export, an image, form data): it can't carry the password.</summary>
    NotPdf,

    /// <summary>An attached file saved exactly as it was embedded (a PDF among them too): never changed, so not encrypted
    /// here.</summary>
    Attachment,

    /// <summary>A PDF written without encryption on purpose: signed (encryption would rewrite what the signature covers),
    /// PDF/A or PDF/X (the standards forbid encryption), a PDF version older than the cipher, sanitized. The user is
    /// told.</summary>
    PdfUnencrypted,

    /// <summary>A PDF whose protection the command itself is about (Protect with new passwords, Remove password): as the
    /// user chose it.</summary>
    PdfAsChosen,
}

/// <summary>How a file written from a document came out, for the status line.</summary>
public enum OutputProtection
{
    /// <summary>No file the content came from needed an open password (or the user chose the protection): as before.</summary>
    AsBefore,
    /// <summary>Written with the open password of the files the content came from, as the user typed it to open them.</summary>
    Protected,
    /// <summary>Not protected: the file type can't carry a password.</summary>
    NotProtectedFormat,
    /// <summary>Not protected: the files the content came from have different open passwords, or not all have one.</summary>
    NotProtectedSources,
    /// <summary>Not protected: a PDF of a kind written without encryption (<see cref="OutputKind.PdfUnencrypted"/>).</summary>
    NotProtectedKind,
    /// <summary>Not protected: an attached file saved as it was embedded.</summary>
    NotProtectedAttachment,
}

internal static class OutputProtections
{
    /// <summary>How a file of <paramref name="kind"/> is written for <paramref name="password"/>.</summary>
    public static OutputProtection Of(OutputPassword password, OutputKind kind)
    {
        if (password.State == OutputPasswordState.None || kind == OutputKind.PdfAsChosen) return OutputProtection.AsBefore;
        return kind switch
        {
            OutputKind.NotPdf => OutputProtection.NotProtectedFormat,
            OutputKind.Attachment => OutputProtection.NotProtectedAttachment,
            OutputKind.PdfUnencrypted => OutputProtection.NotProtectedKind,
            _ => password.State == OutputPasswordState.Single ? OutputProtection.Protected : OutputProtection.NotProtectedSources,
        };
    }

    /// <summary><paramref name="status"/> (what the command did) with how its file is protected, when the document's content
    /// came from a file with an open password; as it is otherwise.</summary>
    public static string Notice(ILocalizer loc, string status, OutputProtection outcome) => outcome switch
    {
        OutputProtection.Protected => loc.Format("Output.Protected", status),
        OutputProtection.NotProtectedFormat => loc.Format("Output.NotProtected.Format", status),
        OutputProtection.NotProtectedSources => loc.Format("Output.NotProtected.Sources", status),
        OutputProtection.NotProtectedKind => loc.Format("Output.NotProtected.Kind", status),
        OutputProtection.NotProtectedAttachment => loc.Format("Output.NotProtected.Attachment", status),
        _ => status,
    };
}

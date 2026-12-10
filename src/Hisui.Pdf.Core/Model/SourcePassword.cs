namespace Hisui.Pdf.Core.Model;

/// <summary>
/// The open password a file needed, as the user typed it to open the file, and the permissions the file stated (read
/// with that password; <see cref="PdfPermissions.All"/> when they could not be read). A PDF made from that file's content
/// (an extract, a compressed copy, a report…) is written with the same open password (see
/// <see cref="Abstractions.IPdfSecurityService.EncryptWithSourcePasswordAsync"/>). Memory only: never written to settings,
/// recovery copies, the log or an exception message; <see cref="ToString"/> does not show it.
/// </summary>
public sealed class SourcePassword
{
    public SourcePassword(string openPassword, PdfPermissions permissions)
    {
        ArgumentNullException.ThrowIfNull(openPassword);
        // A fixed message: never the password.
        if (openPassword.Length == 0) throw new ArgumentException("A source password is a non-empty open password.", nameof(openPassword));
        OpenPassword = openPassword;
        Permissions = permissions;
    }

    public string OpenPassword { get; }

    public PdfPermissions Permissions { get; }

    /// <summary>Never the password.</summary>
    public override string ToString() => nameof(SourcePassword);
}

/// <summary>What <see cref="OutputPassword"/> found among the files a document's content came from.</summary>
public enum OutputPasswordState
{
    /// <summary>No file needed an open password: outputs are written as they are.</summary>
    None,
    /// <summary>Every file that the content came from needed the same open password: outputs get it too.</summary>
    Single,
    /// <summary>The files needed different open passwords, or only some needed one: no password is chosen for them, the
    /// output is written without one and the user is told.</summary>
    Mixed,
}

/// <summary>
/// The open password a PDF made from a document's content is written with, decided from the files that content was read
/// from: each one's <see cref="SourcePassword"/>, or null for a file that needed no open password (one with permissions
/// only counts as such). Content made in the app (blank pages, images, copies of pages) is not a file and is not counted.
/// </summary>
public sealed class OutputPassword
{
    public static OutputPassword None { get; } = new(OutputPasswordState.None, null);

    private static readonly OutputPassword MixedSources = new(OutputPasswordState.Mixed, null);

    private OutputPassword(OutputPasswordState state, SourcePassword? password) => (State, Password) = (state, password);

    public OutputPasswordState State { get; }

    /// <summary>The password, with the permissions the files with it state in common; only when <see cref="State"/> is
    /// <see cref="OutputPasswordState.Single"/>.</summary>
    public SourcePassword? Password { get; }

    /// <summary>One distinct open password among <paramref name="files"/> and no file without one:
    /// <see cref="OutputPasswordState.Single"/>, with the permissions every one of them grants. No password at all:
    /// <see cref="None"/>. Otherwise <see cref="OutputPasswordState.Mixed"/> (never a guess between passwords).</summary>
    public static OutputPassword Of(IEnumerable<SourcePassword?> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        SourcePassword? first = null;
        var permissions = PdfPermissions.All;
        var withoutPassword = false;
        foreach (var file in files)
        {
            if (file is null)
            {
                withoutPassword = true;
                continue;
            }
            if (first is null) first = file;
            else if (!string.Equals(first.OpenPassword, file.OpenPassword, StringComparison.Ordinal)) return MixedSources;
            permissions &= file.Permissions;
        }
        if (first is null) return None;
        if (withoutPassword) return MixedSources;
        return new OutputPassword(OutputPasswordState.Single,
            permissions == first.Permissions ? first : new SourcePassword(first.OpenPassword, permissions));
    }

    /// <summary>Never the password.</summary>
    public override string ToString() => $"{nameof(OutputPassword)}({State})";
}

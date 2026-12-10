using System.Text;

namespace Hisui.Pdf.Core.Model;

/// <summary>
/// A file embedded in the document's /EmbeddedFiles name tree. <paramref name="Key"/> is the name-tree key and
/// <paramref name="Index"/> the entry's position in tree order (together they identify the entry for remove/extract);
/// <paramref name="FileName"/> is the name the file specification gives (/UF, else /F, else the key), as written in the
/// file: never use it as a path or show it as it is, see <see cref="DisplayName"/>. <paramref name="Size"/> is the file's
/// size in bytes as the document declares it (/Params /Size), else (<paramref name="SizeIsStored"/>) the size of its data
/// as stored in the PDF, possibly compressed; the content is never decoded just to tell its size.
/// </summary>
public sealed record PdfAttachment(int Index, string Key, string FileName, string? Description, long? Size, DateTimeOffset? Modified,
    bool SizeIsStored = false)
{
    /// <summary>The name to show: <see cref="AttachmentNames.SafeFileName"/> of <see cref="FileName"/> (no folders,
    /// control or bidirectional-override characters that could disguise a program as a document).</summary>
    public string DisplayName => AttachmentNames.SafeFileName(FileName);
}

public enum AttachmentError
{
    /// <summary>The embedded file is encoded in a way that is not decoded (a filter chain, or a filter that can expand
    /// without bound on a large input).</summary>
    UnsupportedEncoding,
    /// <summary>The embedded file decodes to more than <see cref="AttachmentException.LimitMegabytes"/>.</summary>
    TooLarge,
    /// <summary>The attached files of the document's sources together are more than
    /// <see cref="AttachmentException.LimitMegabytes"/>: the document can't be built with them.</summary>
    TotalTooLarge,
    /// <summary>The listed entry's file specification has no embedded file (/EF) to extract.</summary>
    NoContent,
}

/// <summary>An embedded file that can't be decoded or copied. <see cref="FileName"/> is already safe to show (see
/// <see cref="AttachmentNames.SafeFileName"/>; empty when the error is about all files); <see cref="Message"/> is English and
/// technical, the app shows its own text for <see cref="Reason"/>.</summary>
public sealed class AttachmentException(AttachmentError reason, string fileName, long limitMegabytes, string message)
    : Exception(message)
{
    public AttachmentError Reason { get; } = reason;
    public string FileName { get; } = fileName;
    public long LimitMegabytes { get; } = limitMegabytes;
}

/// <summary>Names of embedded files as they may be used on disk.</summary>
public static class AttachmentNames
{
    /// <summary>Longest file name produced (the extension is kept within it).</summary>
    public const int MaxLength = 120;

    // Extensions Windows (or a desktop shell) runs, installs or interprets as code when the file is opened.
    private static readonly HashSet<string> Executable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".scr", ".pif", ".cpl", ".msi", ".msp", ".mst", ".msc", ".dll", ".sys", ".drv", ".ocx",
        ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".ps1xml", ".psc1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".ws", ".wsc",
        ".hta", ".lnk", ".url", ".scf", ".inf", ".reg", ".jar", ".application", ".appref-ms", ".gadget", ".settingcontent-ms",
        ".msh", ".msh1", ".msh2", ".mshxml", ".library-ms", ".appx", ".appxbundle", ".msix", ".msixbundle", ".diagcab",
        ".chm", ".iso", ".img", ".vhd", ".vhdx", ".xll", ".xlam", ".docm", ".dotm", ".xlsm", ".xltm", ".pptm", ".potm", ".ppam",
        ".sh", ".bash", ".zsh", ".csh", ".ksh", ".command", ".app", ".pkg", ".dmg", ".deb", ".rpm", ".run", ".bin", ".desktop",
        ".py", ".pyw", ".pl", ".rb", ".php", ".apk",
        // Office formats that carry macros, and other types Windows hands to a script host, installer or browser engine.
        ".doc", ".dot", ".xls", ".xlt", ".xlsb", ".xla", ".ppt", ".pot", ".pps", ".ppsm", ".sldm", ".one", ".onepkg",
        ".mdb", ".mde", ".accdb", ".accde", ".ade", ".adp", ".htm", ".html", ".xht", ".xhtml", ".mht", ".mhtml", ".svg",
        ".vb", ".sct", ".shb", ".shs", ".jnlp", ".msu", ".cab", ".rdp", ".website", ".hlp", ".xbap", ".vsto", ".vsix",
        ".search-ms", ".searchconnector-ms", ".theme", ".themepack", ".ins", ".isp",
    };

    // DOS device names: a file called "con.txt" can't be created (or opens the device) on Windows.
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>
    /// Reduces a name taken from a PDF to a plain file name safe on Windows, Linux and macOS: only the part after the
    /// last '/' or '\' (so "..\..\x" and "C:\Windows\x.dll" give "x" and "x.dll"), without characters that are invalid in
    /// a file name, control characters, a ':' (no drive, no NTFS stream) and bidirectional-override characters (which can
    /// disguise "gpj.exe" as "exe.jpg"), trailing dots and spaces trimmed (Windows drops them, so "a.exe." is "a.exe"),
    /// not a device name, at most <see cref="MaxLength"/> characters. Never empty, never "." or "..".
    /// </summary>
    public static string SafeFileName(string? name, string fallback = "attachment")
    {
        var text = name ?? "";
        var cut = text.LastIndexOfAny(['/', '\\']);
        if (cut >= 0) text = text[(cut + 1)..];

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(text.Length);
        foreach (var c in WithoutLoneSurrogates(text).Normalize(NormalizationForm.FormC))
        {
            if (char.IsControl(c) || IsBidiControl(c)) continue;
            sb.Append(c is ':' or '*' or '?' or '"' or '<' or '>' or '|' || Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }
        var result = sb.ToString().Trim().TrimEnd('.', ' ');
        if (result.Length == 0 || result.All(c => c == '.' || c == '_')) result = fallback;

        var stem = result.Split('.')[0].TrimEnd(' ');
        if (Reserved.Contains(stem)) result = "_" + result;

        if (result.Length > MaxLength)
        {
            var ext = Path.GetExtension(result);
            if (ext.Length > 20) ext = "";
            var head = result[..(MaxLength - ext.Length)];
            if (char.IsHighSurrogate(head[^1])) head = head[..^1];
            result = head.TrimEnd('.', ' ') + ext;
        }
        return result;
    }

    /// <summary>True when the name (as <see cref="SafeFileName"/> would write it) ends in an extension that runs code when
    /// the file is opened, so extracting it deserves an explicit confirmation.</summary>
    public static bool IsExecutable(string? name) => Executable.Contains(Path.GetExtension(SafeFileName(name)));

    /// <summary><paramref name="text"/> without unpaired UTF-16 surrogates (which Normalize rejects).</summary>
    private static string WithoutLoneSurrogates(string text)
    {
        StringBuilder? sb = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var paired = char.IsHighSurrogate(c) ? i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])
                : !char.IsLowSurrogate(c) || (i > 0 && char.IsHighSurrogate(text[i - 1]));
            if (paired) { sb?.Append(c); continue; }
            sb ??= new StringBuilder(text, 0, i, text.Length);
        }
        return sb?.ToString() ?? text;
    }

    private static bool IsBidiControl(char c) => c is '\u200E' or '\u200F' or '\u061C' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');
}

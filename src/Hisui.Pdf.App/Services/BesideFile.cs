using System.IO;

namespace Hisui.Pdf.App.Services;

/// <summary>
/// Writes a new file beside another without ever replacing one: "stem.ext", else "stem (2).ext", "stem (3).ext"… The
/// content goes to a temporary file in the same folder (created new: an existing file or a link of that name is never
/// opened), which then takes the first free name with a move that refuses an existing target, so a file that appears
/// meanwhile is skipped too, not overwritten. A failure leaves no partial file. Blocking I/O: call off the UI thread.
/// </summary>
public static class BesideFile
{
    private const int MaxAttempts = 1000;

    // Win32 errors of a move onto an existing name: ERROR_FILE_EXISTS, ERROR_ALREADY_EXISTS.
    private const int ErrorFileExists = 80;
    private const int ErrorAlreadyExists = 183;

    /// <summary>Writes <paramref name="bytes"/> as <paramref name="stem"/><paramref name="extension"/> in
    /// <paramref name="folder"/> (or the next free name) and returns the path written. <paramref name="beforeMove"/> sees
    /// the complete temporary file before it takes its name (e.g. to give it a Mark of the Web).</summary>
    public static string Write(string folder, string stem, string extension, byte[] bytes, Action<string>? beforeMove = null)
    {
        folder = Path.GetFullPath(folder);
        var temp = Path.Combine(folder, $"~{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(bytes);
            }
            beforeMove?.Invoke(temp);
            for (var n = 1; n <= MaxAttempts; n++)
            {
                var target = Path.Combine(folder, n == 1 ? stem + extension : $"{stem} ({n}){extension}");
                if (File.Exists(target) || Directory.Exists(target)) continue;
                try
                {
                    File.Move(temp, target, overwrite: false);
                    return target;
                }
                catch (IOException ex) when (Exists(ex) || File.Exists(target) || Directory.Exists(target))
                {
                    // taken since it was checked: try the next name
                }
            }
            throw new IOException($"{Path.Combine(folder, stem + extension)}: no free name");
        }
        finally
        {
            try { if (created) File.Delete(temp); } // nothing when it took its name
            catch (Exception) { } // a leftover temporary file is harmless; the error that matters is on its way
        }
    }

    private static bool Exists(IOException ex) =>
        (ex.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000)
        && (ex.HResult & 0xFFFF) is ErrorFileExists or ErrorAlreadyExists;
}

namespace Hisui.Pdf.Core.IO;

/// <summary>
/// Writes a file through a temporary file beside it that then takes its name, so a failure or a cancel leaves neither a
/// partial file nor a damaged earlier one. The temporary file has a name of its own (<c>&lt;name&gt;.&lt;guid&gt;.tmp</c>,
/// created new: an existing file of that name, or a link there, is never opened, truncated or deleted). A failure to
/// create it or to move it into place is thrown as an exception that names the target, not the temporary file.
/// Blocking I/O (the async form awaits the caller's writer): call off the UI thread.
/// </summary>
public static class ReplacingFile
{
    /// <summary>Writes <paramref name="path"/> with <paramref name="write"/>. <paramref name="beforeMove"/> sees the
    /// complete temporary file (closed) before it takes the final name; a cancel up to then leaves the target as it
    /// was.</summary>
    public static async Task WriteAsync(string path, Func<Stream, Task> write, Action<string>? beforeMove = null, CancellationToken ct = default)
    {
        var (target, temp) = Paths(path);
        var created = false;
        try
        {
            await using (var stream = Create(target, temp))
            {
                created = true;
                await write(stream);
            }
            ct.ThrowIfCancellationRequested();
            beforeMove?.Invoke(temp);
            Move(target, temp);
        }
        finally
        {
            if (created) TryDelete(temp);
        }
    }

    /// <summary>Writes <paramref name="bytes"/> to <paramref name="path"/>; <paramref name="beforeMove"/> as in
    /// <see cref="WriteAsync"/>.</summary>
    public static void Write(string path, byte[] bytes, Action<string>? beforeMove = null)
    {
        var (target, temp) = Paths(path);
        var created = false;
        try
        {
            using (var stream = Create(target, temp))
            {
                created = true;
                stream.Write(bytes);
            }
            beforeMove?.Invoke(temp);
            Move(target, temp);
        }
        finally
        {
            if (created) TryDelete(temp);
        }
    }

    private static (string Target, string Temp) Paths(string path)
    {
        var target = Path.GetFullPath(path);
        return (target, $"{target}.{Guid.NewGuid():N}.tmp");
    }

    private static FileStream Create(string target, string temp)
    {
        try { return new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw Naming(target, temp, ex); }
    }

    private static void Move(string target, string temp)
    {
        try { File.Move(temp, target, overwrite: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw Naming(target, temp, ex); }
    }

    /// <summary><paramref name="ex"/> again (same kind: access or I/O), its message naming <paramref name="target"/>
    /// where it named the temporary file, or led by it where it named no file.</summary>
    internal static Exception Naming(string target, string temp, Exception ex)
    {
        var message = ex.Message.Replace(temp, target, StringComparison.OrdinalIgnoreCase);
        if (!message.Contains(target, StringComparison.OrdinalIgnoreCase)) message = $"{target}: {message}";
        return ex is UnauthorizedAccessException
            ? new UnauthorizedAccessException(message, ex)
            : new IOException(message, ex);
    }

    private static void TryDelete(string temp)
    {
        try { File.Delete(temp); } // nothing when it is already gone (moved into place)
        catch (Exception) { } // a leftover temporary file is harmless; the error that matters is already on its way
    }
}

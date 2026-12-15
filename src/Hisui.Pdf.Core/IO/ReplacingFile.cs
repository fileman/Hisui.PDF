namespace Hisui.Pdf.Core.IO;

/// <summary>
/// Writes a file through a temporary file beside it that then takes its name, so a failure or a cancel leaves neither a
/// partial file nor a damaged earlier one. The temporary file has a short name of its own (<c>~&lt;guid&gt;.tmp</c>, not
/// built from the target's, so a target name near the length limit still works; created new: an existing file of that
/// name, or a link there, is never opened, truncated or deleted). On Windows an existing target is replaced with
/// <see cref="File.Replace(string, string, string?, bool)"/> (ReplaceFileW), so it keeps its owner, access control list,
/// EFS encryption and attributes, as far as ReplaceFileW can carry them over: metadata errors are ignored
/// (ignoreMetadataErrors), so where the owner or the access control list can't be copied (no right to set them, a
/// volume or share without them) the file is still written and takes the descriptor the folder gives new files. Named
/// streams are not kept: ReplaceFileW would carry over every stream of the old file the new one has none of, so after
/// the replace every stream the temporary file was not given is deleted (see <see cref="NamedStreams"/>), except the
/// Zone.Identifier mark, which is rewritten with its zone number only (no HostUrl or ReferrerUrl): a mark the target
/// had stays as restrictive as it was, a zone stream the temporary file was given wins. Where the volume can't replace
/// (see <see cref="ReplaceUnsupported"/>) it falls back to a plain move, and the old file's streams, mark included, go
/// with it. A missing target, and any target on other systems, takes the temporary file's place by a move. A failure to
/// create the temporary file or to put it in place, or to clear the old file's streams after, is thrown as an exception
/// that names the target, not the temporary file. Blocking I/O (the async form awaits the caller's writer): call off
/// the UI thread.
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
        return (target, Path.Combine(Path.GetDirectoryName(target) ?? "", $"~{Guid.NewGuid():N}.tmp"));
    }

    private static FileStream Create(string target, string temp)
    {
        try { return new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw Naming(target, temp, ex); }
    }

    private static void Move(string target, string temp)
    {
        try
        {
            if (OperatingSystem.IsWindows() && File.Exists(target))
            {
                var written = NamedStreams.Of(temp);
                Replace(target, temp, static (t, r) => File.Replace(r, t, null, ignoreMetadataErrors: true));
                ClearCarriedStreams(target, written);
            }
            else File.Move(temp, target, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw Naming(target, temp, ex); }
    }

    /// <summary>Puts <paramref name="temp"/> in place of the existing <paramref name="target"/> with
    /// <paramref name="replace"/> (target, temp); a failure <see cref="ReplaceUnsupported"/> says a move can finish is
    /// finished by one, any other is thrown as it is.</summary>
    internal static void Replace(string target, string temp, Action<string, string> replace)
    {
        try { replace(target, temp); }
        catch (IOException ex) when (ReplaceUnsupported(ex)) { File.Move(temp, target, overwrite: true); }
    }

    /// <summary>Deletes every named stream of <paramref name="target"/> but those in <paramref name="written"/> (the
    /// ones the temporary file was given): ReplaceFileW carries the replaced file's other streams over. A Zone.Identifier
    /// mark carried over is rewritten as its zone number only, so it stays as restrictive while its URLs go.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static void ClearCarriedStreams(string target, IReadOnlyCollection<string> written)
    {
        foreach (var name in NamedStreams.Of(target))
        {
            if (written.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            if (name.Equals(ZoneStream, StringComparison.OrdinalIgnoreCase))
                ZoneIdentifier.Write(target, ZoneIdentifier.Read(target) ?? ZoneIdentifier.Internet);
            else File.Delete($"{target}:{name}");
        }
    }

    private const string ZoneStream = "Zone.Identifier";

    // Win32 errors of ReplaceFileW after which the temporary file is still there under its own name, and a move puts it
    // in place: the volume or share can't replace (1 invalid function, 50 not supported, 87 invalid parameter), or the
    // target is already gone (2: deleted since it was seen; 1176: with no backup name, the replaced file no longer
    // exists; 1177: the replaced file was renamed away and the temporary file not moved in).
    private const int ErrorFileNotFound = 2;
    private const int ErrorInvalidFunction = 1;
    private const int ErrorNotSupported = 50;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorUnableToMoveReplacement = 1176;
    private const int ErrorUnableToMoveReplacement2 = 1177;

    /// <summary>True for a ReplaceFileW failure a move can still finish: the volume or share doesn't support it, the target
    /// is gone, or it removed or renamed the target but could not rename the temporary file. Not for a target that can't be replaced (read-only,
    /// held open, access denied): a move fails there too, and the error is the user's to see.</summary>
    internal static bool ReplaceUnsupported(IOException ex) =>
        (ex.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000) // a Win32 error as an HRESULT
        && (ex.HResult & 0xFFFF) is ErrorFileNotFound or ErrorInvalidFunction or ErrorNotSupported or ErrorInvalidParameter
            or ErrorUnableToMoveReplacement or ErrorUnableToMoveReplacement2;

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

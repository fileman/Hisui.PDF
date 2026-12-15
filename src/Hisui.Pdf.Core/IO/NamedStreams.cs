using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Hisui.Pdf.Core.IO;

/// <summary>
/// The named (alternate) data streams of a file on Windows: listed with FindFirstStreamW / FindNextStreamW, since .NET has
/// no API that enumerates them (it can open, write and delete one only by a name already known). Volumes without
/// streams (FAT, most shares) list none. Blocking I/O: call off the UI thread.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class NamedStreams
{
    // FindStreamInfoStandard; WIN32_FIND_STREAM_DATA is a LARGE_INTEGER then WCHAR[MAX_PATH + 36].
    private const int FindStreamInfoStandard = 0;
    private const int DataSize = 8 + (260 + 36) * 2;
    private const int NameOffset = 8;
    private static readonly nint InvalidHandle = -1;

    /// <summary>The names of the named streams of <paramref name="path"/> (as "Zone.Identifier", without the
    /// <c>:$DATA</c> type), the unnamed main stream excluded; empty when the file or its volume has none, or the file
    /// can't be listed.</summary>
    public static unsafe List<string> Of(string path)
    {
        var names = new List<string>();
        var data = stackalloc byte[DataSize];
        var handle = FindFirstStreamW(Extended(Path.GetFullPath(path)), FindStreamInfoStandard, data, 0);
        if (handle == InvalidHandle) return names; // no streams (ERROR_HANDLE_EOF), no stream support, or no file
        try
        {
            do
            {
                var raw = new string((char*)(data + NameOffset)); // ":name:$DATA", or "::$DATA" for the main stream
                if (raw.Length > 1 && raw[0] == ':' && raw.LastIndexOf(':') is var type and > 0)
                {
                    var name = raw[1..type];
                    if (name.Length > 0) names.Add(name);
                }
            }
            while (FindNextStreamW(handle, data));
        }
        finally { FindClose(handle); }
        return names;
    }

    /// <summary><paramref name="full"/> with the \\?\ prefix, so a path past MAX_PATH is listed too (.NET adds it for its
    /// own calls, not for this one).</summary>
    internal static string Extended(string full) =>
        full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal) ? full
        : full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..]
        : @"\\?\" + full;

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial nint FindFirstStreamW(string fileName, int infoLevel, byte* findStreamData, int flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool FindNextStreamW(nint findStream, byte* findStreamData);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindClose(nint findFile);
}
